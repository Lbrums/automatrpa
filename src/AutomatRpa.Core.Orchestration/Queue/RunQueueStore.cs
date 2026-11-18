using System.Globalization;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Queue;

/// <summary>The idempotency key of a run request (CA-017.2; API specification, section 2.6).</summary>
/// <param name="Scope">The principal and the route family: a key belongs to its caller.</param>
/// <param name="Key">The <c>Idempotency-Key</c> header.</param>
/// <param name="RequestHash">Hash of the request: the same key with another request is refused.</param>
/// <param name="Lifetime">How long the key holds.</param>
public sealed record IdempotencyClaim(string Scope, string Key, string RequestHash, TimeSpan Lifetime);

/// <summary>A triggered run.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Replayed">True when the idempotency key had already created it (CA-017.2).</param>
public sealed record RunTrigger(string RunId, bool Replayed);

/// <summary>The idempotency key was used before with another request (<c>idempotency_key_reused</c>).</summary>
public sealed class IdempotencyKeyReusedException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public IdempotencyKeyReusedException()
        : base("the idempotency key was used with another request")
    {
    }

    /// <summary>Creates the exception.</summary>
    public IdempotencyKeyReusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public IdempotencyKeyReusedException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>The run queue over the platform database (RF-008, CA-008.1). A run enters queued, with an arrival
/// order taken from the <c>run_queue</c> sequence in the same transaction; it leaves through the state machine
/// (<c>queued → running</c>, cause <c>dispatch</c>), in the order of the partial index <c>runs_dispatch</c>:
/// priority, then arrival. The count of running runs and the move happen in one write transaction, so two
/// dispatchers never start more runs than the limit.</summary>
/// <para>A run's data comes first (Data model D3, section 8.1): the run directory and its <c>run.db</c>, with the
/// parameters, are created before the run is committed. A crash in between leaves a directory without a run;
/// removing such directories at start (Data model, section 8.2) comes with the core's recovery.</para>
public sealed class RunQueueStore(SqliteConnection connection, StateTransitions transitions, TimeProvider clock, RunDataRoot data) : IRunQueueStore
{
    // The queue's connection is shared with the dispatcher's thread and the API's: one transaction at a time on it.
    private readonly Lock gate = PlatformDatabase.Gate(connection);

    /// <inheritdoc />
    public string Enqueue(RunRequest request) => Trigger(request, null).RunId;

    /// <summary>Records a new queued run, as <see cref="Enqueue"/>, and with <paramref name="claim"/> its
    /// idempotency key in the same transaction (CA-017.2; Data model, section 6.5): a repeat of the same key with
    /// the same request returns the run the first one created and creates nothing.</summary>
    /// <param name="request">The run.</param>
    /// <param name="claim">The idempotency key of the request, or null.</param>
    /// <param name="beforeCommit">Called inside the transaction with the new run's id, so that the caller's
    /// audit record joins it (<c>PlatformDatabase.BeginShared</c>, RF-020); not called on a replay.</param>
    /// <exception cref="IdempotencyKeyReusedException">The key was used with another request.</exception>
    public RunTrigger Trigger(RunRequest request, IdempotencyClaim? claim, Action<string>? beforeCommit = null)
    {
        lock (gate)
        {
            return TriggerLocked(request, claim, beforeCommit);
        }
    }

    private RunTrigger TriggerLocked(RunRequest request, IdempotencyClaim? claim, Action<string>? beforeCommit)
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
        using var transaction = PlatformDatabase.BeginShared(connection);
        if (claim is not null)
        {
            // Read again under the write lock: a request with the same key may have committed in between. The
            // run directory created above is then left without a run, which the recovery removes (section 8.2).
            if (Claimed(claim, transaction) is { } raced)
            {
                return raced;
            }

            using var expired = Command(transaction, "DELETE FROM idempotency_keys WHERE scope = @scope AND key = @key;");
            expired.Parameters.AddWithValue("@scope", claim.Scope);
            expired.Parameters.AddWithValue("@key", claim.Key);
            expired.ExecuteNonQuery();
        }

