using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Flow;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>The retry policy of a step (RF-003, ADR-005 <c>retry</c>): how many tries after the first, the interval
/// before each one and the failure categories that trigger it.</summary>
/// <param name="Max">Tries after the first one; 0 means the step never repeats.</param>
/// <param name="Exponential">Whether the interval doubles at each try (<c>backoff: exponential</c>).</param>
/// <param name="Initial">The interval before the first repeat.</param>
/// <param name="MaxInterval">The longest interval.</param>
/// <param name="On">The categories that trigger a repeat.</param>
public sealed record RetryPolicy(int Max, bool Exponential, TimeSpan Initial, TimeSpan MaxInterval, IReadOnlySet<string> On)
{
    /// <summary>The categories that repeat a step whose flow writes no <c>on</c>: the "retentativa padrão" column of
    /// RF-003. A permanent or internal failure repeats only when the flow says so (CA-003.2); an interrupted attempt
    /// repeats only when the step type is idempotent (RF-009, DEC-22).</summary>
    public static readonly IReadOnlySet<string> DefaultCategories = new HashSet<string>(StringComparer.Ordinal) { "transient", "timeout", "interrupted" };

    /// <summary>The policy of a step: its <c>retry</c>, or the installation defaults when it writes none.</summary>
    public static RetryPolicy Of(JsonNode? retry, RunEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (retry is not JsonObject spec)
        {
            return new RetryPolicy(options.DefaultRetries, true, options.DefaultRetryInitial, options.DefaultRetryMaxInterval, DefaultCategories);
        }

        var initial = spec["initial"] is JsonValue i ? RunEngine.Duration((string)i!) : options.DefaultRetryInitial;
        var longest = spec["max_interval"] is JsonValue m ? RunEngine.Duration((string)m!) : TimeSpan.FromTicks(Math.Max(options.DefaultRetryMaxInterval.Ticks, initial.Ticks));
        var on = spec["on"] is JsonArray list
            ? list.Select(c => (string)c!).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(DefaultCategories, StringComparer.Ordinal);
        return new RetryPolicy(FlowTree.WholeNumber(spec["max"]!), (string?)spec["backoff"] != "fixed", initial, longest, on);
    }

    /// <summary>Most attempts the step gets: the first one and <see cref="Max"/> repeats.</summary>
    public int MaxAttempts => Max + 1;

    /// <summary>Whether a failure of <paramref name="category"/> may repeat the step.</summary>
    public bool Repeats(string category, bool idempotent) => category switch
    {
        // RF-009: an interrupted attempt may have done its work; only an idempotent step is repeated (CA-009.3).
        "interrupted" => idempotent && On.Contains(category),
        _ => On.Contains(category),
    };

    /// <summary>The interval before repeat number <paramref name="repeat"/> (1 for the first repeat).</summary>
    public TimeSpan Delay(int repeat)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(repeat, 1);
        if (!Exponential)
        {
            return Initial <= MaxInterval ? Initial : MaxInterval;
        }

        var ticks = (double)Initial.Ticks * Math.Pow(2, Math.Min(repeat - 1, 40));
        return ticks >= MaxInterval.Ticks ? MaxInterval : TimeSpan.FromTicks((long)ticks);
    }
}

/// <summary>Decides, when an attempt fails, whether its step repeats (RF-003): the step's policy is read from the
/// published flow version of its run, so the decision is the same after any restart (RF-009). Used by the attempt
/// ledger, in the transaction that records the failure.</summary>
public sealed class StepRetries(RunEngineOptions? options = null)
{
    private readonly RunEngineOptions settings = options ?? new RunEngineOptions();
    private readonly ConcurrentDictionary<string, JsonObject?> flows = new(StringComparer.Ordinal);

