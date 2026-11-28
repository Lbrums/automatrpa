using System.Globalization;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Orchestration.Idempotency;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Queue;

/// <summary>A triggered run.</summary>
/// <param name="RunId">The run; empty when the request was dropped.</param>
/// <param name="Replayed">True when the idempotency key had already created it (CA-017.2).</param>
public sealed record RunTrigger(string RunId, bool Replayed)
{
    /// <summary>When the overlap policy <c>drop</c> discarded the request (CA-008.5): the runs of the flow, queued
    /// or running, that caused it. Null when a run was created or replayed.</summary>
    public IReadOnlyList<string>? DroppedBecauseOf { get; init; }

    /// <summary>True when the request was discarded and no run exists for it.</summary>
    public bool Dropped => DroppedBecauseOf is not null;
}

/// <summary>The run queue over the platform database (RF-008, CA-008.1). A run enters queued, with an arrival
/// order taken from the <c>run_queue</c> sequence in the same transaction; it leaves through the state machine
/// (<c>queued → running</c>, cause <c>dispatch</c>), in the order of the partial index <c>runs_dispatch</c>:
/// priority, then arrival. The count of running runs and the move happen in one write transaction, so two
/// dispatchers never start more runs than the limit.</summary>
/// <remarks>
/// <para>A run's data comes first (Data model D3, section 8.1): the run directory and its <c>run.db</c>, with the
/// parameters, are created before the run is committed. A crash in between leaves a directory without a run;
/// removing such directories at start (Data model, section 8.2) comes with the core's recovery.</para>
/// <para>The settings of the run's flow (<c>flow_settings</c>; the column defaults when the flow has no row) shape
/// the queue (RF-008):</para>
/// <list type="bullet">
/// <item>Overlap policy (CA-008.5), when the flow already has a run queued or running. <c>allow</c>: the new run is
/// queued and runs alongside the others, up to <c>max_concurrent_runs</c> of the flow (no limit of the flow when
/// it is null, the global limit only). <c>queue</c> (the default): the new run is queued and starts only when no
/// other run of the flow is running, so the runs of the flow run one at a time, in queue order;
/// <c>max_concurrent_runs</c> has no effect. <c>drop</c>: the request is discarded in the transaction that saw
/// the active runs, no run is created and the caller's callback records the drop (the API in the audit trail);
/// at most one run of the flow then exists at a time. A subflow call is never dropped: its parent waits for it.</item>
/// <item>Limit of the flow (CA-008.2): <see cref="StartNext"/> skips a queued run whose flow is at its limit (1
/// under <c>queue</c> and <c>drop</c>, <c>max_concurrent_runs</c> under <c>allow</c>) and takes the next eligible
/// run in the same order, so the runs of other flows use the free places.</item>
/// <item>Maximum wait (CA-008.6): <c>queue_deadline_at</c> is the request time plus <c>max_queue_wait_ms</c>, set
/// when the run is queued (a later change of the setting applies to later runs). A queued run past it never
/// starts, and <see cref="ExpireOverdue"/> ends it as <c>expired</c>.</item>
/// </list>
/// </remarks>
public sealed class RunQueueStore(SqliteConnection connection, StateTransitions transitions, TimeProvider clock, RunDataRoot data) : IRunQueueStore
{
    /// <summary>The cause code of a run that waited longer than the flow's maximum wait (CA-008.6).</summary>
    public const string ExpiredCause = "queue_wait_exceeded";

    // The limit of the flow of the run r: NULL for none (allow without a limit), else a count of running runs.
    private const string FlowLimit = "CASE coalesce(s.overlap_policy, 'queue') WHEN 'allow' THEN s.max_concurrent_runs ELSE 1 END";

    // The queue's connection is shared with the dispatcher's thread and the API's: one transaction at a time on it.
    private readonly Lock gate = PlatformDatabase.Gate(connection);
    private readonly IdempotencyKeys keys = new(connection, clock);

    /// <inheritdoc />
    public string Enqueue(RunRequest request)
    {
        var triggered = Trigger(request, null);
        return triggered.DroppedBecauseOf is { } active ? throw new RunDroppedException(request.FlowId, active) : triggered.RunId;
    }

