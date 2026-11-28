using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Orchestration.State;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Flow.Types;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>Settings of the run engine. Every value is an installation default the flow can override where the
/// format lets it (RF-003); they are proposals until the maintainers fix them (DEC-120).</summary>
public sealed record RunEngineOptions
{
    /// <summary>The time limit of an attempt whose step sets none (DEC-92).</summary>
    public TimeSpan DefaultStepTimeout { get; init; } = TimeSpan.FromHours(1);

    /// <summary>The time limit of a run whose flow sets no <c>run.timeout</c> (RF-003: a limit always exists).</summary>
    public TimeSpan DefaultRunTimeout { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Repeats of a step whose flow writes no <c>retry</c> (RF-003, "retentativa padrão").</summary>
    public int DefaultRetries { get; init; } = 2;

    /// <summary>The interval before the first repeat when the flow sets none.</summary>
    public TimeSpan DefaultRetryInitial { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The longest interval between repeats when the flow sets none.</summary>
    public TimeSpan DefaultRetryMaxInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Iterations of a loop without <c>max_iterations</c> (RF-002).</summary>
    public int DefaultMaxIterations { get; init; } = 1000;

    /// <summary>Iterations running at once in a parallel loop without <c>max_parallel</c>.</summary>
    public int DefaultMaxParallel { get; init; } = 10;

    /// <summary>The deepest chain of subflow calls (DEC-20); the first run is depth 0.</summary>
    public int MaxSubflowDepth { get; init; } = 5;
}

/// <summary>The engine of the M4 flow language (RF-002, RF-003, RF-023, ADR-005): sequences, <c>choose</c>,
/// <c>parallel</c>, <c>foreach</c>, <c>try</c>, <c>stop</c>, subflows and the final action, with step retries,
/// the run's time limit, cancellation and manual resume.
/// <para>It keeps no state of its own. Every call walks the flow's block tree from the persisted states of the
/// run's step runs (<c>step_runs</c>, keyed by node and iteration path) and its data in the run store, so a call
/// after a crash continues exactly where the last committed change left the run (RF-009, AP-05). A walk is
/// deterministic: the same results give the same path (CA-002.2).</para>
/// <para>Rules of the walk (DEC-120, proposals):</para>
/// <list type="bullet">
/// <item>a step run is created, pending, when its node is first reached; nodes never reached have no step run.
/// The nodes of the branches a <c>choose</c> did not take are created as skipped (RF-023);</item>
/// <item>a block's decisions are evaluated once and kept in the run store before anything after them is created
/// (D3): the branch of a <c>choose</c>, the items of a <c>foreach</c> (with their type), the message of a
/// <c>stop</c>;</item>
/// <item>a failure in a parallel branch or loop iteration cancels the siblings that are running or waiting for a
/// retry (DEC-58), unless the <c>parallel</c> says <c>on_failure: wait</c>; a <c>stop</c> anywhere ends the run;</item>
/// <item>the cancellation of a running run, and its time limit, cancel every running and waiting step; the final
/// action runs after the main steps end, on failure or always, and never sees step outputs (ADR-005).</item>
/// </list></summary>
public sealed partial class RunEngine(
    SqliteConnection connection, StateTransitions transitions, IStepTypeFacts stepTypes, IExpressionEvaluator expressions, RunDataRoot data,
    TimeProvider clock, ILogger<RunEngine> logger, RunEngineOptions? options = null, IExpressionChecker? checker = null, IConfigValues? config = null,
    IBusinessCalendars? calendars = null) : IRunEngine
{
    private const string System = "system";

    /// <summary>The node id of the final action's block row: not an identifier a flow can write (ADR-005).</summary>
    public const string FinallyNode = "_finally";

    /// <summary>The output under which a loop keeps the list of its iterations' outputs (RF-010).</summary>
    public const string IterationsOutput = "_iterations";

    /// <summary>Where the run store keeps the inputs of a step run alone (RF-025, CA-025.4) until the engine
    /// creates its step run.</summary>
    public static string IsolatedInputsKey(string nodeId) => "isolated:" + nodeId;

    /// <summary>A context value whose type is known only at run time.</summary>
    private static readonly FlowType Dynamic = FlowType.Dynamic;

    private readonly RunEngineOptions settings = options ?? new RunEngineOptions();
    private readonly IExpressionChecker types = checker ?? new CelExpressionChecker();
    private readonly ConcurrentDictionary<string, JsonObject> flows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StepTypeManifest?> manifests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<StepCancellation>> cancellations = new(StringComparer.Ordinal);

    /// <summary>The settings in use.</summary>
    public RunEngineOptions Options => settings;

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
    public IReadOnlyList<StepCancellation> Cancellations(string runId) =>
        cancellations.TryGetValue(runId, out var list) ? list : [];

    /// <inheritdoc />
    public IReadOnlyList<ReadyStep> Advance(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        using var tx = PlatformDatabase.BeginShared(connection);
        var ready = AdvanceIn(tx, runId);
        tx.Commit();
        return ready;
    }

    private List<ReadyStep> AdvanceIn(SqliteTransaction tx, string runId)
    {
        cancellations.TryRemove(runId, out _);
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
            var walk = new Walk(tx, run, null!, new JsonObject(), Rows(tx, run.Id), Now());
            EndRun(walk, "failed", "interrupted", new JsonObject { ["code"] = "run_store_missing" }, null);
            return [];
        }

        using (store)
        {
            if (Flow(tx, run.FlowVersionId) is not { } flow)
            {
                // Published versions passed the validator; a version that no longer reads (a restored or altered
                // database) fails its run instead of stopping the engine.
                var broken = new Walk(tx, run, store, new JsonObject(), Rows(tx, run.Id), Now());
                EndRun(broken, "failed", "internal", new JsonObject { ["code"] = "flow_unreadable" }, null);
                return [];
            }

            var walk = new Walk(tx, run, store, flow, Rows(tx, run.Id), Now());
            Drive(walk);
            if (walk.Cancels.Count > 0)
            {
                cancellations[run.Id] = walk.Cancels;
            }

            return walk.Ready;
        }
    }

    /// <summary>One walk of the whole run: the main steps, then the final action, then the end of the run.</summary>
    private void Drive(Walk walk)
    {
        var run = walk.Run;
        if (walk.Rows.Count == 0 && !StepTypesAvailable(walk))
        {
            return;
        }

        var reason = run.CancelRequestedAt is not null ? "cancel_requested" : walk.Now >= Deadline(walk) ? "run_timeout" : null;
        if (run.IsolatedNodeId is { } isolated)
        {
            DriveIsolated(walk, isolated, reason);
            return;
        }

        var main = Sequence(walk, walk.Flow["steps"]!.AsArray(), new Scope(null, string.Empty, BaseContext(walk), reason));
        if (main.Outcome == Outcome.Running)
        {
            return;
        }

        // What the run would end as without the final action.
        var (state, category, message, outputs) = Ending(walk, main, reason);
        if (walk.Flow["finally"] is JsonObject final && ((string?)final["on"] == "always" || state == "failed"))
        {
            var row = Row(walk, final, FinallyNode, "finally", new Scope(null, string.Empty, [], null), null);
            if (row.State == "pending")
            {
                Move(walk, row, "running", "finally_started");
            }

            var context = BaseContext(walk);
            context["run.status"] = new TypedValue(FlowType.StringType, state);
            var result = Sequence(walk, final["steps"]!.AsArray(), new Scope(row.Id, string.Empty, context, null));
            if (result.Outcome == Outcome.Running)
            {
                return;
            }

            Finish(walk, row, result);
            if (result.Outcome != Outcome.Succeeded && state == "succeeded")
            {
                var failure = result.Failure ?? new Failure("internal", "finally_failed", [], null, "finally_failed");
                (state, category, message, outputs) = ("failed", failure.Category, Message("finally_failed", failure), null);
            }
        }

        EndRun(walk, state, category, message, outputs);
    }

    /// <summary>One step of the version alone (RF-025, CA-025.4): its inputs are the ones the run was given, the rest
    /// of the flow and its final action do not run, and the run ends as the step ends, with no outputs.</summary>
    private void DriveIsolated(Walk walk, string nodeId, string? reason)
    {
        if (FlowTree.Find(walk.Flow, nodeId) is not { } node || FlowTree.Kind(node) != "step")
        {
            EndRun(walk, "failed", "internal", new JsonObject { ["code"] = "isolated_step_missing", ["step"] = nodeId }, null);
            return;
        }

        var main = Sequence(walk, new JsonArray(node.DeepClone()), new Scope(null, string.Empty, BaseContext(walk), reason));
        if (main.Outcome == Outcome.Running)
        {
            return;
        }

        if (main.Outcome == Outcome.Succeeded && reason is null)
        {
            EndRun(walk, "succeeded", null, null!, new JsonObject());
            return;
        }

        var (state, category, message, _) = Ending(walk, main, reason);
        EndRun(walk, state, category, message, null);
    }

    /// <summary>The state, category, message and outputs a run ends with, from the outcome of its main steps.</summary>
    private (string State, string? Category, JsonObject Message, JsonObject? Outputs) Ending(Walk walk, NodeResult main, string? reason)
    {
        if (reason == "cancel_requested")
        {
            return ("cancelled", null, new JsonObject { ["code"] = "cancelled" }, null);
        }

        if (reason == "run_timeout")
        {
            return ("failed", "timeout", new JsonObject { ["code"] = "run_timeout" }, null);
        }

        switch (main.Outcome)
        {
            case Outcome.Stopped when main.Stop!.Status == "succeeded":
                return ("succeeded", null, new JsonObject { ["code"] = "stopped", ["step"] = main.Stop.NodeId, ["message"] = main.Stop.Message }, new JsonObject());
            case Outcome.Stopped:
                return ("failed", "permanent", new JsonObject { ["code"] = "stopped", ["step"] = main.Stop!.NodeId, ["message"] = main.Stop.Message }, null);
            case Outcome.Failed:
                return ("failed", main.Failure!.Category, Message(main.Failure.Code, main.Failure), null);
            case Outcome.Cancelled:
                return ("failed", "internal", new JsonObject { ["code"] = "step_cancelled" }, null);
        }

        var outputs = new JsonObject();
        var context = main.Context ?? BaseContext(walk);
        foreach (var (name, value) in walk.Flow["outputs"]?.AsObject() ?? [])
        {
            var resolved = Evaluator(walk).Resolve(value, context);
            if (!resolved.Succeeded)
            {
                return ("failed", "permanent", new JsonObject { ["code"] = "output_unresolved", ["output"] = name, ["problem"] = Code(resolved.Problem!.Value) }, null);
            }

            outputs[name] = resolved.Value;
        }

        return ("succeeded", null, null!, outputs);
    }

    /// <summary>The run's result message for a failure: its code, then its details (RNF-017: codes, never text).</summary>
    private static JsonObject Message(string code, Failure failure)
    {
        var message = new JsonObject { ["code"] = code };
        foreach (var (key, value) in failure.Details)
        {
            if (key != "code")
            {
                message[key] = value?.DeepClone();
            }
        }

        return message;
    }

    /// <summary>The run's time limit: <c>run.timeout</c> or the default, from its start or its last resume.</summary>
    private long Deadline(Walk walk)
    {
        var limit = walk.Flow["run"]?["timeout"] is JsonValue text ? Duration((string)text!) : settings.DefaultRunTimeout;
        var from = Scalar(walk.Tx, "SELECT max(resumed_at) FROM run_resumes WHERE run_id = @id;", ("@id", walk.Run.Id)) as long? ?? walk.Run.StartedAt;
        return from + (long)Math.Min(limit.TotalMilliseconds, long.MaxValue / 4);
    }

    /// <summary>On the first walk every step type the flow uses must be in the catalog, so nothing runs when a
    /// step could not (RF-004).</summary>
    private bool StepTypesAvailable(Walk walk)
    {
        foreach (var node in FlowTree.All(walk.Flow["steps"]!.AsArray()).Concat(FlowTree.All(walk.Flow["finally"]?["steps"] as JsonArray)))
        {
            if (!node.ContainsKey("uses"))
            {
                continue;
            }

            if (StepTypeVersion(walk, node) is null)
            {
                var (name, version) = Uses(node);
                EndRun(walk, "failed", "internal", new JsonObject { ["code"] = "step_type_unavailable", ["step"] = (string)node["id"]!, ["uses"] = $"{name}@{version}" }, null);
                return false;
            }
        }

        return true;
    }

    // ---------------------------------------------------------------------------------------------------------
    // The walk
    // ---------------------------------------------------------------------------------------------------------

    private NodeResult Sequence(Walk walk, JsonArray nodes, Scope scope)
    {
        var context = new Dictionary<string, TypedValue>(scope.Context, StringComparer.Ordinal);
        foreach (var node in nodes.OfType<JsonObject>())
        {
            var result = Node(walk, node, scope with { Context = context });
            if (result.Outcome != Outcome.Succeeded)
            {
                return result with { Context = context };
            }

            foreach (var (name, value) in result.Exposed ?? [])
            {
                context[name] = value;
            }
        }

        return new NodeResult(Outcome.Succeeded, Context: context);
    }

    private NodeResult Node(Walk walk, JsonObject node, Scope scope) => FlowTree.Kind(node) switch
    {
        "choose" => Choose(walk, node, scope),
        "parallel" => Parallel(walk, node, scope),
        "foreach" => Foreach(walk, node, scope),
        "try" => Try(walk, node, scope),
        "stop" => Stop(walk, node, scope),
        "subflow" => Subflow(walk, node, scope),
        _ => StepNode(walk, node, scope),
    };

    private NodeResult StepNode(Walk walk, JsonObject node, Scope scope)
    {
        var id = (string)node["id"]!;
        var versionId = StepTypeVersion(walk, node);
        var row = Row(walk, node, id, "step", scope, versionId);
        switch (row.State)
        {
            case "succeeded" or "skipped":
                return new NodeResult(Outcome.Succeeded, Exposed: StepContext(walk, id, row));
            case "failed":
                return new NodeResult(Outcome.Failed, StepFailure(walk, row));
            case "cancelled" when scope.Cancelling is not null:
                return new NodeResult(Outcome.Cancelled);
            case "cancelled":
                // Cancelled without a cancellation of the run or a sibling: the agent stopped it on its own.
                return new NodeResult(Outcome.Failed, new Failure("internal", "step_failed", new JsonObject { ["step"] = id }, id, "cancelled"));
            case "running":
                if (scope.Cancelling is not null)
                {
                    walk.Cancels.Add(new StepCancellation(walk.Run.Id, row.Id, scope.Cancelling));
                }

                return NodeResult.Running;
            case "waiting_retry" when scope.Cancelling is not null:
                Move(walk, row, "cancelled", scope.Cancelling);
                return new NodeResult(Outcome.Cancelled);
            case "waiting_retry" when row.NextAttemptAt > walk.Now:
                return NodeResult.Running;
            case "waiting_retry":
                Move(walk, row, "pending", "retry_due");
                Execute(walk.Tx, "UPDATE step_runs SET next_attempt_at = NULL WHERE id = @id;", ("@id", row.Id));
                break;
        }

        // Pending.
        if (scope.Cancelling is not null)
        {
            Move(walk, row, "cancelled", scope.Cancelling);
            return new NodeResult(Outcome.Cancelled);
        }

        if (versionId is null || ManifestOf(versionId) is not { } manifest)
        {
            return FailUnstarted(walk, row, "internal", "step_type_unavailable", new JsonObject { ["step"] = id, ["uses"] = (string)node["uses"]! });
        }

        // A resumed step gets a new set of tries (CA-009.6).
        if (row.AttemptsUsed >= row.MaxAttempts)
        {
            Execute(walk.Tx, "UPDATE step_runs SET max_attempts = attempts_used + @n WHERE id = @id;",
                ("@n", RetryPolicy.Of(node["retry"], settings).MaxAttempts), ("@id", row.Id));
        }

        var inputs = walk.Store.Inputs(row.Id);
        if (inputs is null && walk.Run.IsolatedNodeId == id && walk.Store.Inputs(IsolatedInputsKey(id)) is { } isolated)
        {
            // A step run alone: the inputs given or captured at the request, never resolved again (CA-025.4).
            inputs = isolated;
            walk.Store.WriteInputs(row.Id, inputs);
        }

        if (inputs is null)
        {
            var given = node["with"]?.AsObject();
            var resolved = new JsonObject();
            foreach (var (name, input) in manifest.Inputs.OrderBy(i => i.Key, StringComparer.Ordinal))
            {
                JsonNode? value;
                if (given is not null && given.TryGetPropertyValue(name, out var written))
                {
                    var result = Evaluator(walk).Resolve(written, scope.Context, input.Type);
                    if (!result.Succeeded)
                    {
                        Log.InputUnresolved(logger, walk.Run.Id, id, name, Code(result.Problem!.Value));
                        return FailUnstarted(walk, row, "permanent", "input_unresolved", new JsonObject
                        {
                            ["step"] = id,
                            ["input"] = name,
                            ["problem"] = Code(result.Problem!.Value),
                        });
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
            walk.Store.WriteInputs(row.Id, inputs);
        }

        var (stepType, version) = Uses(node);
        walk.Ready.Add(new ReadyStep(walk.Run.Id, walk.Run.EnvironmentId, row.Id, stepType, version, versionId, inputs, Timeout(node),
            [.. Capabilities(versionId)], ContractVersion(versionId), walk.Run.FlowId, id, Credentials(manifest, node)));
        return NodeResult.Running;
    }

    private NodeResult Choose(Walk walk, JsonObject node, Scope scope)
    {
        var id = (string)node["id"]!;
        var row = Row(walk, node, id, "choose", scope, null);
        if (Settled(walk, row, scope) is { } settled)
        {
            return settled;
        }

        var branches = node["choose"]!.AsArray().OfType<JsonObject>().ToList();
        int chosen;
        if (walk.Store.Inputs(row.Id) is { } decided)
        {
            chosen = FlowTree.WholeNumber(JsonNode.Parse(decided)!["branch"]!);
        }
        else
        {
            chosen = -1;
            for (var i = 0; i < branches.Count; i++)
            {
                if (branches[i].ContainsKey("otherwise"))
                {
                    chosen = i;
                    break;
                }

                var condition = Evaluator(walk).Resolve(branches[i]["when"], scope.Context, FlowType.BoolType);
                if (!condition.Succeeded)
                {
                    Move(walk, row, "running", "condition_unresolved");
                    var failure = new Failure("permanent", "condition_unresolved", new JsonObject { ["step"] = id, ["branch"] = i, ["problem"] = Code(condition.Problem!.Value) }, id,
                        "condition_unresolved");
                    Move(walk, row, "failed", "condition_unresolved", failure.Category);
                    return new NodeResult(Outcome.Failed, failure);
                }

                if (condition.Value is JsonValue v && v.TryGetValue<bool>(out var yes) && yes)
                {
                    chosen = i;
                    break;
                }
            }

            // The decision is kept before the branch starts (ADR-005, D3).
            walk.Store.WriteInputs(row.Id, new JsonObject { ["branch"] = chosen }.ToJsonString());
        }

        if (row.State == "pending")
        {
            Move(walk, row, "running", "branch_chosen");
            for (var i = 0; i < branches.Count; i++)
            {
                if (i != chosen)
                {
                    Skip(walk, FlowTree.Branch(branches[i]), scope with { ParentRowId = row.Id });
                }
            }
        }

        if (chosen < 0)
        {
            return Complete(walk, row, new NodeResult(Outcome.Succeeded), null, scope);
        }

        var result = Sequence(walk, FlowTree.Branch(branches[chosen])!, scope with { ParentRowId = row.Id });
        return Complete(walk, row, result, FlowTree.BranchOutputs(branches[chosen]), scope);
    }

    private NodeResult Parallel(Walk walk, JsonObject node, Scope scope)
    {
        var id = (string)node["id"]!;
        var row = Row(walk, node, id, "parallel", scope, null);
        if (row.State == "succeeded")
        {
            // Inner steps stay visible after the block: walk the finished branches to expose them.
            return Branches(walk, node, row, scope);
        }

        if (Settled(walk, row, scope) is { } settled)
        {
            return settled;
        }

        if (row.State == "pending")
        {
            Move(walk, row, "running", "started");
        }

        return Branches(walk, node, row, scope);
    }

    private NodeResult Branches(Walk walk, JsonObject node, StepRow row, Scope scope)
    {
        var block = node["parallel"]!.AsObject();
        var branches = block["branches"]!.AsArray().OfType<JsonObject>().Select(b => b["steps"]!.AsArray()).ToList();
        var inner = scope with { ParentRowId = row.Id };
        var marks = (walk.Ready.Count, walk.Cancels.Count);
        var results = branches.Select(b => Sequence(walk, b, inner)).ToList();
        if (inner.Cancelling is null && (string?)block["on_failure"] != "wait" && results.Any(r => r.Outcome is Outcome.Failed or Outcome.Stopped))
        {
            // DEC-58: the siblings of a failed branch are cancelled, those waiting for a retry included.
            Rewind(walk, marks);
            var cancelling = inner with { Cancelling = "sibling_failed" };
            results = [.. results.Select((r, i) => r.Outcome is Outcome.Failed or Outcome.Stopped ? r : Sequence(walk, branches[i], cancelling))];
        }

        if (results.Any(r => r.Outcome == Outcome.Running))
        {
            return NodeResult.Running;
        }

        var combined = results.FirstOrDefault(r => r.Outcome == Outcome.Stopped)
            ?? results.FirstOrDefault(r => r.Outcome == Outcome.Failed)
            ?? results.FirstOrDefault(r => r.Outcome == Outcome.Cancelled);
        if (combined is not null)
        {
            return Complete(walk, row, combined, null, scope);
        }

        var context = new Dictionary<string, TypedValue>(scope.Context, StringComparer.Ordinal);
        foreach (var result in results)
        {
            foreach (var (name, value) in result.Context ?? [])
            {
                context[name] = value;
            }
        }

        var exposed = Complete(walk, row, new NodeResult(Outcome.Succeeded, Context: context), block["outputs"] as JsonObject, scope);
        if (exposed.Outcome != Outcome.Succeeded)
        {
            return exposed;
        }

        // Inner steps of the branches are visible after the block (ADR-005), with the block's own outputs.
        var all = new Dictionary<string, TypedValue>(StringComparer.Ordinal);
        foreach (var (name, value) in context.Where(c => !scope.Context.ContainsKey(c.Key) || !ReferenceEquals(scope.Context[c.Key], c.Value)))
        {
            all[name] = value;
        }

        foreach (var (name, value) in exposed.Exposed ?? [])
        {
            all[name] = value;
        }

        return exposed with { Exposed = all };
    }

    private NodeResult Foreach(Walk walk, JsonObject node, Scope scope)
    {
        var id = (string)node["id"]!;
        var row = Row(walk, node, id, "foreach", scope, null);
        if (row.State == "succeeded" && walk.Store.Outputs(row.Id).TryGetValue(IterationsOutput, out var done))
        {
            return new NodeResult(Outcome.Succeeded, Exposed: BlockStatus(id, row.State, done));
        }

        if (Settled(walk, row, scope) is { } settled)
        {
            return settled;
        }

        var loop = node["foreach"]!.AsObject();
        JsonArray items;
        FlowType itemType;
        if (walk.Store.Inputs(row.Id) is { } recorded)
        {
            var parsed = JsonNode.Parse(recorded)!;
            items = parsed["items"]!.AsArray();
            itemType = FlowType.Parse((string?)parsed["type"]) ?? Dynamic;
        }
        else
        {
            var resolved = Evaluator(walk).Resolve(loop["items"], scope.Context);
            if (!resolved.Succeeded || resolved.Value is not JsonArray list)
            {
                Move(walk, row, "running", "items_unresolved");
                var failure = new Failure("permanent", "items_unresolved", new JsonObject
                {
                    ["step"] = id,
                    ["problem"] = resolved.Succeeded ? "wrong_type" : Code(resolved.Problem!.Value),
                }, id, "items_unresolved");
                Move(walk, row, "failed", "items_unresolved", failure.Category);
                return new NodeResult(Outcome.Failed, failure);
            }

            items = list;
            itemType = ItemType((string)loop["items"]!, scope.Context);
            // The list is evaluated and kept once (ADR-005), with its type, before any iteration starts.
            walk.Store.WriteInputs(row.Id, new JsonObject { ["items"] = items.DeepClone(), ["type"] = itemType.ToString() }.ToJsonString());
        }

        var limit = loop["max_iterations"] is JsonValue max ? FlowTree.WholeNumber(max) : settings.DefaultMaxIterations;
        if (items.Count > limit)
        {
            // CA-002.4: reaching the limit is a failure that names the limit and the iteration.
            if (row.State == "pending")
            {
                Move(walk, row, "running", "loop_limit");
            }

            var failure = new Failure("permanent", "loop_limit", new JsonObject { ["step"] = id, ["limit"] = limit, ["iteration"] = limit + 1 }, id, "loop_limit");
            Move(walk, row, "failed", "loop_limit", failure.Category);
            return new NodeResult(Outcome.Failed, failure);
        }

        if (row.State == "pending")
        {
            Move(walk, row, "running", "started");
        }

        var body = loop["steps"]!.AsArray();
        var first = (string)body.OfType<JsonObject>().First()["id"]!;
        var parallel = (string?)loop["mode"] == "parallel";
        var width = parallel ? (loop["max_parallel"] is JsonValue w ? FlowTree.WholeNumber(w) : settings.DefaultMaxParallel) : 1;
        var marks = (walk.Ready.Count, walk.Cancels.Count);
        var results = Iterations(walk, row, loop, items, itemType, body, first, width, scope.Cancelling, scope);
        if (scope.Cancelling is null && results.Any(r => r is { Outcome: Outcome.Failed or Outcome.Stopped }))
        {
            Rewind(walk, marks);
            results = Iterations(walk, row, loop, items, itemType, body, first, width, "sibling_failed", scope, results);
        }

        if (results.Any(r => r is { Outcome: Outcome.Running }))
        {
            return NodeResult.Running;
        }

        var ended = results.FirstOrDefault(r => r?.Outcome == Outcome.Stopped)
            ?? results.FirstOrDefault(r => r?.Outcome == Outcome.Failed)
            ?? results.FirstOrDefault(r => r?.Outcome == Outcome.Cancelled);
        if (ended is not null)
        {
            return Complete(walk, row, ended, null, scope);
        }

        if (results.Any(r => r is null))
        {
            // Iterations not started yet while a cancellation keeps new ones from starting.
            return scope.Cancelling is null ? NodeResult.Running : Complete(walk, row, new NodeResult(Outcome.Cancelled), null, scope);
        }

        // Each iteration has its own outputs (CA-010.4); the block's outputs are the list of them (ADR-005).
        var entries = new JsonArray();
        foreach (var result in results)
        {
            var entry = new JsonObject();
            foreach (var (name, value) in loop["outputs"]?.AsObject() ?? [])
            {
                var resolved = Evaluator(walk).Resolve(value, result!.Context!);
                if (!resolved.Succeeded)
                {
                    var failure = new Failure("permanent", "output_unresolved", new JsonObject { ["step"] = id, ["output"] = name, ["problem"] = Code(resolved.Problem!.Value) }, id,
                        "output_unresolved");
                    Move(walk, row, "failed", "output_unresolved", failure.Category);
                    return new NodeResult(Outcome.Failed, failure);
                }

                entry[name] = resolved.Value;
            }

            entries.Add(entry);
        }

        var output = new StepOutputValue(IterationsOutput, "list<object>", entries.ToJsonString());
        walk.Store.WriteOutputs(row.Id, [output]);
        Move(walk, row, "succeeded", "completed");
        return new NodeResult(Outcome.Succeeded, Exposed: BlockStatus(id, "succeeded", output));
    }

    /// <summary>Walks the iterations of a loop: the started ones always, new ones while fewer than
    /// <paramref name="width"/> run and nothing failed. An entry is null for an iteration not started.</summary>
    private List<NodeResult?> Iterations(
        Walk walk, StepRow row, JsonObject loop, JsonArray items, FlowType itemType, JsonArray body, string first, int width, string? cancelling, Scope scope,
        List<NodeResult?>? earlier = null)
    {
        var results = new List<NodeResult?>();
        var active = 0;
        var failed = false;
        for (var i = 0; i < items.Count; i++)
        {
            if (earlier?[i] is { Outcome: Outcome.Failed or Outcome.Stopped } kept)
            {
                results.Add(kept);
                continue;
            }

            var path = scope.Path.Length == 0 ? i.ToString(CultureInfo.InvariantCulture) : $"{scope.Path}.{i.ToString(CultureInfo.InvariantCulture)}";
            var started = walk.Rows.ContainsKey((first, path));
            if (!started && (cancelling is not null || failed || active >= width))
            {
                results.Add(null);
                continue;
            }

            var context = new Dictionary<string, TypedValue>(scope.Context, StringComparer.Ordinal)
            {
                [(string)loop["as"]!] = new(itemType, items[i]?.DeepClone()),
                ["iteration.index"] = new(FlowType.IntType, (long)i),
            };
            var result = Sequence(walk, body, new Scope(row.Id, path, context, cancelling));
            results.Add(result);
            if (result.Outcome == Outcome.Running)
            {
                active++;
            }
            else if (result.Outcome is Outcome.Failed or Outcome.Stopped)
            {
                failed = true;
            }
        }

        return results;
    }

    private NodeResult Try(Walk walk, JsonObject node, Scope scope)
    {
        var id = (string)node["id"]!;
        var row = Row(walk, node, id, "try", scope, null);
        if (Settled(walk, row, scope) is { } settled)
        {
            return settled;
        }

        if (row.State == "pending")
        {
            Move(walk, row, "running", "started");
        }

        var block = node["try"]!.AsObject();
        var inner = scope with { ParentRowId = row.Id };
        var protectedSteps = Sequence(walk, block["steps"]!.AsArray(), inner);
        if (protectedSteps.Outcome != Outcome.Failed || scope.Cancelling is not null)
        {
            return Complete(walk, row, protectedSteps, block["outputs"] as JsonObject, scope);
        }

        // RF-003, CA-003.4: the catch receives the step, category and (masked) message of the error.
        var failure = protectedSteps.Failure!;
        var context = new Dictionary<string, TypedValue>(scope.Context, StringComparer.Ordinal)
        {
            ["error"] = new(FlowType.ObjectType, new JsonObject
            {
                ["step"] = failure.Step ?? string.Empty,
                ["category"] = failure.Category,
                ["message"] = failure.Message,
            }),
        };
        var handled = Sequence(walk, FlowTree.Body(block["catch"])!, inner with { Context = context });
        if (handled.Outcome != Outcome.Succeeded)
        {
            return Complete(walk, row, handled, null, scope);
        }

        return (string?)block["outcome"] == "recovered"
            ? Complete(walk, row, handled, (block["catch"] as JsonObject)?["outputs"] as JsonObject, scope)
            : Complete(walk, row, new NodeResult(Outcome.Failed, failure), null, scope);
    }

    private NodeResult Stop(Walk walk, JsonObject node, Scope scope)
    {
        var id = (string)node["id"]!;
        var row = Row(walk, node, id, "stop", scope, null);
        var spec = node["stop"]!.AsObject();
        switch (row.State)
        {
            case "succeeded":
                var kept = JsonNode.Parse(walk.Store.Inputs(row.Id) ?? "{}")!;
                return new NodeResult(Outcome.Stopped, Stop: new StopInfo((string?)kept["status"] ?? (string)spec["status"]!, (string?)kept["message"] ?? string.Empty, id));
            case "cancelled":
                return new NodeResult(Outcome.Cancelled);
            case "failed":
                return new NodeResult(Outcome.Failed, StepFailure(walk, row));
        }

        if (scope.Cancelling is not null)
        {
            Move(walk, row, "cancelled", scope.Cancelling);
            return new NodeResult(Outcome.Cancelled);
        }

        var message = Evaluator(walk).Resolve(spec["message"], scope.Context, FlowType.StringType);
        var text = message.Succeeded ? (string?)message.Value ?? string.Empty : (string)spec["message"]!;
        var status = (string)spec["status"]!;
        walk.Store.WriteInputs(row.Id, new JsonObject { ["status"] = status, ["message"] = text }.ToJsonString());
        Move(walk, row, "running", "stop");
        Move(walk, row, "succeeded", "stop");
        return new NodeResult(Outcome.Stopped, Stop: new StopInfo(status, text, id));
    }

    private NodeResult Subflow(Walk walk, JsonObject node, Scope scope)
    {
        var id = (string)node["id"]!;
        var row = Row(walk, node, id, "subflow", scope, null);
        switch (row.State)
        {
            case "succeeded":
                return new NodeResult(Outcome.Succeeded, Exposed: StepContext(walk, id, row));
            case "failed":
                return new NodeResult(Outcome.Failed, StepFailure(walk, row));
            case "cancelled":
                return scope.Cancelling is not null
                    ? new NodeResult(Outcome.Cancelled)
                    : new NodeResult(Outcome.Failed, new Failure("internal", "subflow_failed", new JsonObject { ["step"] = id }, id, "cancelled"));
            case "pending" when scope.Cancelling is not null:
                Move(walk, row, "cancelled", scope.Cancelling);
                return new NodeResult(Outcome.Cancelled);
            case "pending":
                return StartSubflow(walk, node, row, scope);
        }

        // Running: follow the child run (DEC-20, synchronous).
        var child = ReadRun(walk.Tx, row.ChildRunId!);
        if (child is null)
        {
            return FailRunning(walk, row, "internal", "subflow_failed", new JsonObject { ["step"] = id });
        }

        var timedOut = node["timeout"] is JsonValue limit && row.StartedAt is { } started && walk.Now >= started + (long)Duration((string)limit!).TotalMilliseconds;
        var stopping = scope.Cancelling ?? (timedOut ? "subflow_timeout" : null);
        switch (child.State)
        {
            case "succeeded":
                var outputs = ChildOutputs(child);
                walk.Store.WriteOutputs(row.Id, [.. outputs.Select(o => new StepOutputValue(o.Key, Dynamic.ToString(), o.Value?.ToJsonString() ?? "null"))]);
                Move(walk, row, "succeeded", "completed");
                return new NodeResult(Outcome.Succeeded, Exposed: StepContext(walk, id, row with { State = "succeeded" }));
            case "failed" or "expired":
                return FailRunning(walk, row, timedOut ? "timeout" : child.FailureCategory ?? "internal", timedOut ? "subflow_timeout" : "subflow_failed",
                    new JsonObject { ["step"] = id, ["run"] = child.Id });
            case "cancelled" when scope.Cancelling is not null:
                Move(walk, row, "cancelled", scope.Cancelling);
                return new NodeResult(Outcome.Cancelled);
            case "cancelled":
                return FailRunning(walk, row, timedOut ? "timeout" : "internal", timedOut ? "subflow_timeout" : "subflow_failed", new JsonObject { ["step"] = id, ["run"] = child.Id });
        }

        if (stopping is not null && child.CancelRequestedAt is null)
        {
            Execute(walk.Tx, "UPDATE runs SET cancel_requested_at = @now, cancel_requested_by = @by WHERE id = @id AND cancel_requested_at IS NULL;",
                ("@now", walk.Now), ("@by", System), ("@id", child.Id));
        }

        return NodeResult.Running;
    }

    /// <summary>Starts the child run of a subflow node: the published version named in the flow, its parameters
    /// resolved in the parent's context, a run of its own that starts at once (it does not wait in the queue, so a
    /// full queue never blocks the parent that holds a place; DEC-120).</summary>
    private NodeResult StartSubflow(Walk walk, JsonObject node, StepRow row, Scope scope)
    {
        var id = (string)node["id"]!;
        Move(walk, row, "running", "subflow_started");
        if (Depth(walk.Tx, walk.Run.Id) + 1 > settings.MaxSubflowDepth)
        {
            return FailRunning(walk, row, "permanent", "subflow_depth", new JsonObject { ["step"] = id, ["limit"] = settings.MaxSubflowDepth });
        }

        var reference = (string)node["flow"]!;
        var at = reference.LastIndexOf('@');
        var key = reference[..at];
        var number = int.Parse(reference[(at + 1)..], CultureInfo.InvariantCulture);
        string? versionId = null;
        string? flowId = null;
        using (var command = Command(walk.Tx, """
            SELECT v.id, f.id FROM flow_versions v JOIN flows f ON f.id = v.flow_id
            WHERE f.environment_id = @environment AND f.flow_key = @key AND v.version_number = @number;
            """, ("@environment", walk.Run.EnvironmentId), ("@key", key), ("@number", number)))
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                (versionId, flowId) = (reader.GetString(0), reader.GetString(1));
            }
        }

        if (versionId is null || Flow(walk.Tx, versionId) is not { } childFlow)
        {
            return FailRunning(walk, row, "permanent", "subflow_unavailable", new JsonObject { ["step"] = id, ["flow"] = reference });
        }

        var parameters = new List<RunParameter>();
        var given = node["with"] as JsonObject ?? [];
        foreach (var (name, spec) in childFlow["params"]?.AsObject() ?? [])
        {
            var type = FlowType.Parse((string?)spec!["type"]) ?? FlowType.ObjectType;
            JsonNode? value;
            if (given.TryGetPropertyValue(name, out var written))
            {
                var resolved = Evaluator(walk).Resolve(written, scope.Context, type);
                if (!resolved.Succeeded)
                {
                    return FailRunning(walk, row, "permanent", "input_unresolved", new JsonObject { ["step"] = id, ["input"] = name, ["problem"] = Code(resolved.Problem!.Value) });
                }

                value = resolved.Value;
            }
            else if (spec["default"] is { } fallback)
            {
                value = fallback.DeepClone();
            }
            else if ((bool?)spec["required"] == true)
            {
                return FailRunning(walk, row, "permanent", "subflow_parameter_missing", new JsonObject { ["step"] = id, ["input"] = name });
            }
            else
            {
                continue;
            }

            parameters.Add(new RunParameter(name, type.ToString(), value?.ToJsonString() ?? "null"));
        }

        var childId = RunRows.Insert(walk.Tx, transitions, clock, data, new RunRows.NewRun(
            walk.Run.EnvironmentId, flowId!, versionId, key, number, walk.Run.Priority, "subflow", walk.Run.TriggeredBy, parameters,
            ParentStepRunId: row.Id, Started: true));
        Execute(walk.Tx, "UPDATE step_runs SET child_run_id = @child WHERE id = @id;", ("@child", childId), ("@id", row.Id));
        return NodeResult.Running;
    }

    private Dictionary<string, JsonNode?> ChildOutputs(RunRow child)
    {
        try
        {
            using var store = RunStore.Open(data.RunDirectory(child.StorePath));
            return JsonNode.Parse(store.Result()?.OutputsJson ?? "{}") is JsonObject o ? o.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) : [];
        }
        catch (FileNotFoundException)
        {
            return new Dictionary<string, JsonNode?>();
        }
    }

    private int Depth(SqliteTransaction tx, string runId)
    {
        var depth = 0;
        var parent = Scalar(tx, "SELECT parent_step_run_id FROM runs WHERE id = @id;", ("@id", runId)) as string;
        while (parent is not null && depth <= settings.MaxSubflowDepth)
        {
            depth++;
            parent = Scalar(tx, "SELECT r.parent_step_run_id FROM step_runs s JOIN runs r ON r.id = s.run_id WHERE s.id = @id;", ("@id", parent)) as string;
        }

        return depth;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Block helpers
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>The result of a block that already ended, without walking it again; null while it is pending or
    /// running. A succeeded block exposes its recorded outputs.</summary>
    private NodeResult? Settled(Walk walk, StepRow row, Scope scope)
    {
        switch (row.State)
        {
            case "succeeded" or "skipped":
                return new NodeResult(Outcome.Succeeded, Exposed: StepContext(walk, row.NodeId, row));
            case "cancelled":
                return new NodeResult(Outcome.Cancelled);
            case "pending" when scope.Cancelling is not null:
                Move(walk, row, "cancelled", scope.Cancelling);
                return new NodeResult(Outcome.Cancelled);
            default:
                // Failed blocks are walked again: the failure comes from the step that caused it.
                return null;
        }
    }

    /// <summary>Ends a block row with the outcome of its body; on success resolves the block's outputs in the
    /// body's context and keeps them, so that later nodes see <c>steps.&lt;block&gt;.outputs</c> (ADR-005).</summary>
    private NodeResult Complete(Walk walk, StepRow row, NodeResult body, JsonObject? outputs, Scope scope)
    {
        if (body.Outcome == Outcome.Running)
        {
            return body;
        }

        if (body.Outcome != Outcome.Succeeded)
        {
            Finish(walk, row, body);
            return body with { Context = null, Exposed = null };
        }

        var values = new List<StepOutputValue>();
        var context = body.Context ?? scope.Context;
        foreach (var (name, value) in outputs ?? [])
        {
            var resolved = Evaluator(walk).Resolve(value, context);
            if (!resolved.Succeeded)
            {
                var failure = new Failure("permanent", "output_unresolved", new JsonObject { ["step"] = row.NodeId, ["output"] = name, ["problem"] = Code(resolved.Problem!.Value) },
                    row.NodeId, "output_unresolved");
                Finish(walk, row, new NodeResult(Outcome.Failed, failure));
                return new NodeResult(Outcome.Failed, failure);
            }

            values.Add(new StepOutputValue(name, TypeOf(value, context).ToString(), resolved.Value?.ToJsonString() ?? "null"));
        }

        if (values.Count > 0)
        {
            walk.Store.WriteOutputs(row.Id, values);
        }

        if (row.State != "succeeded")
        {
            Finish(walk, row, body);
        }

        return new NodeResult(Outcome.Succeeded, Context: body.Context, Exposed: StepContext(walk, row.NodeId, row with { State = "succeeded" }));
    }

    /// <summary>Moves a block row that is still running to the state its body ended in.</summary>
    private void Finish(Walk walk, StepRow row, NodeResult body)
    {
        var current = walk.Rows.TryGetValue((row.NodeId, row.Path), out var latest) ? latest : row;
        if (current.State is not ("running" or "pending"))
        {
            return;
        }

        if (current.State == "pending")
        {
            Move(walk, current, "running", "started");
            current = walk.Rows[(row.NodeId, row.Path)];
        }

        switch (body.Outcome)
        {
            case Outcome.Succeeded:
                Move(walk, current, "succeeded", "completed");
                break;
            case Outcome.Stopped:
                Move(walk, current, body.Stop!.Status == "succeeded" ? "succeeded" : "failed", "stopped", body.Stop.Status == "succeeded" ? null : "permanent");
                break;
            case Outcome.Failed:
                Move(walk, current, "failed", body.Failure!.Code, body.Failure.Category);
                break;
            case Outcome.Cancelled:
                Move(walk, current, "cancelled", "cancelled");
                break;
        }
    }

    /// <summary>Creates the nodes of a branch that was not taken as skipped (RF-023), nested blocks included; the
    /// body of a loop that never ran has no iterations to create.</summary>
    private void Skip(Walk walk, JsonArray? nodes, Scope scope)
    {
        foreach (var node in nodes?.OfType<JsonObject>() ?? [])
        {
            var id = (string)node["id"]!;
            var kind = FlowTree.Kind(node);
            if (!walk.Rows.TryGetValue((id, scope.Path), out var row))
            {
                row = Create(walk, id, kind, scope, kind == "step" ? StepTypeVersion(walk, node) : null, 1, "skipped");
            }

            if (kind != "foreach")
            {
                foreach (var inner in FlowTree.Sequences(node))
                {
                    Skip(walk, inner, scope with { ParentRowId = row.Id });
                }
            }
        }
    }

    /// <summary>Forgets the ready steps and cancellations a walk added since <paramref name="marks"/>, before the
    /// same nodes are walked again under a cancellation.</summary>
    private static void Rewind(Walk walk, (int Ready, int Cancels) marks)
    {
        walk.Ready.RemoveRange(marks.Ready, walk.Ready.Count - marks.Ready);
        walk.Cancels.RemoveRange(marks.Cancels, walk.Cancels.Count - marks.Cancels);
    }

    /// <summary>What later nodes see of a node that ended: its status and outputs (ADR-005).</summary>
    private static Dictionary<string, TypedValue> StepContext(Walk walk, string id, StepRow row)
    {
        var context = new Dictionary<string, TypedValue>(StringComparer.Ordinal)
        {
            [$"steps.{id}.status"] = new(FlowType.StringType, row.State),
        };
        if (row.State != "succeeded")
        {
            return context;
        }

        foreach (var output in walk.Store.Outputs(row.Id).Values)
        {
            if (output.Name == IterationsOutput)
            {
                context[$"steps.{id}.outputs"] = new(FlowType.ListOf(FlowType.ObjectType), JsonNode.Parse(output.ValueJson));
            }
            else
            {
                context[$"steps.{id}.outputs.{output.Name}"] = new(FlowType.Parse(output.Type) ?? Dynamic, JsonNode.Parse(output.ValueJson));
            }
        }

        return context;
    }

    private static Dictionary<string, TypedValue> BlockStatus(string id, string state, StepOutputValue iterations) => new(StringComparer.Ordinal)
    {
        [$"steps.{id}.status"] = new(FlowType.StringType, state),
        [$"steps.{id}.outputs"] = new(FlowType.ListOf(FlowType.ObjectType), JsonNode.Parse(iterations.ValueJson)),
    };

    /// <summary>The type of a value as the flow writes it: an expression's type, text for interpolation and plain
    /// text, dynamic when only the run knows it.</summary>
    private FlowType TypeOf(JsonNode? value, Dictionary<string, TypedValue> context)
    {
        if (value is not JsonValue text || !text.TryGetValue<string>(out var source))
        {
            return Dynamic;
        }

        var template = ExpressionTemplate.Parse(source);
        if (!template.IsWholeExpression)
        {
            return FlowType.StringType;
        }

        var check = types.Check(template.Expressions[0].Source, context.ToDictionary(c => c.Key, c => c.Value.Type, StringComparer.Ordinal));
        return check is { Issues.Count: 0, Kind: ResultKind.Known, Type: { } known } ? known : Dynamic;
    }

    /// <summary>The item type of a loop's list, from the type of its expression; dynamic when unknown.</summary>
    private FlowType ItemType(string items, Dictionary<string, TypedValue> context) =>
        TypeOf(JsonValue.Create(items), context) is { IsList: true, Item: { } item } ? item : Dynamic;

    /// <summary>The evaluator of a walk: with the calendars of the run's environment for the <c>calendar.*</c>
    /// functions (RF-022), read in the walk's transaction; without calendars, those calls fail at run time.</summary>
    private IExpressionEvaluator Evaluator(Walk walk) =>
        walk.Expressions ??= calendars is null ? expressions : expressions.WithCalendars(new EnvironmentCalendars(calendars, walk.Run.EnvironmentId));

    /// <summary>What every expression of the run sees (ADR-005): the run and its parameters. Secrets never.</summary>
    private Dictionary<string, TypedValue> BaseContext(Walk walk)
    {
        var run = walk.Run;
        var context = new Dictionary<string, TypedValue>(StringComparer.Ordinal)
        {
            ["run.id"] = new(FlowType.StringType, run.Id),
            ["run.flow_id"] = new(FlowType.StringType, run.FlowId),
            ["run.flow_version"] = new(FlowType.IntType, run.FlowVersionNumber),
            ["run.environment"] = new(FlowType.StringType, run.EnvironmentId),
            ["run.trigger_kind"] = new(FlowType.StringType, run.TriggerKind),
            ["run.started_at"] = new(FlowType.DateTimeType, DateTimeOffset.FromUnixTimeMilliseconds(run.StartedAt).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)),
        };
        foreach (var parameter in walk.Store.Parameters().Values)
        {
            context[$"params.{parameter.Name}"] = new(FlowType.Parse(parameter.Type) ?? FlowType.ObjectType, JsonNode.Parse(parameter.ValueJson));
        }

        // A parameter the trigger did not give takes the default the flow declares (ADR-005, params).
        foreach (var (name, spec) in walk.Flow["params"] as JsonObject ?? [])
        {
            if (!context.ContainsKey($"params.{name}") && spec?["default"] is { } fallback)
            {
                context[$"params.{name}"] = new(FlowType.Parse((string?)spec["type"]) ?? FlowType.ObjectType, fallback.DeepClone());
            }
        }

        // RF-010: the configuration values of the environment, read only; one dynamic object (ADR-005).
        var values = new JsonObject();
        foreach (var (name, json) in config?.Values(run.EnvironmentId) ?? new Dictionary<string, string>())
        {
            values[name] = JsonNode.Parse(json);
        }

        context["config"] = new(Dynamic, values);

        // RF-028: the persistent state the flow declares, read when the expression is evaluated; an input is
        // resolved once and kept, so a later write never changes the path already taken (CA-002.2).
        foreach (var (key, value) in FlowState.Context(walk.Tx, run.EnvironmentId, run.FlowId, walk.Flow))
        {
            context[key] = value;
        }

        return context;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Failures
    // ---------------------------------------------------------------------------------------------------------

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

        var rows = Rows(tx, run.Id);
        var row = rows.Values.FirstOrDefault(s => s.Id == stepRunId);
        if (row is null || row.State != "pending")
        {
            return false;
        }

        var result = new JsonObject { ["step"] = row.NodeId };
        foreach (var (key, value) in details.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            result[key] = value;
        }

        try
        {
            using var store = RunStore.Open(data.RunDirectory(run.StorePath));
            var walk = new Walk(tx, run, store, new JsonObject(), rows, Now());
            FailUnstarted(walk, row, category, cause, result);
        }
        catch (FileNotFoundException)
        {
            // The next walk fails the run as interrupted; the step's own failure is still recorded.
            transitions.Apply(tx, new StateChange(EntityKind.StepRun, row.Id, "pending", "running", cause, System));
            transitions.Apply(tx, new StateChange(EntityKind.StepRun, row.Id, "running", "failed", cause, System));
            Execute(tx, "UPDATE step_runs SET started_at = @now, finished_at = @now, failure_category = @category WHERE id = @id;", ("@now", Now()), ("@category", category), ("@id", row.Id));
        }

        Log.StepFailedBeforeDispatch(logger, run.Id, row.NodeId, cause);
        // The failure moves the run on at once: a catch, the end of a branch, or the end of the run.
        AdvanceIn(tx, run.Id);
        tx.Commit();
        return true;
    }

    /// <summary>A step that cannot be dispatched (an input that cannot be resolved, a secret refused) fails before
    /// any attempt: the state machine has no pending → failed, so the step goes through running, with its own
    /// cause (RF-023). Its error is kept under the step run's id, as a code with details (DEC-92, item 4).</summary>
    private NodeResult FailUnstarted(Walk walk, StepRow row, string category, string cause, JsonObject details)
    {
        walk.Store?.WriteAttemptError(row.Id, new AttemptError(category, cause, details.ToJsonString()), clock.GetUtcNow());
        Move(walk, row, "running", cause);
        Execute(walk.Tx, "UPDATE step_runs SET started_at = @now WHERE id = @id;", ("@now", walk.Now), ("@id", row.Id));
        Move(walk, row, "failed", cause, category);
        return new NodeResult(Outcome.Failed, new Failure(category, cause, details, row.NodeId, cause));
    }

    /// <summary>Fails a running block row of its own (a subflow that could not start or whose run failed).</summary>
    private NodeResult FailRunning(Walk walk, StepRow row, string category, string cause, JsonObject details)
    {
        walk.Store.WriteAttemptError(row.Id, new AttemptError(category, cause, details.ToJsonString()), clock.GetUtcNow());
        Move(walk, row, "failed", cause, category);
        return new NodeResult(Outcome.Failed, new Failure(category, cause, details, row.NodeId, cause));
    }

    /// <summary>Why a failed step failed: the platform's code when it failed before any attempt, otherwise
    /// <c>step_failed</c> with the masked message of its last attempt (CA-003.6).</summary>
    private Failure StepFailure(Walk walk, StepRow row)
    {
        var category = row.FailureCategory ?? "internal";
        if (walk.Store.Error(row.Id) is { } own)
        {
            var details = JsonNode.Parse(own.DetailsJson) as JsonObject ?? new JsonObject { ["step"] = row.NodeId };
            return new Failure(own.Category, own.Message, details, row.NodeId, own.Message);
        }

        var attempt = Scalar(walk.Tx, "SELECT id FROM attempts WHERE step_run_id = @id AND number IS NOT NULL ORDER BY number DESC LIMIT 1;", ("@id", row.Id)) as string;
        var error = attempt is null ? null : walk.Store.Error(attempt);
        return new Failure(category, "step_failed", new JsonObject { ["step"] = row.NodeId }, row.NodeId, error?.Message ?? category);
    }

    /// <summary>Ends the run: the result goes to the run store first, then the state commits (D3). Step runs still
    /// pending (left by a resume) are skipped and those waiting for a retry cancelled.</summary>
    private void EndRun(Walk walk, string state, string? category, JsonObject? message, JsonObject? outputs)
    {
        foreach (var row in walk.Rows.Values.Where(r => r.State is "pending" or "waiting_retry").ToList())
        {
            Move(walk, row, row.State == "pending" ? "skipped" : "cancelled", "run_ended");
        }

        walk.Store?.WriteResult(state, message?.ToJsonString(), (outputs ?? []).ToJsonString(), clock.GetUtcNow());
        transitions.Apply(walk.Tx, new StateChange(EntityKind.Run, walk.Run.Id, "running", state,
            state == "succeeded" ? "completed" : (string?)message?["code"] ?? state, System));
        Execute(walk.Tx, "UPDATE runs SET finished_at = @now, failure_category = @category WHERE id = @id;", ("@now", walk.Now), ("@category", category), ("@id", walk.Run.Id));
        if (state == "failed")
        {
            Log.RunFailed(logger, walk.Run.Id, category ?? "-", (string?)message?["code"] ?? "-");
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Step runs
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>The step run of a node in a scope, created pending when the node is reached for the first time.</summary>
    private StepRow Row(Walk walk, JsonObject node, string id, string kind, Scope scope, string? stepTypeVersionId)
    {
        if (walk.Rows.TryGetValue((id, scope.Path), out var row))
        {
            return row;
        }

        var tries = kind == "step" ? RetryPolicy.Of(node["retry"], settings).MaxAttempts : 1;
        return Create(walk, id, kind, scope, stepTypeVersionId, tries, "pending");
    }

    private StepRow Create(Walk walk, string id, string kind, Scope scope, string? stepTypeVersionId, int maxAttempts, string state)
    {
        var rowId = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
        Execute(walk.Tx, """
            INSERT INTO step_runs (id, run_id, parent_step_run_id, node_id, iteration_path, kind, state, step_type_version_id, max_attempts)
            VALUES (@id, @run, @parent, @node, @path, @kind, @state, @version, @max);
            """, ("@id", rowId), ("@run", walk.Run.Id), ("@parent", scope.ParentRowId), ("@node", id), ("@path", scope.Path), ("@kind", kind),
            ("@state", state), ("@version", stepTypeVersionId), ("@max", maxAttempts));
        transitions.RecordCreation(walk.Tx, EntityKind.StepRun, rowId, state == "skipped" ? "branch_not_taken" : "reached", System);
        var row = new StepRow(rowId, id, scope.Path, kind, state, stepTypeVersionId, null, 0, maxAttempts, null, null, null);
        walk.Rows[(id, scope.Path)] = row;
        return row;
    }

    /// <summary>Moves a step run through the state machine and keeps the walk's copy current.</summary>
    private void Move(Walk walk, StepRow row, string to, string cause, string? category = null)
    {
        var current = walk.Rows.TryGetValue((row.NodeId, row.Path), out var latest) ? latest : row;
        transitions.Apply(walk.Tx, new StateChange(EntityKind.StepRun, current.Id, current.State, to, cause, System));
        long? started = current.StartedAt;
        if (to == "running")
        {
            started ??= walk.Now;
            Execute(walk.Tx, "UPDATE step_runs SET started_at = coalesce(started_at, @now) WHERE id = @id;", ("@now", walk.Now), ("@id", current.Id));
        }
        else if (to is "succeeded" or "failed" or "cancelled" or "skipped")
        {
            Execute(walk.Tx, "UPDATE step_runs SET finished_at = @now, failure_category = coalesce(@category, failure_category) WHERE id = @id;",
                ("@now", walk.Now), ("@category", category), ("@id", current.Id));
        }

        walk.Rows[(current.NodeId, current.Path)] = current with { State = to, StartedAt = started, FailureCategory = category ?? current.FailureCategory };
    }

    private Dictionary<(string Node, string Path), StepRow> Rows(SqliteTransaction tx, string runId)
    {
        using var command = Command(tx, """
            SELECT id, node_id, iteration_path, kind, state, step_type_version_id, failure_category, attempts_used, max_attempts, next_attempt_at, child_run_id, started_at
            FROM step_runs WHERE run_id = @run;
            """, ("@run", runId));
        using var reader = command.ExecuteReader();
        var rows = new Dictionary<(string, string), StepRow>();
        while (reader.Read())
        {
            var row = new StepRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt32(7), reader.GetInt32(8),
                reader.IsDBNull(9) ? null : reader.GetInt64(9), reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetInt64(11));
            rows[(row.NodeId, row.Path)] = row;
        }

        return rows;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Flow and catalog
    // ---------------------------------------------------------------------------------------------------------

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

    private string? StepTypeVersion(Walk walk, JsonObject node)
    {
        var (name, version) = Uses(node);
        var key = $"{name}@{version}";
        if (!walk.Versions.TryGetValue(key, out var id))
        {
            id = stepTypes.VersionId(walk.Run.EnvironmentId, name, version);
            id = id is not null && ManifestOf(id) is not null ? id : null;
            walk.Versions[key] = id;
        }

        return id;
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
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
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

    // ---------------------------------------------------------------------------------------------------------
    // Data access
    // ---------------------------------------------------------------------------------------------------------

    private RunRow? ReadRun(SqliteTransaction tx, string runId)
    {
        using var command = Command(tx, """
            SELECT r.id, r.state, r.environment_id, r.flow_id, r.flow_version_id, v.version_number, r.trigger_kind, coalesce(r.started_at, r.requested_at), r.store_path,
                   r.cancel_requested_at, r.failure_category, r.priority, r.triggered_by, r.isolated_node_id
            FROM runs r JOIN flow_versions v ON v.id = r.flow_version_id WHERE r.id = @id;
            """, ("@id", runId));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new RunRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5),
                reader.GetString(6), reader.GetInt64(7), reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetInt64(9), reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetString(11), reader.GetString(12), reader.IsDBNull(13) ? null : reader.GetString(13))
            : null;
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

    private enum Outcome
    {
        Running,
        Succeeded,
        Failed,
        Stopped,
        Cancelled,
    }

    /// <summary>How a node, a sequence or a block ended, or that it still runs. <see cref="Context"/> is the
    /// context at the end of a sequence; <see cref="Exposed"/> what a node adds to the context after it.</summary>
    private sealed record NodeResult(
        Outcome Outcome, Failure? Failure = null, StopInfo? Stop = null, Dictionary<string, TypedValue>? Context = null, Dictionary<string, TypedValue>? Exposed = null)
    {
        public static readonly NodeResult Running = new(Outcome.Running);
    }

    /// <summary>A failure: its category (RF-003), its code and details for the run's result, the step it came from
    /// and the masked message a catch receives.</summary>
    private sealed record Failure(string Category, string Code, JsonObject Details, string? Step, string Message);

    private sealed record StopInfo(string Status, string Message, string NodeId);

    /// <summary>Where a sequence runs: its enclosing block row, its iteration path, what its expressions see and,
    /// when set, why everything in it is being cancelled.</summary>
    private sealed record Scope(string? ParentRowId, string Path, Dictionary<string, TypedValue> Context, string? Cancelling);

    /// <summary>The state one walk works on: its transaction, the run, its store and flow, the step runs read once,
    /// and what the walk found to dispatch or to cancel.</summary>
    private sealed class Walk(SqliteTransaction tx, RunRow run, RunStore store, JsonObject flow, Dictionary<(string Node, string Path), StepRow> rows, long now)
    {
        public SqliteTransaction Tx { get; } = tx;

        public RunRow Run { get; } = run;

        public RunStore Store { get; } = store;

        public JsonObject Flow { get; } = flow;

        public Dictionary<(string Node, string Path), StepRow> Rows { get; } = rows;

        public long Now { get; } = now;

        public List<ReadyStep> Ready { get; } = [];

        public List<StepCancellation> Cancels { get; } = [];

        public Dictionary<string, string?> Versions { get; } = new(StringComparer.Ordinal);

        public IExpressionEvaluator? Expressions { get; set; }
    }

    /// <summary>The calendars of one environment as the expressions ask them (RF-022), by name. A calendar is read
    /// when an expression asks; a decision taken with it is kept before the walk acts (ADR-005, resume).</summary>
    private sealed class EnvironmentCalendars(IBusinessCalendars calendars, string environmentId) : IExpressionCalendars
    {
        public bool? IsBusinessDay(string calendar, DateOnly day) => calendars.Find(environmentId, calendar)?.IsBusinessDay(day);

        public DateOnly? NextBusinessDay(string calendar, DateOnly day) => calendars.Find(environmentId, calendar)?.Next(day);

        public DateOnly? PreviousBusinessDay(string calendar, DateOnly day) => calendars.Find(environmentId, calendar)?.Previous(day);
    }

    private sealed record RunRow(
        string Id, string State, string EnvironmentId, string FlowId, string FlowVersionId, int FlowVersionNumber, string TriggerKind, long StartedAt, string StorePath,
        long? CancelRequestedAt, string? FailureCategory, string Priority, string TriggeredBy, string? IsolatedNodeId);

    private sealed record StepRow(
        string Id, string NodeId, string Path, string Kind, string State, string? StepTypeVersionId, string? FailureCategory, int AttemptsUsed, int MaxAttempts,
        long? NextAttemptAt, string? ChildRunId, long? StartedAt);

    private static partial class Log
    {
        [LoggerMessage(EventId = 2201, EventName = "StepInputUnresolved", Level = LogLevel.Warning,
            Message = "Run {RunId}: input {Input} of step {StepId} could not be resolved ({Problem}); the step fails as permanent")]
        public static partial void InputUnresolved(ILogger logger, string runId, string stepId, string input, string problem);

        [LoggerMessage(EventId = 2202, EventName = "StepFailedBeforeDispatch", Level = LogLevel.Warning,
            Message = "Run {RunId}: step {StepId} cannot be dispatched ({Cause}); it fails before any attempt")]
        public static partial void StepFailedBeforeDispatch(ILogger logger, string runId, string stepId, string cause);

        [LoggerMessage(EventId = 2203, EventName = "RunFailed", Level = LogLevel.Information,
            Message = "Run {RunId} failed ({Category}, {Code})")]
        public static partial void RunFailed(ILogger logger, string runId, string category, string code);
    }
}
