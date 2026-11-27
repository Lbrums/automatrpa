using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Flow;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Types;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.State;

/// <summary>Why a state write of a step was refused (RF-028). The step fails as permanent with
/// <see cref="Cause"/> and nothing it wrote is kept, all or none.</summary>
/// <param name="Cause">The cause recorded in the state history: <c>state_not_declared</c> (CA-028.1),
/// <c>state_conflict</c> (CA-028.3), <c>state_not_writer</c> (CA-028.4), <c>state_wrong_type</c> or
/// <c>state_too_large</c>.</param>
/// <param name="Variable">The variable, never its value (T-09).</param>
public sealed record StateRefusal(string Cause, string Variable);

/// <summary>A persistent variable as the administration routes show it (RF-028).</summary>
/// <param name="Id">The variable's id.</param>
/// <param name="EnvironmentId">Its environment: state never leaves it (CA-028.5).</param>
/// <param name="Scope"><c>flow</c> or <c>global</c>.</param>
/// <param name="FlowId">The flow of a flow variable; null for a global one.</param>
/// <param name="Name">Its name.</param>
/// <param name="Type">Its type, in the flow type syntax.</param>
/// <param name="ValueJson">Its value, in the value encoding.</param>
/// <param name="Revision">Grows at every write: the version of the resource.</param>
/// <param name="UpdatedBy">Who wrote it last: a step run or a person.</param>
/// <param name="UpdatedAt">When, in Unix milliseconds.</param>
/// <param name="Writers">For a global variable, the flows that may write it (CA-028.4).</param>
public sealed record StateVariable(
    string Id, string EnvironmentId, string Scope, string? FlowId, string Name, string Type, string ValueJson, long Revision, string UpdatedBy, long UpdatedAt,
    IReadOnlyList<string> Writers);

/// <summary>The persistent state of flows (RF-028, Data model section 6.9): variables of one flow or global to an
/// environment, in <c>state_variables</c>. Steps read them through the <c>state</c> context of their expressions
/// and write them with their result (DEC-121); the core applies the writes in the transaction that accepts the
/// result, so a write and the success of its step commit together. A flow that declares no state has none.</summary>
public sealed class FlowState(TimeProvider clock)
{
    /// <summary>The largest value of a variable, in UTF-8 bytes of its encoding (RF-028: values are small; larger
    /// volumes go to persistent tables).</summary>
    public const int MaxValueBytes = 64 * 1024;

    /// <summary>The most variables one result writes.</summary>
    public const int MaxWrites = 100;

    private readonly ConcurrentDictionary<string, JsonObject?> flows = new(StringComparer.Ordinal);

    /// <summary>What the expressions of a run see as <c>state</c>: every variable the flow declares, flow and
    /// global, with its current value in the run's environment or, before the first write, its default.</summary>
    public static IReadOnlyDictionary<string, TypedValue> Context(SqliteTransaction tx, string environmentId, string flowId, JsonObject flow)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(flow);
        var context = new Dictionary<string, TypedValue>(StringComparer.Ordinal);
        foreach (var (name, scope, type, initial) in Declared(flow))
        {
            var current = Current(tx, environmentId, scope, flowId, name);
            context[$"state.{name}"] = new TypedValue(type, current is { } row ? JsonNode.Parse(row.ValueJson) : initial?.DeepClone());
        }