    /// <inheritdoc />
    public string? Enqueue(RunRequest request, Action<string> created, Action<IReadOnlyList<string>> dropped)
    {
        ArgumentNullException.ThrowIfNull(created);
        ArgumentNullException.ThrowIfNull(dropped);
        var triggered = Trigger(request, null, created, dropped);
        return triggered.Dropped ? null : triggered.RunId;
    }

    /// <summary>Records a new queued run, as <see cref="Enqueue(RunRequest)"/>, and with <paramref name="claim"/> its
    /// idempotency key in the same transaction (CA-017.2; Data model, section 6.5): a repeat of the same key with
    /// the same request returns the run the first one created and creates nothing.</summary>
    /// <param name="request">The run.</param>
    /// <param name="claim">The idempotency key of the request, or null.</param>
    /// <param name="beforeCommit">Called inside the transaction with the new run's id, so that the caller's
    /// audit record joins it (<c>PlatformDatabase.BeginShared</c>, RF-020); not called on a replay.</param>
    /// <param name="dropped">Called inside the transaction when the overlap policy <c>drop</c> discards the request
    /// (CA-008.5), with the runs of the flow that caused it, so that the caller's record of the drop commits with
    /// the decision. The idempotency key is not recorded then: a later repeat is decided again.</param>
    /// <returns>The run, or a result with <see cref="RunTrigger.Dropped"/> when the request was discarded.</returns>
    /// <exception cref="IdempotencyKeyReusedException">The key was used with another request.</exception>
    public RunTrigger Trigger(RunRequest request, IdempotencyClaim? claim, Action<string>? beforeCommit = null, Action<IReadOnlyList<string>>? dropped = null)
    {
        lock (gate)
        {
            return TriggerLocked(request, claim, beforeCommit, dropped);
        }
    }

