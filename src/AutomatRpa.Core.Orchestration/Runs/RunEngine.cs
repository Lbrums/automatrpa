using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Flow.Types;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>Settings of the run engine.</summary>
public sealed record RunEngineOptions
{
    /// <summary>The time limit of an attempt whose step sets none (DEC-92).</summary>
    public TimeSpan DefaultStepTimeout { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>The engine of a sequential flow (M1: a sequence of steps; RF-002, RF-023, ADR-005). It keeps no state
/// of its own: every call reads the run's states from the platform database and its data from the run store, so
/// a call after a crash continues exactly where the last committed change left the run (RF-009, AP-05).
/// <para>Order of a call: the step runs are created on the first call, all in one transaction; the next step's
/// inputs are resolved with the expressions module and written to the run store before the step is offered
/// (D3); a failed, cancelled or skipped step ends the run as failed and skips the steps after it; when every step
/// succeeded the flow's outputs are resolved and the run succeeds. The run's result goes to the run store before
/// its final state commits.</para>
/// <para>Not in M1: blocks, the final action and retries (RF-003, M4); the validator refuses blocks, and a step's
/// <c>retry</c> is not applied yet: each step gets one attempt.</para></summary>
public sealed partial class RunEngine(
    SqliteConnection connection, StateTransitions transitions, IStepTypeFacts stepTypes, IExpressionEvaluator expressions, RunDataRoot data,
    TimeProvider clock, ILogger<RunEngine> logger, RunEngineOptions? options = null) : IRunEngine
{
    private const string System = "system";

    private readonly RunEngineOptions settings = options ?? new RunEngineOptions();
    private readonly ConcurrentDictionary<string, JsonObject> flows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StepTypeManifest?> manifests = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public IReadOnlyList<string> RunningRuns()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM runs WHERE state = 'running' ORDER BY started_at, id;";
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <inheritdoc />
    public IReadOnlyList<ReadyStep> Advance(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        using var tx = PlatformDatabase.BeginShared(connection);
        var run = ReadRun(tx, runId);
        if (run is null || run.State != "running")
        {
            return [];
        }

        RunStore store;
        try
        {
            store = RunStore.Open(data.RunDirectory(run.StorePath));
        }
        catch (FileNotFoundException)
        {
            // Data model, section 8.2: a run without its data fails as interrupted.
            EndRun(tx, run, null, "failed", "interrupted", "run_store_missing", []);
            tx.Commit();
            return [];
        }

        using (store)
        {
            var ready = Step(tx, run, store);
            tx.Commit();
            return ready;
        }
    }

    private List<ReadyStep> Step(SqliteTransaction tx, RunRow run, RunStore store)
    {
        if (Flow(tx, run.FlowVersionId) is not { } flow)
        {
            // Published versions passed the validator; a version that no longer reads (a restored or altered
            // database) fails its run instead of stopping the engine.
            EndRun(tx, run, store, "failed", "internal", "flow_unreadable", [.. StepRuns(tx, run.Id).Values.Where(s => s.State == "pending").Select(s => s.Id)]);
            return [];
        }

        var nodes = flow["steps"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
        var steps = StepRuns(tx, run.Id);
        if (steps.Count == 0)
        {
            if (!Create(tx, run, store, nodes))
            {
                return [];
            }

            steps = StepRuns(tx, run.Id);
        }

        foreach (var node in nodes)
        {
            var id = (string)node["id"]!;
            var step = steps[id];
            switch (step.State)
            {
                case "succeeded":
                    continue;
                case "pending":
                    return Ready(tx, run, store, node, step, steps);
                case "failed" or "cancelled" or "skipped":
                    EndRun(tx, run, store, "failed", step.FailureCategory ?? "internal", "step_failed",
                        [.. steps.Values.Where(s => s.State == "pending").Select(s => s.Id)], new JsonObject { ["step"] = id });
                    return [];
                default:
                    // running or waiting_retry: the attempt's result moves the run on.
                    return [];
            }
        }

        var outputs = new JsonObject();
        var context = Context(run, store, steps, nodes);
        foreach (var (name, value) in flow["outputs"]?.AsObject() ?? [])
        {
            var resolved = expressions.Resolve(value, context);
            if (!resolved.Succeeded)
            {
                EndRun(tx, run, store, "failed", "permanent", "output_unresolved", [],
                    new JsonObject { ["output"] = name, ["problem"] = Code(resolved.Problem!.Value) });
                return [];
            }

            outputs[name] = resolved.Value;
        }

        store.WriteResult("succeeded", null, outputs.ToJsonString(), clock.GetUtcNow());
        transitions.Apply(tx, new StateChange(EntityKind.Run, run.Id, "running", "succeeded", "completed", System));
        Execute(tx, "UPDATE runs SET finished_at = @now WHERE id = @id;", ("@now", Now()), ("@id", run.Id));
        return [];
    }

    /// <summary>Creates one pending step run per step, in one transaction. A step type the catalog no longer holds
    /// fails the run before anything runs.</summary>
    private bool Create(SqliteTransaction tx, RunRow run, RunStore store, List<JsonObject> nodes)
    {
        var resolved = new List<(string NodeId, string VersionId)>();
        foreach (var node in nodes)
        {
            var (name, version) = Uses(node);
            var versionId = stepTypes.VersionId(run.EnvironmentId, name, version);
            if (versionId is null || ManifestOf(versionId) is null)
            {
                EndRun(tx, run, store, "failed", "internal", "step_type_unavailable", [], new JsonObject { ["step"] = (string)node["id"]!, ["uses"] = $"{name}@{version}" });
                return false;
            }

            resolved.Add(((string)node["id"]!, versionId));
        }

        foreach (var (nodeId, versionId) in resolved)
        {
            var id = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
            Execute(tx, "INSERT INTO step_runs (id, run_id, node_id, kind, state, step_type_version_id) VALUES (@id, @run, @node, 'step', 'pending', @version);",
                ("@id", id), ("@run", run.Id), ("@node", nodeId), ("@version", versionId));
            transitions.RecordCreation(tx, EntityKind.StepRun, id, "run_started", System);
        }

        return true;
    }

    /// <summary>The next step, with its inputs resolved once and kept in the run store (D3, CA-025.4).</summary>
    private List<ReadyStep> Ready(SqliteTransaction tx, RunRow run, RunStore store, JsonObject node, StepRow step, Dictionary<string, StepRow> steps)
    {
        var manifest = ManifestOf(step.StepTypeVersionId!)!;
        var inputs = store.Inputs(step.Id);
        if (inputs is null)
        {
            var nodes = Flow(tx, run.FlowVersionId)!["steps"]!.AsArray().OfType<JsonObject>().ToList();
            var context = Context(run, store, steps, nodes);
            var given = node["with"]?.AsObject();
            var resolved = new JsonObject();
            foreach (var (name, input) in manifest.Inputs.OrderBy(i => i.Key, StringComparer.Ordinal))
            {
                JsonNode? value;
                if (given is not null && given.TryGetPropertyValue(name, out var written))
                {
                    var result = expressions.Resolve(written, context, input.Type);
                    if (!result.Succeeded)
                    {
                        FailUnstarted(tx, run, store, step, steps, "permanent", "input_unresolved", new JsonObject
                        {
                            ["step"] = step.NodeId,
                            ["input"] = name,
                            ["problem"] = Code(result.Problem!.Value),
                        });
                        Log.InputUnresolved(logger, run.Id, step.NodeId, name, Code(result.Problem!.Value));
                        return [];
                    }

                    value = result.Value;
                }
                else if (input.Default is not null)
                {
                    value = input.Default.DeepClone();
                }
                else
                {
                    continue;
                }

                resolved[name] = value;
            }

            inputs = resolved.ToJsonString();
            store.WriteInputs(step.Id, inputs);
        }

        var (stepType, version) = Uses(node);
        return [new ReadyStep(run.Id, run.EnvironmentId, step.Id, stepType, version, step.StepTypeVersionId!, inputs, Timeout(node),
            [.. Capabilities(step.StepTypeVersionId!)], ContractVersion(step.StepTypeVersionId!), run.FlowId, step.NodeId, Credentials(manifest, node))];
    }

    /// <summary>The credentials the step receives: those the manifest declares that the flow binds (CA-004.7). The
    /// validator refuses a binding the manifest does not declare; one that slips through is still never sent.</summary>
    private static List<CredentialRequest> Credentials(StepTypeManifest manifest, JsonObject node)
    {
        var bound = node["credentials"] as JsonObject ?? [];
        return [.. manifest.Credentials
            .Where(c => bound[c.Key] is JsonValue)
            .OrderBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => new CredentialRequest(c.Key, (string)bound[c.Key]!, c.Value.Kinds))];
    }

    /// <inheritdoc />
    public bool FailBeforeDispatch(string runId, string stepRunId, string category, string cause, IReadOnlyDictionary<string, string> details)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(cause);
        ArgumentNullException.ThrowIfNull(details);
        if (category is not ("permanent" or "internal"))
        {
            throw new ArgumentException("a step fails before dispatch as permanent or internal", nameof(category));
        }

        using var tx = PlatformDatabase.BeginShared(connection);
        var run = ReadRun(tx, runId);
        if (run is null || run.State != "running")
        {
            return false;
        }

        var steps = StepRuns(tx, run.Id);
        var step = steps.Values.FirstOrDefault(s => s.Id == stepRunId);
        if (step is null || step.State != "pending")
        {
            return false;
        }

        RunStore? store = null;
        try
        {
            store = RunStore.Open(data.RunDirectory(run.StorePath));
        }
        catch (FileNotFoundException)
        {
            // The next Advance fails the run as interrupted; the step's own failure is still recorded.
        }

        using (store)
        {
            var result = new JsonObject { ["step"] = step.NodeId };
            foreach (var (key, value) in details.OrderBy(d => d.Key, StringComparer.Ordinal))
            {
                result[key] = value;
            }

            FailUnstarted(tx, run, store, step, steps, category, cause, result);
            Log.StepFailedBeforeDispatch(logger, run.Id, step.NodeId, cause);
            tx.Commit();
            return true;
        }
    }

    /// <summary>A step that cannot be dispatched (an input that cannot be resolved, a secret refused) fails before
    /// any attempt: the state machine has no pending → failed, so the step goes through running, with its own
    /// cause (RF-023).</summary>
    private void FailUnstarted(
        SqliteTransaction tx, RunRow run, RunStore? store, StepRow step, Dictionary<string, StepRow> steps, string category, string cause, JsonObject details)
    {
        transitions.Apply(tx, new StateChange(EntityKind.StepRun, step.Id, "pending", "running", cause, System));
        transitions.Apply(tx, new StateChange(EntityKind.StepRun, step.Id, "running", "failed", cause, System));
        Execute(tx, "UPDATE step_runs SET started_at = @now, finished_at = @now, failure_category = @category WHERE id = @id;",
            ("@now", Now()), ("@category", category), ("@id", step.Id));
        EndRun(tx, run, store, "failed", category, cause,
            [.. steps.Values.Where(s => s.State == "pending" && s.Id != step.Id).Select(s => s.Id)], details);
    }

    /// <summary>Ends the run: the steps that never ran are skipped, the result goes to the run store first, then
    /// the state commits (D3).</summary>
    private void EndRun(SqliteTransaction tx, RunRow run, RunStore? store, string state, string category, string code, IReadOnlyList<string> skip, JsonObject? details = null)
    {
        foreach (var id in skip)
        {
            transitions.Apply(tx, new StateChange(EntityKind.StepRun, id, "pending", "skipped", "run_ended", System));
        }

        var message = new JsonObject { ["code"] = code };
        foreach (var (key, value) in details ?? [])
        {
            message[key] = value?.DeepClone();
        }

        store?.WriteResult(state, message.ToJsonString(), "{}", clock.GetUtcNow());
        transitions.Apply(tx, new StateChange(EntityKind.Run, run.Id, "running", state, code, System));
        Execute(tx, "UPDATE runs SET finished_at = @now, failure_category = @category WHERE id = @id;", ("@now", Now()), ("@category", category), ("@id", run.Id));
    }

    /// <summary>What expressions see (ADR-005): the run, its parameters, and the status and outputs of the steps
    /// before the one being resolved. Secrets are never in it.</summary>
    private static Dictionary<string, TypedValue> Context(RunRow run, RunStore store, Dictionary<string, StepRow> steps, List<JsonObject> nodes)
    {
        var context = new Dictionary<string, TypedValue>(StringComparer.Ordinal)
        {
            ["run.id"] = new(FlowType.StringType, run.Id),
            ["run.flow_id"] = new(FlowType.StringType, run.FlowId),
            ["run.flow_version"] = new(FlowType.IntType, run.FlowVersionNumber),
            ["run.environment"] = new(FlowType.StringType, run.EnvironmentId),
            ["run.trigger_kind"] = new(FlowType.StringType, run.TriggerKind),
            ["run.started_at"] = new(FlowType.DateTimeType, DateTimeOffset.FromUnixTimeMilliseconds(run.StartedAt).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)),
        };
        foreach (var parameter in store.Parameters().Values)
        {
            context[$"params.{parameter.Name}"] = new(FlowType.Parse(parameter.Type) ?? FlowType.ObjectType, JsonNode.Parse(parameter.ValueJson));
        }

        foreach (var node in nodes)
        {
            var id = (string)node["id"]!;
            var step = steps[id];
            context[$"steps.{id}.status"] = new(FlowType.StringType, step.State);
            if (step.State != "succeeded")
            {
                continue;
            }

            foreach (var output in store.Outputs(step.Id).Values)
            {
                context[$"steps.{id}.outputs.{output.Name}"] = new(FlowType.Parse(output.Type) ?? FlowType.ObjectType, JsonNode.Parse(output.ValueJson));
            }
        }

        return context;
    }