        using (var seq = Command(transaction, "UPDATE sequences SET value = value + 1 WHERE name = 'run_queue' RETURNING value;"))
        using (var insert = Command(transaction, """
            INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, priority, queue_seq, trigger_kind,
                              triggered_by, triggered_by_user_id, parameters_hash, requested_at, store_path)
            VALUES (@id, @environment, @flow, @version, 'queued', @priority, @seq, @trigger, @by, @user, @hash, @at, @path);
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
            insert.Parameters.AddWithValue("@hash", request.ParametersHash);
            insert.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
            insert.Parameters.AddWithValue("@path", storePath);
            insert.ExecuteNonQuery();
        }

        transitions.RecordCreation(transaction, EntityKind.Run, id, "enqueued", request.TriggeredBy);
        if (claim is not null)
        {
            using var key = Command(transaction, """
                INSERT INTO idempotency_keys (scope, key, request_hash, resource_kind, resource_id, created_at, expires_at)
                VALUES (@scope, @key, @hash, 'run', @id, @at, @expires);
                """);
            key.Parameters.AddWithValue("@scope", claim.Scope);
            key.Parameters.AddWithValue("@key", claim.Key);
            key.Parameters.AddWithValue("@hash", claim.RequestHash);
            key.Parameters.AddWithValue("@id", id);
            key.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
            key.Parameters.AddWithValue("@expires", (now + claim.Lifetime).ToUnixTimeMilliseconds());
            key.ExecuteNonQuery();
        }

        beforeCommit?.Invoke(id);
        transaction.Commit();
        return new RunTrigger(id, Replayed: false);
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
        try
        {
            using var store = RunStore.Open(data.RunDirectory(storePath));
            store.WriteResult("cancelled", """{"code":"cancelled"}""", "{}", now);
        }
        catch (FileNotFoundException)
        {
            // A run without its store still leaves the queue; there is no result to keep.
        }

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

        // BeginTransaction takes the write lock at once (BEGIN IMMEDIATE): the count below cannot go stale.
        using var transaction = connection.BeginTransaction();
        using (var running = Command(transaction, "SELECT count(*) FROM runs WHERE state = 'running';"))
        {
            if ((long)running.ExecuteScalar()! >= globalLimit)
            {
                return null;
            }
        }

        string id;
        string priority;
        long queueSeq;
        using (var next = Command(transaction,
            "SELECT id, priority, queue_seq FROM runs WHERE state = 'queued' ORDER BY priority_rank, queue_seq LIMIT 1;"))
        using (var reader = next.ExecuteReader())
        {
            if (!reader.Read())
            {
                return null;
            }

            (id, priority, queueSeq) = (reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
        }

        transitions.Apply(transaction, new StateChange(EntityKind.Run, id, "queued", "running", "dispatch", "system"));
        using (var started = Command(transaction, "UPDATE runs SET started_at = coalesce(started_at, @at) WHERE id = @id;"))
        {
            started.Parameters.AddWithValue("@at", clock.GetUtcNow().ToUnixTimeMilliseconds());
            started.Parameters.AddWithValue("@id", id);
            started.ExecuteNonQuery();
        }

        transaction.Commit();
        return new DispatchedRun(id, Priority(priority), queueSeq);
    }

    /// <summary>The run an unexpired claim already created, or null when the key is free.</summary>
    /// <exception cref="IdempotencyKeyReusedException">The key was used with another request.</exception>
    private RunTrigger? Claimed(IdempotencyClaim claim, SqliteTransaction? transaction)
    {
        using var find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = "SELECT request_hash, resource_id FROM idempotency_keys WHERE scope = @scope AND key = @key AND expires_at > @now;";
        find.Parameters.AddWithValue("@scope", claim.Scope);
        find.Parameters.AddWithValue("@key", claim.Key);
        find.Parameters.AddWithValue("@now", clock.GetUtcNow().ToUnixTimeMilliseconds());
        using var reader = find.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return reader.GetString(0) == claim.RequestHash ? new RunTrigger(reader.GetString(1), Replayed: true) : throw new IdempotencyKeyReusedException();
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
    }

    private SqliteCommand Command(SqliteTransaction transaction, string sql)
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
