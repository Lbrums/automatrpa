using System.Text;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>A run as the public API shows it (API specification, section 4.4). Times are Unix milliseconds in UTC.</summary>
public sealed record RunView(
    string Id, string EnvironmentId, string FlowId, string FlowKey, string FolderId, string FlowVersionId, int FlowVersionNumber, string State,
    string Priority, int PriorityRank, long QueueSeq, string TriggerKind, string TriggeredBy, string? TriggeredByUserId, string? ScheduleId,
    string? ParentStepRunId, string? RetryOfRunId, long RequestedAt, long? StartedAt, long? FinishedAt, long? CancelRequestedAt,
    string? FailureCategory, int ResumeCount, long ArtifactsCount, long ArtifactsBytes, long? DataExpiresAt, bool DataPurged, long Version,
    string? IsolatedNodeId = null);

/// <summary>A rejected result of an attempt (DEC-59, CA-015.7).</summary>
public sealed record RejectedResultView(string Reason, long ReceivedAt);

/// <summary>An attempt of a step run.</summary>
public sealed record AttemptView(
    string Id, int? Number, string State, string AgentId, string? FailureCategory, long DispatchedAt, long? StartedAt, long? FinishedAt, long Version,
    IReadOnlyList<RejectedResultView> RejectedResults);

/// <summary>A step run, with its attempts in dispatch order.</summary>
public sealed record StepRunView(
    string Id, string? ParentStepRunId, string NodeId, string IterationPath, string Kind, string State, string? StepTypeVersionId,
    string? PendingReason, int AttemptsUsed, int MaxAttempts, long? NextAttemptAt, string? ChildRunId, string? FailureCategory, long? StartedAt,
    long? FinishedAt, long Version, IReadOnlyList<AttemptView> Attempts);

/// <summary>Where an attempt belongs: what authorizes a read of its logs (API specification, section 2.4).</summary>
public sealed record AttemptPlace(string AttemptId, string State, string RunId, string EnvironmentId, string FlowId, string FolderId, string StorePath, bool DataPurged);

/// <summary>A flow as a trigger needs it.</summary>
public sealed record TriggerFlow(string Id, string EnvironmentId, string FolderId, string Key, string? ActiveVersionId, string? DefaultPriority);

/// <summary>A flow version as a trigger needs it: its number and its normalized text.</summary>
public sealed record TriggerVersion(string Id, int Number, string Content);

/// <summary>One row of <c>state_transitions</c> with the place of its run, for the real-time channel (ADR-009).</summary>
/// <param name="Id">Position in the history: increasing in commit order, since the platform database has one writer at a time.</param>
/// <param name="Kind"><c>run</c>, <c>step_run</c>, <c>attempt</c> or <c>agent</c>.</param>
/// <param name="EntityId">The entity.</param>
/// <param name="RunId">The run, null for an agent.</param>
/// <param name="From">State before, null for a creation.</param>
/// <param name="To">State after.</param>
/// <param name="At">When, Unix milliseconds in UTC.</param>
/// <param name="Version">The entity version after the change.</param>
/// <param name="FlowId">The run's flow.</param>
/// <param name="FolderId">The flow's current folder, which authorizes the notice (API specification, section 2.4).</param>
/// <param name="EnvironmentId">The run's environment; null for an agent.</param>
public sealed record TransitionRow(
    long Id, string Kind, string EntityId, string? RunId, string? From, string To, long At, long Version, string? FlowId, string? FolderId, string? EnvironmentId);