    private JsonObject? Flow(SqliteTransaction tx, string flowVersionId)
    {
        if (flows.TryGetValue(flowVersionId, out var cached))
        {
            return cached;
        }

        var content = Scalar(tx, "SELECT content FROM flow_versions WHERE id = @id;", ("@id", flowVersionId)) as string ?? string.Empty;
        return new FlowStructureValidator().Validate("flow", Encoding.UTF8.GetBytes(content)).Document is JsonObject parsed ? flows.GetOrAdd(flowVersionId, parsed) : null;
    }

    private StepTypeManifest? ManifestOf(string versionId) => manifests.GetOrAdd(versionId, id =>
    {
        var json = stepTypes.Manifest(id);
        try
        {
            return json is null ? null : StepTypeManifest.Parse(json);
        }
        catch (ArgumentException)
        {
            return null;
        }
    });

    private IEnumerable<string> Capabilities(string versionId) =>
        stepTypes.Manifest(versionId) is { } json && JsonNode.Parse(json)?["capabilities"] is JsonArray list ? list.Select(c => (string)c!) : [];

    private string ContractVersion(string versionId) =>
        stepTypes.Manifest(versionId) is { } json && JsonNode.Parse(json)?["contract_version"] is JsonValue v ? v.ToJsonString() : "1";

