using System.Globalization;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Queue;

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
    /// <inheritdoc />
    public string Enqueue(RunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.EnvironmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FlowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FlowVersionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TriggeredBy);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ParametersHash);

        var now = clock.GetUtcNow();
        var id = Guid.CreateVersion7(now).ToString();
        var storePath = string.Create(CultureInfo.InvariantCulture, $"runs/{now:yyyy}/{now:MM}/{id}");
        CreateRunStore(request, id, storePath, now);
        using var transaction = connection.BeginTransaction();
        using (var seq = Command(transaction, "UPDATE sequences SET value = value + 1 WHERE name = 'run_queue' RETURNING value;"))
        using (var insert = Command(transaction, """
            INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, priority, queue_seq, trigger_kind,
                              triggered_by, parameters_hash, requested_at, store_path)
            VALUES (@id, @environment, @flow, @version, 'queued', @priority, @seq, @trigger, @by, @hash, @at, @path);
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
            insert.Parameters.AddWithValue("@hash", request.ParametersHash);
            insert.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
            insert.Parameters.AddWithValue("@path", storePath);
            insert.ExecuteNonQuery();
        }

        transitions.RecordCreation(transaction, EntityKind.Run, id, "enqueued", request.TriggeredBy);
        transaction.Commit();
        return id;
    }

    /// <inheritdoc />
    public DispatchedRun? StartNext(int globalLimit)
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