/// <summary>Filters of the run history (CA-015.3; API specification, section 2.9).</summary>
/// <param name="EnvironmentId">The environment.</param>
/// <param name="Folders">The folders the caller sees; null when the caller sees the whole environment.</param>
/// <param name="Folder">Only this folder.</param>
/// <param name="Flow">Only this flow.</param>
/// <param name="States">Only these states; empty for all.</param>
/// <param name="Trigger">Only this trigger kind.</param>
/// <param name="RequestedFrom">Requested at or after, Unix milliseconds.</param>
/// <param name="RequestedTo">Requested before, Unix milliseconds.</param>
/// <param name="QueueOrder">The dispatch order of the queued runs (<c>sort=queue</c>) instead of the most recent first.</param>
/// <param name="Limit">Page size.</param>
/// <param name="After">The keyset of the last row of the previous page: (requested_at, id), or (priority_rank, queue_seq).</param>
public sealed record RunFilter(
    string EnvironmentId, IReadOnlyCollection<string>? Folders, string? Folder, string? Flow, IReadOnlyCollection<string> States, string? Trigger,
    long? RequestedFrom, long? RequestedTo, bool QueueOrder, int Limit, (long Major, string Minor)? After)
{
    /// <summary>Only the runs fired by this schedule (RF-007, CA-015.3).</summary>
    public string? Schedule { get; init; }
}

/// <summary>Reads of runs, step runs, attempts and the state history for the public API (RF-015, RF-017). The
/// orchestration module owns these tables (Data model, section 5): the API reads them only through this class
/// (RNF-020). Every method reads committed data only; the caller holds the connection's gate.</summary>
public sealed class RunQueries(SqliteConnection connection)
{
    private const string RunColumns = """
        r.id, r.environment_id, r.flow_id, f.flow_key, f.folder_id, r.flow_version_id, v.version_number, r.state, r.priority, r.priority_rank,
        r.queue_seq, r.trigger_kind, r.triggered_by, r.triggered_by_user_id, r.schedule_id, r.parent_step_run_id, r.retry_of_run_id,
        r.requested_at, r.started_at, r.finished_at, r.cancel_requested_at, r.failure_category, r.resume_count, r.artifacts_count,
        r.artifacts_bytes, r.data_expires_at, r.data_purged_at IS NOT NULL, r.version, r.isolated_node_id
        FROM runs r JOIN flows f ON f.id = r.flow_id JOIN flow_versions v ON v.id = r.flow_version_id
        """;

