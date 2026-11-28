using System.Text;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>The runs of one flow in one state over a period (RF-015, CA-015.6).</summary>
/// <param name="FlowId">The flow.</param>
/// <param name="FlowKey">Its key.</param>
/// <param name="State">The runs' state.</param>
/// <param name="Count">How many runs.</param>
/// <param name="DurationCount">How many of them have both a start and an end.</param>
/// <param name="DurationMilliseconds">The sum of their durations, from start to end.</param>
public sealed record RunStateCount(string FlowId, string FlowKey, string State, long Count, long DurationCount, long DurationMilliseconds);

/// <summary>The numbers behind the metrics of RF-015 (CA-015.6): they are read with the very conditions of the run
/// history (<see cref="RunQueries.Runs"/>: environment, visible folders, <c>requested_at</c> in [from, to)), so the
/// metrics and the history agree for the same period. Reads committed data only; the caller holds no transaction.</summary>
public sealed class RunMetrics(SqliteConnection connection)
{
    /// <summary>The runs requested in [<paramref name="from"/>, <paramref name="to"/>) by flow and state.</summary>
    /// <param name="environmentId">The environment.</param>
    /// <param name="folders">The folders the caller sees; null for the whole environment.</param>
    /// <param name="from">Requested at or after, Unix milliseconds; null for no lower bound.</param>
    /// <param name="to">Requested before, Unix milliseconds; null for no upper bound.</param>
    public IReadOnlyList<RunStateCount> Runs(string environmentId, IReadOnlyCollection<string>? folders, long? from, long? to)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        var sql = new StringBuilder("""
            SELECT r.flow_id, f.flow_key, r.state, count(*),
                   count(CASE WHEN r.started_at IS NOT NULL AND r.finished_at IS NOT NULL THEN 1 END),
                   coalesce(sum(CASE WHEN r.started_at IS NOT NULL AND r.finished_at IS NOT NULL THEN r.finished_at - r.started_at END), 0)
            FROM runs r JOIN flows f ON f.id = r.flow_id WHERE r.environment_id = @environment
            """);
        var parameters = new List<(string, object?)> { ("@environment", environmentId) };
        Folders(sql, parameters, folders);
        if (from is { } low)
        {
            sql.Append(" AND r.requested_at >= @from");
            parameters.Add(("@from", low));
        }

        if (to is { } high)
        {
            sql.Append(" AND r.requested_at < @to");
            parameters.Add(("@to", high));
        }

        sql.Append(" GROUP BY r.flow_id, f.flow_key, r.state ORDER BY f.flow_key, r.state;");
        var rows = new List<RunStateCount>();
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = Command(sql.ToString(), parameters);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new RunStateCount(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5)));
            }
        }

        return rows;
    }

    /// <summary>The runs waiting in the queue now, and the attempts that hold a slot now (dispatched or running).</summary>
    public (long Queued, long BusySlots) Now(string environmentId, IReadOnlyCollection<string>? folders)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        var queued = new StringBuilder("SELECT count(*) FROM runs r JOIN flows f ON f.id = r.flow_id WHERE r.environment_id = @environment AND r.state = 'queued'");
        var busy = new StringBuilder("""
            SELECT count(*) FROM attempts a JOIN step_runs s ON s.id = a.step_run_id JOIN runs r ON r.id = s.run_id JOIN flows f ON f.id = r.flow_id
            WHERE r.environment_id = @environment AND a.state IN ('dispatched', 'running')
            """);
        var parameters = new List<(string, object?)> { ("@environment", environmentId) };
        Folders(queued, parameters, folders);
        Folders(busy, [], folders);
        lock (PlatformDatabase.Gate(connection))
        {
            using var first = Command(queued.ToString(), parameters);
            using var second = Command(busy.ToString(), parameters);
            return ((long)first.ExecuteScalar()!, (long)second.ExecuteScalar()!);
        }
    }

    private static void Folders(StringBuilder sql, List<(string, object?)> parameters, IReadOnlyCollection<string>? folders)
    {
        if (folders is null)
        {
            return;
        }

        sql.Append(" AND f.folder_id IN (");
        var i = 0;
        foreach (var folder in folders)
        {
            sql.Append(i == 0 ? string.Empty : ", ").Append("@folder").Append(i);
            if (!parameters.Exists(p => p.Item1 == $"@folder{i}"))
            {
                parameters.Add(($"@folder{i}", folder));
            }

            i++;
        }

        sql.Append(i == 0 ? "NULL)" : ")");
    }

    private SqliteCommand Command(string sql, List<(string Name, object? Value)> parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }
}
