using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Scheduling.Agents;

/// <summary>The agents of an environment as health and metrics count them (RF-015, RNF-006).</summary>
/// <param name="Connected">Agents with an open session.</param>
/// <param name="Disconnected">Agents without one.</param>
/// <param name="Lost">Agents whose lease ran out (ADR-007).</param>
/// <param name="Draining">Connected agents that take no new attempt.</param>
/// <param name="Slots">The slots of the connected agents that are not draining.</param>
public sealed record AgentCount(long Connected, long Disconnected, long Lost, long Draining, long Slots);

/// <summary>Counts the agents (Data model <c>agents</c>), owned by the queue and schedule module.</summary>
public static class AgentCounts
{
    /// <summary>The agents of <paramref name="environmentId"/>. The caller holds the connection's gate.</summary>
    public static AgentCount Of(SqliteConnection connection, string environmentId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = """
            SELECT count(CASE WHEN status = 'connected' THEN 1 END), count(CASE WHEN status = 'disconnected' THEN 1 END),
                   count(CASE WHEN status = 'lost' THEN 1 END), count(CASE WHEN status = 'connected' AND draining = 1 THEN 1 END),
                   coalesce(sum(CASE WHEN status = 'connected' AND draining = 0 THEN slots_total END), 0)
            FROM agents WHERE environment_id = @environment;
            """;
        command.Parameters.AddWithValue("@environment", environmentId);
        using var reader = command.ExecuteReader();
        reader.Read();
        return new AgentCount(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }
}