    /// <summary>One run, or null.</summary>
    public RunView? Run(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        using var command = Command($"SELECT {RunColumns} WHERE r.id = @id;", ("@id", runId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRun(reader) : null;
    }

    /// <summary>A page of runs, one more than <see cref="RunFilter.Limit"/> when another page follows.</summary>
    public IReadOnlyList<RunView> Runs(RunFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var sql = new StringBuilder($"SELECT {RunColumns} WHERE r.environment_id = @environment");
        var parameters = new List<(string, object?)> { ("@environment", filter.EnvironmentId) };
        if (filter.Folders is not null)
        {
            sql.Append(" AND f.folder_id IN (");
            var i = 0;
            foreach (var folder in filter.Folders)
            {
                sql.Append(i == 0 ? string.Empty : ", ").Append("@folder").Append(i);
                parameters.Add(($"@folder{i}", folder));
                i++;
            }

            sql.Append(i == 0 ? "NULL)" : ")");
        }

        if (filter.Folder is not null)
        {
            sql.Append(" AND f.folder_id = @onlyFolder");
            parameters.Add(("@onlyFolder", filter.Folder));
        }

        if (filter.Flow is not null)
        {
            sql.Append(" AND r.flow_id = @flow");
            parameters.Add(("@flow", filter.Flow));
        }

        if (filter.States.Count > 0)
        {
            sql.Append(" AND r.state IN (");
            var i = 0;
            foreach (var state in filter.States)
            {
                sql.Append(i == 0 ? string.Empty : ", ").Append("@state").Append(i);
                parameters.Add(($"@state{i}", state));
                i++;
            }

            sql.Append(')');
        }

        if (filter.Trigger is not null)
        {
            sql.Append(" AND r.trigger_kind = @trigger");
            parameters.Add(("@trigger", filter.Trigger));
        }

        if (filter.Schedule is not null)
        {
            sql.Append(" AND r.schedule_id = @schedule");
            parameters.Add(("@schedule", filter.Schedule));
        }

        if (filter.RequestedFrom is { } from)
        {
            sql.Append(" AND r.requested_at >= @from");
            parameters.Add(("@from", from));
        }

        if (filter.RequestedTo is { } to)
        {
            sql.Append(" AND r.requested_at < @to");
            parameters.Add(("@to", to));
        }

        if (filter.QueueOrder)
        {
            sql.Append(" AND r.state = 'queued'");
            if (filter.After is { } after)
            {
                sql.Append(" AND (r.priority_rank > @major OR (r.priority_rank = @major AND r.queue_seq > @minor))");
                parameters.Add(("@major", after.Major));
                parameters.Add(("@minor", long.Parse(after.Minor, System.Globalization.CultureInfo.InvariantCulture)));
            }

            sql.Append(" ORDER BY r.priority_rank, r.queue_seq");
        }
        else
        {
            if (filter.After is { } after)
            {
                sql.Append(" AND (r.requested_at < @major OR (r.requested_at = @major AND r.id < @minor))");
                parameters.Add(("@major", after.Major));
                parameters.Add(("@minor", after.Minor));
            }

            sql.Append(" ORDER BY r.requested_at DESC, r.id DESC");
        }

        sql.Append(" LIMIT @limit;");
        parameters.Add(("@limit", filter.Limit + 1));
        using var command = Command(sql.ToString(), [.. parameters]);
        using var reader = command.ExecuteReader();
        var runs = new List<RunView>();
        while (reader.Read())
        {
            runs.Add(ReadRun(reader));
        }

        return runs;
    }

    /// <summary>The place of a queued run in the dispatch order, from 1: the dispatcher takes the queued runs of the
    /// installation by priority, then arrival (CA-008.1, CA-015.2).</summary>
    public long QueuePosition(int priorityRank, long queueSeq)
    {
        using var command = Command(
            "SELECT count(*) + 1 FROM runs WHERE state = 'queued' AND (priority_rank < @rank OR (priority_rank = @rank AND queue_seq < @seq));",
            ("@rank", priorityRank), ("@seq", queueSeq));
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>The step runs of a run, each with its attempts (DEC-44).</summary>
    public IReadOnlyList<StepRunView> StepRuns(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var rejected = new Dictionary<string, List<RejectedResultView>>(StringComparer.Ordinal);
        using (var command = Command("""
            SELECT x.attempt_id, x.reason, x.received_at FROM attempt_rejected_results x JOIN attempts a ON a.id = x.attempt_id
            JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = @run ORDER BY x.received_at, x.id;
            """, ("@run", runId)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!rejected.TryGetValue(reader.GetString(0), out var list))
                {
                    rejected[reader.GetString(0)] = list = [];
                }

                list.Add(new RejectedResultView(reader.GetString(1), reader.GetInt64(2)));
            }
        }

        var attempts = new Dictionary<string, List<AttemptView>>(StringComparer.Ordinal);
        using (var command = Command("""
            SELECT a.step_run_id, a.id, a.number, a.state, a.agent_id, a.failure_category, a.dispatched_at, a.started_at, a.finished_at, a.version
            FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = @run ORDER BY a.dispatch_seq;
            """, ("@run", runId)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!attempts.TryGetValue(reader.GetString(0), out var list))
                {
                    attempts[reader.GetString(0)] = list = [];
                }

                var id = reader.GetString(1);
                list.Add(new AttemptView(id, reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetString(3), reader.GetString(4), Text(reader, 5),
                    reader.GetInt64(6), Long(reader, 7), Long(reader, 8), reader.GetInt64(9), rejected.TryGetValue(id, out var r) ? r : []));
            }
        }

        using var steps = Command("""
            SELECT id, parent_step_run_id, node_id, iteration_path, kind, state, step_type_version_id, pending_reason, attempts_used, max_attempts,
                   next_attempt_at, child_run_id, failure_category, started_at, finished_at, version
            FROM step_runs WHERE run_id = @run ORDER BY rowid;
            """, ("@run", runId));
        using var rows = steps.ExecuteReader();
        var result = new List<StepRunView>();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            result.Add(new StepRunView(id, Text(rows, 1), rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetString(5), Text(rows, 6), Text(rows, 7),
                rows.GetInt32(8), rows.GetInt32(9), Long(rows, 10), Text(rows, 11), Text(rows, 12), Long(rows, 13), Long(rows, 14), rows.GetInt64(15),
                attempts.TryGetValue(id, out var a) ? a : []));
        }

        return result;
    }

