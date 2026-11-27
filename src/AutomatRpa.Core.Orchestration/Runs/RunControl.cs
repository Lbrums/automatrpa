using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>Creates runs that the engine starts by itself, outside a person's or a schedule's trigger: the child
/// run of a subflow (DEC-20) and the retry of a whole run (RF-003). The run's data comes first (D3): its directory
/// and <c>run.db</c> with the parameters exist before the row is written.</summary>
internal static class RunRows
{
    /// <summary>A run to create.</summary>
    /// <param name="EnvironmentId">Its environment.</param>
    /// <param name="FlowId">Its flow.</param>
    /// <param name="FlowVersionId">The version that runs.</param>
    /// <param name="FlowKey">The flow's key, for the run store.</param>
    /// <param name="FlowVersion">The version number, for the run store.</param>
    /// <param name="Priority">Its priority (<c>runs.priority</c>).</param>
    /// <param name="Trigger">Its trigger kind (<c>runs.trigger_kind</c>).</param>
    /// <param name="TriggeredBy">The label of who started the run that leads to it.</param>
    /// <param name="Parameters">Its parameters, validated.</param>
    /// <param name="ParentStepRunId">The subflow node of the parent run.</param>
    /// <param name="RetryOf">The run it retries.</param>
    /// <param name="RetryNumber">Its number among the retries.</param>
    /// <param name="Started">True to create it running at once (a subflow); otherwise it waits in the queue.</param>
    public sealed record NewRun(
        string EnvironmentId, string FlowId, string FlowVersionId, string FlowKey, int FlowVersion, string Priority, string Trigger, string TriggeredBy,
        IReadOnlyList<RunParameter> Parameters, string? ParentStepRunId = null, string? RetryOf = null, int RetryNumber = 0, bool Started = false);