        return context;
    }

    /// <summary>Applies the state writes of the successful attempt of <paramref name="stepRunId"/>, all or none.
    /// Returns null when they were applied (or there were none), or why they were refused.</summary>
    public StateRefusal? Apply(SqliteTransaction tx, string stepRunId, string? stateJson)
    {
        ArgumentNullException.ThrowIfNull(tx);
        if (string.IsNullOrWhiteSpace(stateJson) || stateJson == "{}")
        {
            return null;
        }

        JsonObject writes;
        try
        {
            writes = JsonNode.Parse(stateJson, documentOptions: new JsonDocumentOptions { MaxDepth = 64 }) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return new StateRefusal("state_wrong_type", string.Empty);
        }

        if (writes.Count == 0)
        {
            return null;
        }

        if (writes.Count > MaxWrites)
        {
            return new StateRefusal("state_too_large", string.Empty);
        }

        var (environment, flowId, version) = RunOf(tx, stepRunId);
        var declared = Flow(tx, version) is { } flow ? Declared(flow).ToDictionary(d => d.Name, StringComparer.Ordinal) : [];
        var planned = new List<(string Name, string Scope, string Type, string Value)>();
        foreach (var (name, node) in writes.OrderBy(w => w.Key, StringComparer.Ordinal))
        {
            // CA-028.1: only what the flow declares can be written.
            if (!declared.TryGetValue(name, out var declaration))
            {
                return new StateRefusal("state_not_declared", name);
            }

            if (node is not JsonObject write || !write.TryGetPropertyValue("value", out var value) || write.Any(p => p.Key is not ("value" or "expected")))
            {
                return new StateRefusal("state_wrong_type", name);
            }

            if (!Fits(declaration.Type, value))
            {
                return new StateRefusal("state_wrong_type", name);
            }

            var encoded = value?.ToJsonString() ?? "null";
            if (Encoding.UTF8.GetByteCount(encoded) > MaxValueBytes)
            {
                return new StateRefusal("state_too_large", name);
            }

            var current = Current(tx, environment, declaration.Scope, flowId, name);
            if (declaration.Scope == "global" && (current is null || !current.Writers.Contains(flowId, StringComparer.Ordinal)))
            {
                // CA-028.4: a global variable is declared by an administrator, with the flows that may write it.
                return new StateRefusal("state_not_writer", name);
            }

            // CA-028.3: a conditional write compares with the current value, or the default before the first one.
            if (write.TryGetPropertyValue("expected", out var expected))
            {
                var now = current is { } row ? JsonNode.Parse(row.ValueJson) : declaration.Default;
                if (!JsonNode.DeepEquals(now, expected))
                {
                    return new StateRefusal("state_conflict", name);
                }
            }

            planned.Add((name, declaration.Scope, declaration.Type.ToString(), encoded));
        }

        foreach (var (name, scope, type, value) in planned)
        {
            Write(tx, environment, scope, scope == "flow" ? flowId : null, name, type, value, "step_run:" + stepRunId);
        }

        return null;
    }

    /// <summary>The variables of an environment, for the administration routes; a global one with its writers.</summary>
    public static IReadOnlyList<StateVariable> List(SqliteTransaction tx, string? environmentId = null, string? flowId = null)
    {
        ArgumentNullException.ThrowIfNull(tx);
        using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT id FROM state_variables
            WHERE (@env IS NULL OR environment_id = @env) AND (@flow IS NULL OR flow_id = @flow)
            ORDER BY environment_id, scope, COALESCE(flow_id, ''), name;
            """;
        command.Parameters.AddWithValue("@env", (object?)environmentId ?? DBNull.Value);
        command.Parameters.AddWithValue("@flow", (object?)flowId ?? DBNull.Value);
        var ids = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                ids.Add(reader.GetString(0));
            }
        }

        return [.. ids.Select(id => Get(tx, id)!)];
    }

    /// <summary>One variable by id, or null.</summary>
    public static StateVariable? Get(SqliteTransaction tx, string id)
    {
        ArgumentNullException.ThrowIfNull(tx);
        using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT id, environment_id, scope, flow_id, name, type, value, value_revision, updated_by, updated_at
            FROM state_variables WHERE id = @id;
            """;
        command.Parameters.AddWithValue("@id", id);
        StateVariable found;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read())
            {
                return null;
            }

            found = new StateVariable(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetInt64(7), reader.GetString(8), reader.GetInt64(9), []);
        }

        using var writers = tx.Connection!.CreateCommand();
        writers.Transaction = tx;
        writers.CommandText = "SELECT flow_id FROM state_variable_writers WHERE variable_id = @id ORDER BY flow_id;";
        writers.Parameters.AddWithValue("@id", id);
        var list = new List<string>();
        using (var reader = writers.ExecuteReader())
        {
            while (reader.Read())
            {
                list.Add(reader.GetString(0));
            }
        }

        return found with { Writers = list };
    }

    /// <summary>Declares a global variable of an environment, with its type, first value and writers (CA-028.4).
    /// Returns null when the name is taken in the environment.</summary>
    public StateVariable? DeclareGlobal(SqliteTransaction tx, string environmentId, string name, FlowType type, JsonNode? value, IReadOnlyCollection<string> writers, string by)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(writers);
        if (Current(tx, environmentId, "global", null, name) is not null)
        {
            return null;
        }

        var id = Write(tx, environmentId, "global", null, name, type.ToString(), value?.ToJsonString() ?? "null", by);
        SetWriters(tx, id, writers);
        return Get(tx, id);
    }

    /// <summary>A manual correction by an administrator (RF-028): the new value and, for a global variable, its
    /// writers when given. The caller audits it in the same transaction (CA-028.6).</summary>
    public StateVariable Correct(SqliteTransaction tx, StateVariable variable, JsonNode? value, IReadOnlyCollection<string>? writers, string by)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(variable);
        Write(tx, variable.EnvironmentId, variable.Scope, variable.FlowId, variable.Name, variable.Type, value?.ToJsonString() ?? "null", by);
        if (writers is not null && variable.Scope == "global")
        {
            SetWriters(tx, variable.Id, writers);
        }

        return Get(tx, variable.Id)!;
    }

    /// <summary>Clears a variable: a flow variable returns to its default, a global one is removed.</summary>
    public static void Delete(SqliteTransaction tx, string id)
    {
        ArgumentNullException.ThrowIfNull(tx);
        using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "DELETE FROM state_variables WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id);
        command.ExecuteNonQuery();
    }

    /// <summary>Whether <paramref name="value"/> is a value of <paramref name="type"/> in the value encoding;
    /// null is the value of a variable never written.</summary>
    public static bool Fits(FlowType type, JsonNode? value) => value is null || StepOutputs.Fits(type, value);

    /// <summary>The variables a flow declares (ADR-005 <c>state</c>): its own and the global ones it reads.</summary>
    public static IEnumerable<(string Name, string Scope, FlowType Type, JsonNode? Default)> Declared(JsonObject flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        foreach (var (name, spec) in flow["state"]?["variables"] as JsonObject ?? [])
        {
            yield return (name, "flow", FlowType.Parse((string?)spec?["type"]) ?? FlowType.ObjectType, spec?["default"]);
        }

        foreach (var (name, spec) in flow["state"]?["globals"] as JsonObject ?? [])
        {
            yield return (name, "global", FlowType.Parse((string?)spec?["type"]) ?? FlowType.ObjectType, null);
        }
    }

    private static (string Environment, string FlowId, string Version) RunOf(SqliteTransaction tx, string stepRunId)
    {
        using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT r.environment_id, r.flow_id, r.flow_version_id FROM step_runs s JOIN runs r ON r.id = s.run_id WHERE s.id = @id;";
        command.Parameters.AddWithValue("@id", stepRunId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1), reader.GetString(2)) : (string.Empty, string.Empty, string.Empty);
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

    private static StateVariable? Current(SqliteTransaction tx, string environmentId, string scope, string? flowId, string name)
    {
        using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT id FROM state_variables
            WHERE environment_id = @env AND scope = @scope AND COALESCE(flow_id, '') = @flow AND name = @name;
            """;
        command.Parameters.AddWithValue("@env", environmentId);
        command.Parameters.AddWithValue("@scope", scope);
        command.Parameters.AddWithValue("@flow", scope == "flow" ? flowId ?? string.Empty : string.Empty);
        command.Parameters.AddWithValue("@name", name);
        if (command.ExecuteScalar() is not string id)
        {
            return null;
        }

        using var writers = tx.Connection!.CreateCommand();
        writers.Transaction = tx;
        writers.CommandText = """
            SELECT v.value, v.value_revision, v.type, group_concat(w.flow_id, char(31))
            FROM state_variables v LEFT JOIN state_variable_writers w ON w.variable_id = v.id WHERE v.id = @id GROUP BY v.id;
            """;
        writers.Parameters.AddWithValue("@id", id);
        using var reader = writers.ExecuteReader();
        reader.Read();
        var list = reader.IsDBNull(3) ? [] : reader.GetString(3).Split('\u001f');
        return new StateVariable(id, environmentId, scope, flowId, name, reader.GetString(2), reader.GetString(0), reader.GetInt64(1), string.Empty, 0, list);
    }

    private string Write(SqliteTransaction tx, string environmentId, string scope, string? flowId, string name, string type, string valueJson, string by)
    {
        var now = clock.GetUtcNow();
        using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO state_variables (id, environment_id, scope, flow_id, name, type, value, value_revision, updated_by, updated_at)
            VALUES (@id, @env, @scope, @flow, @name, @type, @value, 1, @by, @at)
            ON CONFLICT (environment_id, scope, COALESCE(flow_id, ''), name) DO UPDATE SET
              value = excluded.value, type = excluded.type, value_revision = value_revision + 1, updated_by = excluded.updated_by, updated_at = excluded.updated_at
            RETURNING id;
            """;
        command.Parameters.AddWithValue("@id", Guid.CreateVersion7(now).ToString());
        command.Parameters.AddWithValue("@env", environmentId);
        command.Parameters.AddWithValue("@scope", scope);
        command.Parameters.AddWithValue("@flow", (object?)flowId ?? DBNull.Value);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@type", type);
        command.Parameters.AddWithValue("@value", valueJson);
        command.Parameters.AddWithValue("@by", by);
        command.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
        return (string)command.ExecuteScalar()!;
    }

    private static void SetWriters(SqliteTransaction tx, string id, IReadOnlyCollection<string> writers)
    {
        using var clear = tx.Connection!.CreateCommand();
        clear.Transaction = tx;
        clear.CommandText = "DELETE FROM state_variable_writers WHERE variable_id = @id;";
        clear.Parameters.AddWithValue("@id", id);
        clear.ExecuteNonQuery();
        foreach (var flow in writers.Distinct(StringComparer.Ordinal))
        {
            using var add = tx.Connection!.CreateCommand();
            add.Transaction = tx;
            add.CommandText = "INSERT INTO state_variable_writers (variable_id, flow_id) VALUES (@id, @flow);";
            add.Parameters.AddWithValue("@id", id);
            add.Parameters.AddWithValue("@flow", flow);
            add.ExecuteNonQuery();
        }
    }
}