    /// <summary>The run of a step run, or null when the step run does not exist.</summary>
    public string? RunOfStepRun(string stepRunId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepRunId);
        using var command = Command("SELECT run_id FROM step_runs WHERE id = @id;", ("@id", stepRunId));
        return command.ExecuteScalar() as string;
    }

    /// <summary>The place of an attempt, or null.</summary>
    public AttemptPlace? Attempt(string attemptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        using var command = Command("""
            SELECT a.id, a.state, r.id, r.environment_id, r.flow_id, f.folder_id, r.store_path, r.data_purged_at IS NOT NULL
            FROM attempts a JOIN step_runs s ON s.id = a.step_run_id JOIN runs r ON r.id = s.run_id JOIN flows f ON f.id = r.flow_id WHERE a.id = @id;
            """, ("@id", attemptId));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new AttemptPlace(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetString(6), reader.GetBoolean(7))
            : null;
    }

    /// <summary>A flow by id, or by key in an environment; null when it does not exist.</summary>
    public TriggerFlow? Flow(string? flowId, string? environmentId, string? key)
    {
        var where = flowId is not null ? "f.id = @id" : "f.environment_id = @environment AND f.flow_key = @key";
        using var command = Command($"""
            SELECT f.id, f.environment_id, f.folder_id, f.flow_key, f.active_version_id, s.default_priority
            FROM flows f LEFT JOIN flow_settings s ON s.flow_id = f.id WHERE {where};
            """, ("@id", flowId), ("@environment", environmentId), ("@key", key));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new TriggerFlow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), Text(reader, 4), Text(reader, 5))
            : null;
    }

    /// <summary>A version of a flow by id, or by number when <paramref name="versionId"/> is null; null when it does not exist.</summary>
    public TriggerVersion? Version(string flowId, string? versionId, int? number)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        using var command = Command(
            "SELECT id, version_number, content FROM flow_versions WHERE flow_id = @flow AND " + (versionId is not null ? "id = @id;" : "version_number = @number;"),
            ("@flow", flowId), ("@id", versionId), ("@number", number));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new TriggerVersion(reader.GetString(0), reader.GetInt32(1), reader.GetString(2)) : null;
    }

    /// <summary>The id of the last row of the state history, 0 when it is empty.</summary>
    public long LastTransitionId()
    {
        using var command = Command("SELECT coalesce(max(id), 0) FROM state_transitions;");
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>The rows of the state history after <paramref name="afterId"/>, in order, at most <paramref name="limit"/>.</summary>
    public IReadOnlyList<TransitionRow> TransitionsAfter(long afterId, int limit)
    {
        using var command = Command("""
            SELECT t.id, t.entity_kind, t.entity_id, t.run_id, t.from_state, t.to_state, t.at, t.resource_version, r.flow_id, f.folder_id, r.environment_id
            FROM state_transitions t LEFT JOIN runs r ON r.id = t.run_id LEFT JOIN flows f ON f.id = r.flow_id
            WHERE t.id > @after ORDER BY t.id LIMIT @limit;
            """, ("@after", afterId), ("@limit", limit));
        using var reader = command.ExecuteReader();
        var rows = new List<TransitionRow>();
        while (reader.Read())
        {
            rows.Add(new TransitionRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), Text(reader, 3), Text(reader, 4), reader.GetString(5),
                reader.GetInt64(6), reader.GetInt64(7), Text(reader, 8), Text(reader, 9), Text(reader, 10)));
        }

        return rows;
    }

    private static RunView ReadRun(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetInt32(6), r.GetString(7), r.GetString(8),
        r.GetInt32(9), r.GetInt64(10), r.GetString(11), r.GetString(12), Text(r, 13), Text(r, 14), Text(r, 15), Text(r, 16), r.GetInt64(17), Long(r, 18),
        Long(r, 19), Long(r, 20), Text(r, 21), r.GetInt32(22), r.GetInt64(23), r.GetInt64(24), Long(r, 25), r.GetBoolean(26), r.GetInt64(27), Text(r, 28));

    private static string? Text(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);

    private static long? Long(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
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