    /// <summary>Creates the run in the caller's transaction and returns its id.</summary>
    public static string Insert(SqliteTransaction tx, StateTransitions transitions, TimeProvider clock, RunDataRoot data, NewRun run)
    {
        var now = clock.GetUtcNow();
        var id = Guid.CreateVersion7(now).ToString();
        var storePath = string.Create(CultureInfo.InvariantCulture, $"runs/{now:yyyy}/{now:MM}/{id}");
        using (RunStore.Create(data.RunDirectory(storePath), id, run.FlowKey, run.FlowVersion, now, run.Parameters))
        {
        }

        using var seq = tx.Connection!.CreateCommand();
        seq.Transaction = tx;
        seq.CommandText = "UPDATE sequences SET value = value + 1 WHERE name = 'run_queue' RETURNING value;";
        var queueSeq = (long)seq.ExecuteScalar()!;
        using var insert = tx.Connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, priority, queue_seq, trigger_kind, triggered_by, parent_step_run_id,
                              retry_of_run_id, retry_number, parameters_hash, requested_at, store_path)
            VALUES (@id, @environment, @flow, @version, 'queued', @priority, @seq, @trigger, @by, @parent, @retry, @number, @hash, @at, @path);
            """;
        insert.Parameters.AddWithValue("@id", id);
        insert.Parameters.AddWithValue("@environment", run.EnvironmentId);
        insert.Parameters.AddWithValue("@flow", run.FlowId);
        insert.Parameters.AddWithValue("@version", run.FlowVersionId);
        insert.Parameters.AddWithValue("@priority", run.Priority);
        insert.Parameters.AddWithValue("@seq", queueSeq);
        insert.Parameters.AddWithValue("@trigger", run.Trigger);
        insert.Parameters.AddWithValue("@by", run.TriggeredBy);
        insert.Parameters.AddWithValue("@parent", (object?)run.ParentStepRunId ?? DBNull.Value);
        insert.Parameters.AddWithValue("@retry", (object?)run.RetryOf ?? DBNull.Value);
        insert.Parameters.AddWithValue("@number", run.RetryNumber);
        insert.Parameters.AddWithValue("@hash", Hash(run.Parameters));
        insert.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
        insert.Parameters.AddWithValue("@path", storePath);
        insert.ExecuteNonQuery();
        transitions.RecordCreation(tx, EntityKind.Run, id, run.Trigger == "subflow" ? "subflow_called" : "run_retried", "system");
        if (run.Started)
        {
            transitions.Apply(tx, new StateChange(EntityKind.Run, id, "queued", "running", "subflow_started", "system"));
            using var started = tx.Connection.CreateCommand();
            started.Transaction = tx;
            started.CommandText = "UPDATE runs SET started_at = @at WHERE id = @id;";
            started.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
            started.Parameters.AddWithValue("@id", id);
            started.ExecuteNonQuery();
        }

        return id;
    }

    /// <summary>The parameters' hash, over their sorted names and values (<c>runs.parameters_hash</c>).</summary>
    public static string Hash(IReadOnlyList<RunParameter> parameters)
    {
        var text = new StringBuilder();
        foreach (var parameter in parameters.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            text.Append(parameter.Name).Append('\n').Append(parameter.Type).Append('\n').Append(parameter.ValueJson).Append('\n');
        }

        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

/// <summary>How a manual resume ended (CA-009.6).</summary>
public enum ResumeOutcome
{
    /// <summary>The run is running again from the step that failed.</summary>
    Resumed,

    /// <summary>The run does not exist.</summary>
    NotFound,

    /// <summary>Only a failed run can be resumed (RF-023).</summary>
    NotResumable,

    /// <summary>The run's data was erased at the end of its retention: there is nothing to reuse.</summary>
    DataPurged,
}

/// <summary>Control of running and finished runs by people and by the scheduling loop (RF-008, RF-009, RF-003):
/// cancelling a running run, resuming a failed one, and queueing the retries of whole runs. Each call is one
/// transaction on the platform database; the run engine carries out a cancellation on its next walk.</summary>
public sealed class RunControl(SqliteConnection connection, StateTransitions transitions, TimeProvider clock, RunDataRoot data, RunEngineOptions? options = null)
{
    private readonly RunEngineOptions settings = options ?? new RunEngineOptions();
    private readonly Lock gate = PlatformDatabase.Gate(connection);

    /// <summary>Asks a running run to stop (RF-008): the request is recorded at once, and the engine cancels its
    /// running and waiting steps, waits for them to end, runs the final action when it is <c>always</c>, and ends
    /// the run as cancelled.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="requestedBy">Label of the principal who asked.</param>
    /// <param name="beforeCommit">Called inside the transaction, so that the caller's audit record joins it.</param>
    /// <returns>False when the run is not running: nothing changed. A second request keeps the first one.</returns>
    public bool RequestCancel(string runId, string requestedBy, Action? beforeCommit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedBy);
        lock (gate)
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                UPDATE runs SET cancel_requested_at = coalesce(cancel_requested_at, @at), cancel_requested_by = coalesce(cancel_requested_by, @by), version = version + 1
                WHERE id = @id AND state = 'running';
                """;
            command.Parameters.AddWithValue("@at", clock.GetUtcNow().ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@by", requestedBy);
            command.Parameters.AddWithValue("@id", runId);
            if (command.ExecuteNonQuery() == 0)
            {
                return false;
            }

            beforeCommit?.Invoke();
            tx.Commit();
            return true;
        }
    }

    /// <summary>Resumes a failed run from the step that failed (RF-009, DEC-21, Q-04): the run keeps its id and
    /// returns to running; its failed and cancelled step runs become pending again, and the steps that succeeded
    /// keep their outputs and artifacts, which later steps reuse (CA-009.6). The decisions of blocks (a branch, a
    /// loop's items) are kept. The time limit of the run counts again from the resume.</summary>
    public ResumeOutcome Resume(string runId, string resumedBy, Action? beforeCommit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resumedBy);
        lock (gate)
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            string? state = null;
            string? storePath = null;
            var purged = false;
            using (var read = Command(tx, "SELECT state, store_path, data_purged_at FROM runs WHERE id = @id;", ("@id", runId)))
            using (var reader = read.ExecuteReader())
            {
                if (reader.Read())
                {
                    (state, storePath, purged) = (reader.GetString(0), reader.GetString(1), !reader.IsDBNull(2));
                }
            }

            if (state is null)
            {
                return ResumeOutcome.NotFound;
            }

            if (state != "failed")
            {
                return ResumeOutcome.NotResumable;
            }

            RunStore store;
            try
            {
                store = purged ? throw new FileNotFoundException() : RunStore.Open(data.RunDirectory(storePath!));
            }
            catch (FileNotFoundException)
            {
                return ResumeOutcome.DataPurged;
            }

            using (store)
            {
                var failed = new List<(string Id, string State)>();
                using (var rows = Command(tx, "SELECT id, state FROM step_runs WHERE run_id = @id AND state IN ('failed', 'cancelled') ORDER BY id;", ("@id", runId)))
                using (var reader = rows.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        failed.Add((reader.GetString(0), reader.GetString(1)));
                    }
                }

                var from = First(tx, runId);
                store.ClearResult();
                var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
                foreach (var (id, was) in failed)
                {
                    transitions.Apply(tx, new StateChange(EntityKind.StepRun, id, was, "pending", "run_resumed", resumedBy));
                    Execute(tx, "UPDATE step_runs SET finished_at = NULL, failure_category = NULL, child_run_id = NULL WHERE id = @id;", ("@id", id));
                }

                transitions.Apply(tx, new StateChange(EntityKind.Run, runId, "failed", "running", "run_resumed", resumedBy));
                Execute(tx, "UPDATE runs SET finished_at = NULL, failure_category = NULL, resume_count = resume_count + 1 WHERE id = @id;", ("@id", runId));
                Execute(tx, "INSERT INTO run_resumes (id, run_id, from_step_run_id, resumed_by, resumed_at) VALUES (@id, @run, @from, @by, @at);",
                    ("@id", Guid.CreateVersion7(clock.GetUtcNow()).ToString()), ("@run", runId), ("@from", from), ("@by", resumedBy), ("@at", now));
                beforeCommit?.Invoke();
                tx.Commit();
                return ResumeOutcome.Resumed;
            }
        }
    }

    /// <summary>Queues the retries of whole runs that are due (RF-003, <c>run.on_failure.retry_run</c>): a run that
    /// failed, whose flow version asks for a retry, whose delay has passed and whose number of retries is below the
    /// maximum, gets one new run of the same version with the same parameters, once (it is found by
    /// <c>retry_of_run_id</c>).</summary>
    /// <returns>The runs queued.</returns>
    public IReadOnlyList<string> QueueRunRetries()
    {
        lock (gate)
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var candidates = new List<(string Id, string Env, string Flow, string Version, string Content, string Key, int Number, string Priority, string By, int Retry, long Finished, string Store)>();
            using (var read = Command(tx, """
                SELECT r.id, r.environment_id, r.flow_id, r.flow_version_id, v.content, f.flow_key, v.version_number, r.priority, r.triggered_by, r.retry_number,
                       r.finished_at, r.store_path
                FROM runs r JOIN flow_versions v ON v.id = r.flow_version_id JOIN flows f ON f.id = r.flow_id
                WHERE r.state = 'failed' AND r.parent_step_run_id IS NULL AND r.finished_at >= @since AND r.data_purged_at IS NULL
                  AND v.content LIKE '%retry_run%'
                  AND NOT EXISTS (SELECT 1 FROM runs c WHERE c.retry_of_run_id = r.id);
                """, ("@since", now - (long)TimeSpan.FromDays(31).TotalMilliseconds)))
            using (var reader = read.ExecuteReader())
            {
                while (reader.Read())
                {
                    candidates.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                        reader.GetInt32(6), reader.GetString(7), reader.GetString(8), reader.GetInt32(9), reader.GetInt64(10), reader.GetString(11)));
                }
            }

            var queued = new List<string>();
            foreach (var run in candidates)
            {
                if (new FlowStructureValidator().Validate("flow", Encoding.UTF8.GetBytes(run.Content)).Document is not JsonObject flow ||
                    flow["run"]?["on_failure"]?["retry_run"] is not JsonObject retry ||
                    run.Retry >= FlowTree.WholeNumber(retry["max"]!) ||
                    run.Finished + (long)RunEngine.Duration((string)retry["delay"]!).TotalMilliseconds > now)
                {
                    continue;
                }

                IReadOnlyList<RunParameter> parameters;
                try
                {
                    using var store = RunStore.Open(data.RunDirectory(run.Store));
                    parameters = [.. store.Parameters().Values];
                }
                catch (FileNotFoundException)
                {
                    continue;
                }

                queued.Add(RunRows.Insert(tx, transitions, clock, data, new RunRows.NewRun(
                    run.Env, run.Flow, run.Version, run.Key, run.Number, run.Priority, "retry_run", run.By, parameters, RetryOf: run.Id, RetryNumber: run.Retry + 1)));
            }

            tx.Commit();
            return queued;
        }
    }

    /// <summary>The step the resume starts from: the first that failed, in the order they started.</summary>
    private string? First(SqliteTransaction tx, string runId) =>
        Scalar(tx, "SELECT id FROM step_runs WHERE run_id = @id AND state = 'failed' AND kind = 'step' ORDER BY started_at, id LIMIT 1;", ("@id", runId)) as string
        ?? Scalar(tx, "SELECT id FROM step_runs WHERE run_id = @id AND state = 'failed' ORDER BY started_at, id LIMIT 1;", ("@id", runId)) as string;

    /// <summary>The installation's limits, for the API to show.</summary>
    public RunEngineOptions Options => settings;

    private SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private void Execute(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        command.ExecuteNonQuery();
    }

    private object? Scalar(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }
}