    private RunTrigger TriggerLocked(RunRequest request, IdempotencyClaim? claim, Action<string>? beforeCommit, Action<IReadOnlyList<string>>? dropped)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.EnvironmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FlowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FlowVersionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TriggeredBy);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ParametersHash);

        if (claim is not null && Claimed(claim, null) is { } earlier)
        {
            return earlier;
        }

        var now = clock.GetUtcNow();
        var id = Guid.CreateVersion7(now).ToString();
        var storePath = string.Create(CultureInfo.InvariantCulture, $"runs/{now:yyyy}/{now:MM}/{id}");
        CreateRunStore(request, id, storePath, now);
        using (var transaction = PlatformDatabase.BeginShared(connection))
        {
            if (claim is not null)
            {
                // Read again under the write lock: a request with the same key may have committed in between. The
                // run directory created above is then left without a run, which the recovery removes (section 8.2).
                if (Claimed(claim, transaction) is { } raced)
                {
                    return raced;
                }
            }

            // Decided under the write lock, so two triggers of the flow never both pass. The run directory made for
            // the request is removed after the commit.
            if (DropsOverlap(request, transaction) is { } active)
            {
                dropped?.Invoke(active);
                transaction.Commit();
                RemoveRunDirectory(storePath);
                return new RunTrigger(string.Empty, Replayed: false) { DroppedBecauseOf = active };
            }

            long? maxWait;
            using (var wait = Command(transaction, "SELECT max_queue_wait_ms FROM flow_settings WHERE flow_id = @flow;"))
            {
                wait.Parameters.AddWithValue("@flow", request.FlowId);
                maxWait = wait.ExecuteScalar() is long ms ? ms : null;
            }

            using (var seq = Command(transaction, "UPDATE sequences SET value = value + 1 WHERE name = 'run_queue' RETURNING value;"))
            using (var insert = Command(transaction, """
                INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, priority, queue_seq, trigger_kind,
                                  triggered_by, triggered_by_user_id, schedule_id, parameters_hash, requested_at, queue_deadline_at, store_path, isolated_node_id)
                VALUES (@id, @environment, @flow, @version, 'queued', @priority, @seq, @trigger, @by, @user, @schedule, @hash, @at, @deadline, @path, @isolated);
                """))
            {
                var queueSeq = (long)seq.ExecuteScalar()!;
                insert.Parameters.AddWithValue("@id", id);
                insert.Parameters.AddWithValue("@environment", request.EnvironmentId);
                insert.Parameters.AddWithValue("@flow", request.FlowId);
                insert.Parameters.AddWithValue("@version", request.FlowVersionId);
                insert.Parameters.AddWithValue("@priority", Priority(request.Priority));
                insert.Parameters.AddWithValue("@seq", queueSeq);
                insert.Parameters.AddWithValue("@trigger", Trigger(request.Trigger));
                insert.Parameters.AddWithValue("@by", request.TriggeredBy);
                insert.Parameters.AddWithValue("@user", (object?)request.TriggeredByUserId ?? DBNull.Value);
                insert.Parameters.AddWithValue("@schedule", (object?)request.ScheduleId ?? DBNull.Value);
                insert.Parameters.AddWithValue("@hash", request.ParametersHash);
                insert.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
                insert.Parameters.AddWithValue("@deadline", maxWait is { } ms ? now.ToUnixTimeMilliseconds() + ms : DBNull.Value);
                insert.Parameters.AddWithValue("@path", storePath);
                insert.Parameters.AddWithValue("@isolated", (object?)request.Isolated?.NodeId ?? DBNull.Value);
                insert.ExecuteNonQuery();
            }

            transitions.RecordCreation(transaction, EntityKind.Run, id, "enqueued", request.TriggeredBy);
            if (claim is not null)
            {
                keys.Record(claim, "run", id, transaction);
            }

            beforeCommit?.Invoke(id);
            transaction.Commit();
        }

        return new RunTrigger(id, Replayed: false);
    }

    /// <summary>The runs of the request's flow, queued or running, when its overlap policy is <c>drop</c> and there
    /// is at least one; null when the request is queued. A subflow call is never dropped.</summary>
    private List<string>? DropsOverlap(RunRequest request, SqliteTransaction transaction)
    {
        if (request.Trigger == TriggerKind.Subflow || request.Isolated is not null)
        {
            // A subflow call is part of its parent; a step run alone from the IDE is not a run of the flow.
            return null;
        }

        using var command = Command(transaction, """
            SELECT r.id FROM runs r JOIN flow_settings s ON s.flow_id = r.flow_id
            WHERE r.flow_id = @flow AND s.overlap_policy = 'drop' AND r.state IN ('queued', 'running') ORDER BY r.queue_seq;
            """);
        command.Parameters.AddWithValue("@flow", request.FlowId);
        using var reader = command.ExecuteReader();
        var active = new List<string>();
        while (reader.Read())
        {
            active.Add(reader.GetString(0));
        }

        return active.Count > 0 ? active : null;
    }

    private void RemoveRunDirectory(string storePath)
    {
        try
        {
            Directory.Delete(data.RunDirectory(storePath), recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A directory without a run is removed by the recovery at start (Data model, section 8.2).
        }
    }

    /// <summary>Cancels a queued run at once (RF-008; API specification, section 4.4): <c>queued → cancelled</c>
    /// with the requester recorded and the result in the run store first (Data model D3), in one transaction.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="requestedBy">Label of the principal who asked.</param>
    /// <param name="beforeCommit">Called inside the transaction, so that the caller's audit record joins it.</param>
    /// <returns>False when the run is not queued (anymore): nothing changed.</returns>
    public bool CancelQueued(string runId, string requestedBy, Action? beforeCommit = null)
    {
        lock (gate)
        {
            return CancelQueuedLocked(runId, requestedBy, beforeCommit);
        }
    }

    private bool CancelQueuedLocked(string runId, string requestedBy, Action? beforeCommit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedBy);
        using var transaction = PlatformDatabase.BeginShared(connection);
        string? storePath;
        using (var read = Command(transaction, "SELECT store_path FROM runs WHERE id = @id AND state = 'queued';"))
        {
            read.Parameters.AddWithValue("@id", runId);
            storePath = read.ExecuteScalar() as string;
        }

        if (storePath is null)
        {
            return false;
        }

        var now = clock.GetUtcNow();
        WriteQueuedResult(storePath, "cancelled", """{"code":"cancelled"}""", now);
        transitions.Apply(transaction, new StateChange(EntityKind.Run, runId, "queued", "cancelled", "cancel_requested", requestedBy));
        using (var update = Command(transaction, "UPDATE runs SET cancel_requested_at = @at, cancel_requested_by = @by, finished_at = @at WHERE id = @id;"))
        {
            update.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
            update.Parameters.AddWithValue("@by", requestedBy);
            update.Parameters.AddWithValue("@id", runId);
            update.ExecuteNonQuery();
        }

        beforeCommit?.Invoke();
        transaction.Commit();
        return true;
    }

    /// <inheritdoc />
    /// <remarks>The run's result goes into its run store first (Data model D3), with the code
    /// <see cref="ExpiredCause"/>, which is also the cause in the state history; then the run moves
    /// <c>queued → expired</c> with its end time, in one transaction for every run that expired in the pass. The
    /// flow's error policy for an expired run (notifications, DEC-43) is not applied here.</remarks>
    public IReadOnlyList<string> ExpireOverdue()
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            using var transaction = PlatformDatabase.BeginShared(connection);
            var overdue = new List<(string Id, string StorePath)>();
            using (var read = Command(transaction, """
                SELECT id, store_path FROM runs
                WHERE state = 'queued' AND queue_deadline_at IS NOT NULL AND queue_deadline_at < @now ORDER BY priority_rank, queue_seq;
                """))
            {
                read.Parameters.AddWithValue("@now", now.ToUnixTimeMilliseconds());
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    overdue.Add((reader.GetString(0), reader.GetString(1)));
                }
            }

            if (overdue.Count == 0)
            {
                return [];
            }

            foreach (var (id, storePath) in overdue)
            {
                WriteQueuedResult(storePath, "expired", $$"""{"code":"{{ExpiredCause}}"}""", now);
                transitions.Apply(transaction, new StateChange(EntityKind.Run, id, "queued", "expired", ExpiredCause, "system"));
                using var update = Command(transaction, "UPDATE runs SET finished_at = @at WHERE id = @id;");
                update.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
                update.Parameters.AddWithValue("@id", id);
                update.ExecuteNonQuery();
            }

            transaction.Commit();
            return [.. overdue.Select(r => r.Id)];
        }
    }

    /// <summary>True when the queued runs of <paramref name="flowId"/> wait for its own limit (CA-008.2): it has as
    /// many runs running as its policy and limit allow. The caller holds the connection's gate.</summary>
    public bool FlowAtLimit(string flowId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        using var command = Command(PlatformDatabase.CurrentTransaction(connection), $"""
            SELECT lim IS NOT NULL AND (SELECT count(*) FROM runs x WHERE x.flow_id = @flow AND x.state = 'running') >= lim
            FROM (SELECT {FlowLimit} AS lim FROM (SELECT @flow AS flow_id) f LEFT JOIN flow_settings s ON s.flow_id = f.flow_id);
            """);
        command.Parameters.AddWithValue("@flow", flowId);
        return command.ExecuteScalar() is long and not 0;
    }

    /// <inheritdoc />
    public DispatchedRun? StartNext(int globalLimit)
    {
        lock (gate)
        {
            return StartNextLocked(globalLimit);
        }
    }

    private DispatchedRun? StartNextLocked(int globalLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(globalLimit, 1);

        // BeginTransaction takes the write lock at once (BEGIN IMMEDIATE): the counts below cannot go stale.
        using var transaction = connection.BeginTransaction();
        using (var running = Command(transaction, "SELECT count(*) FROM runs WHERE state = 'running';"))
        {
            if ((long)running.ExecuteScalar()! >= globalLimit)
            {
                return null;
            }
        }

        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        string id;
        string priority;
        long queueSeq;
        // The first queued run in the order priority, then arrival, whose flow is under its own limit and whose
        // deadline has not passed (CA-008.1, CA-008.2, CA-008.6).
        using (var next = Command(transaction, $"""
            SELECT r.id, r.priority, r.queue_seq FROM runs r LEFT JOIN flow_settings s ON s.flow_id = r.flow_id
            WHERE r.state = 'queued' AND (r.queue_deadline_at IS NULL OR r.queue_deadline_at >= @now)
              AND ({FlowLimit} IS NULL OR (SELECT count(*) FROM runs x WHERE x.flow_id = r.flow_id AND x.state = 'running') < {FlowLimit})
            ORDER BY r.priority_rank, r.queue_seq LIMIT 1;
            """))
        {
            next.Parameters.AddWithValue("@now", now);
            using var reader = next.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            (id, priority, queueSeq) = (reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
        }

        transitions.Apply(transaction, new StateChange(EntityKind.Run, id, "queued", "running", "dispatch", "system"));
        using (var started = Command(transaction, "UPDATE runs SET started_at = coalesce(started_at, @at) WHERE id = @id;"))
        {
            started.Parameters.AddWithValue("@at", now);
            started.Parameters.AddWithValue("@id", id);
            started.ExecuteNonQuery();
        }

        transaction.Commit();
        return new DispatchedRun(id, Priority(priority), queueSeq);
    }

    /// <summary>The run an unexpired claim already created, or null when the key is free.</summary>
    /// <exception cref="IdempotencyKeyReusedException">The key was used with another request.</exception>
    private RunTrigger? Claimed(IdempotencyClaim claim, SqliteTransaction? transaction) =>
        keys.Claimed(claim, transaction) is { } runId ? new RunTrigger(runId, Replayed: true) : null;

    /// <summary>Writes the result of a run that ends while queued into its run store (Data model D3).</summary>
    private void WriteQueuedResult(string storePath, string status, string message, DateTimeOffset at)
    {
        try
        {
            using var store = RunStore.Open(data.RunDirectory(storePath));
            store.WriteResult(status, message, "{}", at);
        }
        catch (FileNotFoundException)
        {
            // A run without its store still leaves the queue; there is no result to keep.
        }
    }

    private void CreateRunStore(RunRequest request, string id, string storePath, DateTimeOffset now)
    {
        string flowKey;
        int version;
        using (var flow = connection.CreateCommand())
        {
            flow.CommandText = "SELECT f.flow_key, v.version_number FROM flow_versions v JOIN flows f ON f.id = v.flow_id WHERE v.id = @version AND f.id = @flow;";
            flow.Parameters.AddWithValue("@version", request.FlowVersionId);
            flow.Parameters.AddWithValue("@flow", request.FlowId);
            using var reader = flow.ExecuteReader();
            if (!reader.Read())
            {
                throw new ArgumentException($"flow version {request.FlowVersionId} of flow {request.FlowId} does not exist", nameof(request));
            }

            (flowKey, version) = (reader.GetString(0), reader.GetInt32(1));
        }

        var parameters = (request.Parameters ?? []).Select(p => new RunParameter(p.Name, p.Type, p.ValueJson)).ToList();
        using var store = RunStore.Create(data.RunDirectory(storePath), id, flowKey, version, now, parameters);
        if (request.Isolated is { } isolated)
        {
            // The engine gives these to the step run it creates for the node (CA-025.4).
            store.WriteInputs(RunEngine.IsolatedInputsKey(isolated.NodeId), isolated.InputsJson);
        }
    }

    private SqliteCommand Command(SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private static string Priority(RunPriority priority) => priority switch
    {
        RunPriority.High => "high",
        RunPriority.Normal => "normal",
        RunPriority.Low => "low",
        _ => throw new ArgumentOutOfRangeException(nameof(priority), priority, null),
    };

    private static RunPriority Priority(string stored) => stored switch
    {
        "high" => RunPriority.High,
        "low" => RunPriority.Low,
        _ => RunPriority.Normal,
    };

    private static string Trigger(TriggerKind trigger) => trigger switch
    {
        TriggerKind.Manual => "manual",
        TriggerKind.Schedule => "schedule",
        TriggerKind.Api => "api",
        TriggerKind.Subflow => "subflow",
        TriggerKind.RetryRun => "retry_run",
        TriggerKind.Ide => "ide",
        _ => throw new ArgumentOutOfRangeException(nameof(trigger), trigger, null),
    };
}