    private uint Timeout(JsonObject node)
    {
        var text = (string?)node["timeout"];
        var limit = text is null ? settings.DefaultStepTimeout : Duration(text);
        return (uint)Math.Clamp(limit.TotalMilliseconds, 1, uint.MaxValue);
    }

    /// <summary>A duration of the flow format: a whole number and ms, s, m, h or d.</summary>
    public static TimeSpan Duration(string text)
    {
        var unit = text.EndsWith("ms", StringComparison.Ordinal) ? "ms" : text[^1..];
        var amount = double.Parse(text[..^unit.Length], CultureInfo.InvariantCulture);
        return unit switch
        {
            "ms" => TimeSpan.FromMilliseconds(amount),
            "s" => TimeSpan.FromSeconds(amount),
            "m" => TimeSpan.FromMinutes(amount),
            "h" => TimeSpan.FromHours(amount),
            _ => TimeSpan.FromDays(amount),
        };
    }

    private static (string Name, string Version) Uses(JsonObject node)
    {
        var uses = (string)node["uses"]!;
        var at = uses.LastIndexOf('@');
        return (uses[..at], uses[(at + 1)..]);
    }

    private static string Code(EvaluationProblem problem) => problem switch
    {
        EvaluationProblem.CostLimit => "cost_limit",
        EvaluationProblem.ResultTooLarge => "result_too_large",
        EvaluationProblem.UnsupportedResult => "unsupported_result",
        EvaluationProblem.WrongType => "wrong_type",
        EvaluationProblem.Invalid => "invalid",
        _ => "error",
    };