    /// <summary>The interval before the next attempt, or null when the step does not repeat.</summary>
    /// <param name="tx">The ledger's transaction.</param>
    /// <param name="stepRunId">The step run whose attempt failed.</param>
    /// <param name="category">The failure category (RF-003).</param>
    /// <param name="idempotent">Whether the step type is idempotent (DEC-22).</param>
    public TimeSpan? Next(SqliteTransaction tx, string stepRunId, string category, bool idempotent)
    {
        ArgumentNullException.ThrowIfNull(tx);
        using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT s.node_id, s.attempts_used, s.max_attempts, r.flow_version_id, s.kind
            FROM step_runs s JOIN runs r ON r.id = s.run_id WHERE s.id = @id;
            """;
        command.Parameters.AddWithValue("@id", stepRunId);
        string node, version, kind;
        int used, most;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read())
            {
                return null;
            }

            (node, used, most, version, kind) = (reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4));
        }

        if (kind != "step" || used >= most || Flow(tx, version) is not { } flow || FlowTree.Find(flow, node) is not { } step)
        {
            return null;
        }

        var policy = RetryPolicy.Of(step["retry"], settings);
        return policy.Repeats(category, idempotent) ? (category == "interrupted" ? TimeSpan.Zero : policy.Delay(used)) : null;
    }

    private JsonObject? Flow(SqliteTransaction tx, string versionId) => flows.GetOrAdd(versionId, id =>
    {
        using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT content FROM flow_versions WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id);
        var content = command.ExecuteScalar() as string ?? string.Empty;
        return new FlowStructureValidator().Validate("flow", Encoding.UTF8.GetBytes(content)).Document as JsonObject;
    });
}

/// <summary>Reading the block tree of a flow document (ADR-005).</summary>
public static class FlowTree
{
    /// <summary>The block keys of a node, in the order the schema lists them.</summary>
    public static readonly IReadOnlyList<string> BlockKinds = ["choose", "parallel", "foreach", "try", "stop", "flow"];

    /// <summary>The kind of a node as <c>step_runs.kind</c> stores it.</summary>
    public static string Kind(JsonObject node) => node.ContainsKey("uses") ? "step" : BlockKinds.FirstOrDefault(node.ContainsKey) switch
    {
        "flow" => "subflow",
        { } block => block,
        null => "step",
    };

    /// <summary>An integer of the flow document, whatever number type the loader gave it.</summary>
    public static int WholeNumber(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return int.Parse(node.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The node with <paramref name="id"/> anywhere in the flow, the final action included.</summary>
    public static JsonObject? Find(JsonObject flow, string id)
    {
        ArgumentNullException.ThrowIfNull(flow);
        return Search(flow["steps"], id) ?? Search(flow["finally"]?["steps"], id);
    }

    /// <summary>Every sequence directly inside a node: the branches, the loop body, the protected steps and the
    /// catch.</summary>
    public static IEnumerable<JsonArray> Sequences(JsonObject node)
    {
        ArgumentNullException.ThrowIfNull(node);
        switch (Kind(node))
        {
            case "choose":
                foreach (var branch in node["choose"]!.AsArray().OfType<JsonObject>())
                {
                    if (Branch(branch) is { } steps)
                    {
                        yield return steps;
                    }
                }

                break;
            case "parallel":
                foreach (var branch in node["parallel"]!["branches"]!.AsArray().OfType<JsonObject>())
                {
                    yield return branch["steps"]!.AsArray();
                }

                break;
            case "foreach":
                yield return node["foreach"]!["steps"]!.AsArray();
                break;
            case "try":
                yield return node["try"]!["steps"]!.AsArray();
                if (Body(node["try"]!["catch"]) is { } handler)
                {
                    yield return handler;
                }

                break;
        }
    }

    /// <summary>The steps of a choose branch: <c>steps</c> of a <c>when</c>, or the short or long <c>otherwise</c>.</summary>
    public static JsonArray? Branch(JsonObject branch)
    {
        ArgumentNullException.ThrowIfNull(branch);
        return branch.ContainsKey("otherwise") ? Body(branch["otherwise"]) : branch["steps"] as JsonArray;
    }

    /// <summary>The outputs of a choose branch, of either form.</summary>
    public static JsonObject? BranchOutputs(JsonObject branch)
    {
        ArgumentNullException.ThrowIfNull(branch);
        return branch.ContainsKey("otherwise") ? (branch["otherwise"] as JsonObject)?["outputs"] as JsonObject : branch["outputs"] as JsonObject;
    }

    /// <summary>A sequence written in the short form (a list) or the long one (<c>steps</c> and <c>outputs</c>).</summary>
    public static JsonArray? Body(JsonNode? body) => body switch
    {
        JsonArray list => list,
        JsonObject longForm => longForm["steps"] as JsonArray,
        _ => null,
    };

    /// <summary>Every node in <paramref name="sequence"/>, nested ones included.</summary>
    public static IEnumerable<JsonObject> All(JsonArray? sequence)
    {
        foreach (var node in sequence?.OfType<JsonObject>() ?? [])
        {
            yield return node;
            foreach (var inner in Sequences(node).SelectMany(All))
            {
                yield return inner;
            }
        }
    }

    private static JsonObject? Search(JsonNode? sequence, string id) =>
        sequence is JsonArray list ? All(list).FirstOrDefault(n => (string?)n["id"] == id) : null;
}
