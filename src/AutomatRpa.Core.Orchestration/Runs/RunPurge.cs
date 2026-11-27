using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>What one purge pass removed, by level.</summary>
/// <param name="Data">Runs whose directory (run store, tables, logs, artifacts) was erased.</param>
/// <param name="Detail">Runs whose step runs, attempts and state history were removed.</param>
/// <param name="Summary">Runs removed from the history.</param>
public sealed record PurgeResult(int Data, int Detail, int Summary);

/// <summary>The three retention levels of run data (RF-010, RNF-016; Data model section 9, DEC-79), each counted
/// from the end of the run with the retention of its environment:
/// <list type="number">
/// <item>data: the run directory is erased and <c>data_purged_at</c> set; the run stays in the history without
/// outputs, logs or artifacts, and the API answers 410 for them (CA-010.5);</item>
/// <item>detail: the step runs, their attempts and the state history are removed; the run row stays as the
/// summary;</item>
/// <item>summary: the run row is removed.</item>
/// </list>
/// A level runs only after the one before it, and each purged run is audited (RF-020). The directory is erased
/// before the platform state commits: a crash in between leaves no data, and the next pass marks the run.</summary>
public sealed class RunPurge(SqliteConnection connection, RunDataRoot data, TimeProvider clock, IRetentionSettings retention, IAuditTrail audit)
{
    /// <summary>The most runs one pass handles per level, so a pass never holds the database for long.</summary>
    public int BatchSize { get; init; } = 100;

    /// <summary>Runs one pass: sets the data expiry of the runs that ended, then purges what is due.</summary>
    public PurgeResult Pass()
    {
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var result = new PurgeResult(0, 0, 0);
        using var tx = PlatformDatabase.BeginShared(connection);
        var retentions = new Dictionary<string, RunRetention>(StringComparer.Ordinal);
        RunRetention Of(string environment)
        {
            if (!retentions.TryGetValue(environment, out var found))
            {
                found = retention.Retention(environment);
                retentions[environment] = found;
            }

            return found;
        }

        // The data expiry is fixed when the run ends, with the retention of its environment at that time.
        foreach (var (id, environment, finished) in Read(tx, """
            SELECT id, environment_id, finished_at FROM runs
            WHERE finished_at IS NOT NULL AND data_expires_at IS NULL AND state IN ('succeeded', 'failed', 'cancelled', 'expired')
            LIMIT @limit;
            """))
        {
            Execute(tx, "UPDATE runs SET data_expires_at = @at WHERE id = @id;", ("@at", finished + (long)Of(environment).Data.TotalMilliseconds), ("@id", id));
        }

        foreach (var (id, environment, _) in Read(tx, """
            SELECT id, environment_id, data_expires_at FROM runs
            WHERE data_purged_at IS NULL AND data_expires_at IS NOT NULL AND data_expires_at <= @now
              AND state IN ('succeeded', 'failed', 'cancelled', 'expired')
            ORDER BY data_expires_at LIMIT @limit;
            """, now))
        {
            var store = Scalar(tx, "SELECT store_path FROM runs WHERE id = @id;", ("@id", id)) as string;
            if (store is not null)
            {
                var directory = data.RunDirectory(store);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }

            Execute(tx, "UPDATE runs SET data_purged_at = @now, version = version + 1 WHERE id = @id;", ("@now", now), ("@id", id));
            Audit("run.data_purged", id, environment);
            result = result with { Data = result.Data + 1 };
        }

        foreach (var (id, environment, finished) in Read(tx, """
            SELECT r.id, r.environment_id, r.finished_at FROM runs r
            WHERE r.data_purged_at IS NOT NULL AND r.finished_at IS NOT NULL
              AND (EXISTS (SELECT 1 FROM step_runs s WHERE s.run_id = r.id) OR EXISTS (SELECT 1 FROM state_transitions t WHERE t.run_id = r.id))
            ORDER BY r.finished_at LIMIT @limit;
            """))
        {
            if (finished + (long)Of(environment).Detail.TotalMilliseconds > now)
            {
                continue;
            }

            // Links into the step runs are cut first: a resume row and a subflow run keep their own history.
            Execute(tx, "UPDATE run_resumes SET from_step_run_id = NULL WHERE run_id = @id;", ("@id", id));
            Execute(tx, "UPDATE runs SET parent_step_run_id = NULL WHERE parent_step_run_id IN (SELECT id FROM step_runs WHERE run_id = @id);", ("@id", id));
            Execute(tx, "DELETE FROM state_transitions WHERE run_id = @id;", ("@id", id));
            Execute(tx, "DELETE FROM step_runs WHERE run_id = @id;", ("@id", id));
            Audit("run.detail_purged", id, environment);
            result = result with { Detail = result.Detail + 1 };
        }

        foreach (var (id, environment, finished) in Read(tx, """
            SELECT r.id, r.environment_id, r.finished_at FROM runs r
            WHERE r.data_purged_at IS NOT NULL AND r.finished_at IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM step_runs s WHERE s.run_id = r.id)
            ORDER BY r.finished_at LIMIT @limit;
            """))
        {
            if (finished + (long)Of(environment).Summary.TotalMilliseconds > now)
            {
                continue;
            }

            Execute(tx, "UPDATE runs SET retry_of_run_id = NULL WHERE retry_of_run_id = @id;", ("@id", id));
            Execute(tx, "UPDATE step_runs SET child_run_id = NULL WHERE child_run_id = @id;", ("@id", id));
            Execute(tx, "DELETE FROM runs WHERE id = @id;", ("@id", id));
            Audit("run.summary_purged", id, environment);
            result = result with { Summary = result.Summary + 1 };
        }

        tx.Commit();
        return result;
    }

    private void Audit(string action, string runId, string environment) =>
        audit.Append(new AuditEntry("system", null, "system", action, "run", runId, null, environment, "system", "allowed", null,
            new JsonObject { ["retention"] = action }.ToJsonString()));

    private List<(string Id, string Environment, long At)> Read(SqliteTransaction tx, string sql, long now = 0)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("@limit", BatchSize);
        command.Parameters.AddWithValue("@now", now);
        var found = new List<(string, string, long)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            found.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }

        return found;
    }

    private void Execute(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        command.ExecuteNonQuery();
    }

    private object? Scalar(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command.ExecuteScalar();
    }
}
