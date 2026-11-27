using AutomatRpa.Abstractions.Notifications;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>What a notification mail says about a run or a flow (RF-015, CA-015.5): the flow, the run, its state and
/// the first step that failed, never an output, a parameter or a secret. The orchestration module owns these
/// tables, so the mail sender reads them only through this class (RNF-020).</summary>
public sealed class RunNotices(SqliteConnection connection) : IRunNotices
{
    /// <inheritdoc />
    public RunNotice? Run(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = connection.CreateCommand();
            command.Transaction = PlatformDatabase.CurrentTransaction(connection);
            command.CommandText = """
                SELECT r.id, r.flow_id, f.flow_key, r.environment_id, r.state,
                       (SELECT s.node_id FROM step_runs s WHERE s.run_id = r.id AND s.state = 'failed' AND s.kind = 'step'
                        ORDER BY s.finished_at, s.rowid LIMIT 1),
                       r.failure_category, r.requested_at, r.finished_at
                FROM runs r JOIN flows f ON f.id = r.flow_id WHERE r.id = @id;
                """;
            command.Parameters.AddWithValue("@id", runId);
            using var reader = command.ExecuteReader();
            return reader.Read()
                ? new RunNotice(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt64(7),
                    reader.IsDBNull(8) ? null : reader.GetInt64(8))
                : null;
        }
    }

    /// <inheritdoc />
    public FlowNotice? Flow(string flowId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = connection.CreateCommand();
            command.Transaction = PlatformDatabase.CurrentTransaction(connection);
            command.CommandText = "SELECT id, flow_key, environment_id FROM flows WHERE id = @id;";
            command.Parameters.AddWithValue("@id", flowId);
            using var reader = command.ExecuteReader();
            return reader.Read() ? new FlowNotice(reader.GetString(0), reader.GetString(1), reader.GetString(2)) : null;
        }
    }
}