    private RunRow? ReadRun(SqliteTransaction tx, string runId)
    {
        using var command = Command(tx, """
            SELECT r.id, r.state, r.environment_id, r.flow_id, r.flow_version_id, v.version_number, r.trigger_kind, coalesce(r.started_at, r.requested_at), r.store_path
            FROM runs r JOIN flow_versions v ON v.id = r.flow_version_id WHERE r.id = @id;
            """, ("@id", runId));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new RunRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5),
                reader.GetString(6), reader.GetInt64(7), reader.GetString(8))
            : null;
    }

    private Dictionary<string, StepRow> StepRuns(SqliteTransaction tx, string runId)
    {
        using var command = Command(tx, "SELECT id, node_id, state, step_type_version_id, failure_category FROM step_runs WHERE run_id = @run AND iteration_path = '';", ("@run", runId));
        using var reader = command.ExecuteReader();
        var steps = new Dictionary<string, StepRow>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var row = new StepRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4));
            steps[row.NodeId] = row;
        }

        return steps;
    }

    private long Now() => clock.GetUtcNow().ToUnixTimeMilliseconds();

    private SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private void Execute(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        command.ExecuteNonQuery();
    }

    private object? Scalar(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    private sealed record RunRow(
        string Id, string State, string EnvironmentId, string FlowId, string FlowVersionId, int FlowVersionNumber, string TriggerKind, long StartedAt, string StorePath);

    private sealed record StepRow(string Id, string NodeId, string State, string? StepTypeVersionId, string? FailureCategory);

    private static partial class Log
    {
        [LoggerMessage(EventId = 2201, EventName = "StepInputUnresolved", Level = LogLevel.Warning,
            Message = "Run {RunId}: input {Input} of step {StepId} could not be resolved ({Problem}); the step fails as permanent")]
        public static partial void InputUnresolved(ILogger logger, string runId, string stepId, string input, string problem);

        [LoggerMessage(EventId = 2202, EventName = "StepFailedBeforeDispatch", Level = LogLevel.Warning,
            Message = "Run {RunId}: step {StepId} cannot be dispatched ({Cause}); it fails before any attempt")]
        public static partial void StepFailedBeforeDispatch(ILogger logger, string runId, string stepId, string cause);
    }
}
