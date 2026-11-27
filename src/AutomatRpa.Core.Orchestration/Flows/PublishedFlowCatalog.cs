using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Types;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Flows;

/// <summary>The published flows of one environment, as the validator sees them for subflow calls (RF-002,
/// DEC-20): each version's parameters and output names, read from its stored content. Versions are immutable, so
/// each signature is read once.</summary>
public sealed class PublishedFlowCatalog(SqliteConnection connection, string environmentId) : IFlowCatalog
{
    private readonly ConcurrentDictionary<(string, int), FlowSignature?> signatures = new();

    /// <inheritdoc />
    public FlowSignature? Find(string key, int version) => signatures.GetOrAdd((key, version), k =>
    {
        using var command = Command("""
            SELECT v.content FROM flow_versions v JOIN flows f ON f.id = v.flow_id
            WHERE f.environment_id = @env AND f.flow_key = @key AND v.version_number = @n;
            """, ("@key", k.Item1), ("@n", k.Item2));
        return command.ExecuteScalar() is string content ? Signature(key, version, content) : null;
    });

    /// <inheritdoc />
    public IReadOnlyList<int> Versions(string key)
    {
        using var command = Command("""
            SELECT v.version_number FROM flow_versions v JOIN flows f ON f.id = v.flow_id
            WHERE f.environment_id = @env AND f.flow_key = @key ORDER BY v.version_number;
            """, ("@key", key));
        var found = new List<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            found.Add(reader.GetInt32(0));
        }

        return found;
    }

    private static FlowSignature? Signature(string key, int version, string content)
    {
        if (new FlowStructureValidator().Validate("flow", Encoding.UTF8.GetBytes(content)).Document is not JsonObject flow)
        {
            return null;
        }

        var parameters = new Dictionary<string, FlowParameter>(StringComparer.Ordinal);
        foreach (var (name, spec) in flow["params"] as JsonObject ?? [])
        {
            var required = (bool?)spec?["required"] == true && spec?["default"] is null;
            parameters[name] = new FlowParameter(FlowType.Parse((string?)spec?["type"]) ?? FlowType.Dynamic, required);
        }

        return new FlowSignature(key, version, parameters, [.. (flow["outputs"] as JsonObject ?? []).Select(o => o.Key)]);
    }

    private SqliteCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = sql;
        command.Parameters.AddWithValue("@env", environmentId);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }
}
