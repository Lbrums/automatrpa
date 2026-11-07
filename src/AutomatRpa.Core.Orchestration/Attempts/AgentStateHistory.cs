using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Attempts;

/// <summary><see cref="IAgentStateHistory"/>: the agent rows of <c>state_transitions</c> (CA-023.2), written in the
/// caller's shared transaction so the status change and its history commit together (Data model D2).</summary>
public sealed class AgentStateHistory(SqliteConnection connection, TimeProvider clock) : IAgentStateHistory
{
    /// <inheritdoc />
    public void Record(string agentId, string? previousStatus, string newStatus, string cause, long resourceVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newStatus);
        ArgumentException.ThrowIfNullOrWhiteSpace(cause);
        var transaction = PlatformDatabase.CurrentTransaction(connection)
            ?? throw new InvalidOperationException("an agent status change and its history are written in one shared transaction");
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO state_transitions (entity_kind, entity_id, run_id, from_state, to_state, at, cause, actor, resource_version)
            VALUES ('agent', @id, NULL, @from, @to, @at, @cause, 'system', @version);
            """;
        command.Parameters.AddWithValue("@id", agentId);
        command.Parameters.AddWithValue("@from", (object?)previousStatus ?? DBNull.Value);
        command.Parameters.AddWithValue("@to", newStatus);
        command.Parameters.AddWithValue("@at", clock.GetUtcNow().ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("@cause", cause);
        command.Parameters.AddWithValue("@version", resourceVersion);
        command.ExecuteNonQuery();
    }
}
