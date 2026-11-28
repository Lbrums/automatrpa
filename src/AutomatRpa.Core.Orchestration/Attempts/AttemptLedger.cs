using System.Globalization;
using AutomatRpa.Abstractions.Attempts;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Orchestration.State;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AutomatRpa.Core.Orchestration.Attempts;

/// <summary><see cref="IAttemptLedger"/> over the platform database (ADR-007 Part 1, RF-009). Each method runs in
/// one write transaction (or joins the caller's shared one) and changes states only through the state machine,
/// so every change has its history row (RF-023).
/// <para>The ownership rule (rule 6, AP-05): an attempt is current on an agent when it has the same id, the same
/// dispatch sequence and that agent, and is still dispatched or running. Only the current attempt starts,
/// completes or is refused.</para></summary>
/// <para>A successful result is accepted only with outputs that match the manifest of the step's type version;
/// otherwise the attempt and its step fail as permanent, with the cause <c>outputs_mismatch</c> (CA-004.6).</para>
/// <para>Retries (RF-003): with <see cref="StepRetries"/>, a failed attempt whose step's policy repeats its category,
/// while tries remain, moves the step to <c>waiting_retry</c> with the time of the next attempt; the run engine
/// offers it again when that time comes. Without it (M1 compositions) a failed attempt fails its step.</para>
/// <para>The result's data goes to the run store first, then the states commit here (Data model D3, section
/// 8.1): the outputs of a successful step, or the error of a failed one. A crash in between is repaired by the
/// agent sending the result again; the run store keeps the first write.</para>
public sealed class AttemptLedger(
    SqliteConnection connection, StateTransitions transitions, IStepTypeFacts stepTypes, TimeProvider clock, ILogger<AttemptLedger> logger,
    RunDataRoot data, StepRetries? retries = null, FlowState? state = null) : IAttemptLedger
{
    private const string System = "system";
    private const string ResultSavepoint = "attempt_result";

    private readonly StepOutputCheck outputs = new(stepTypes);

    /// <inheritdoc />
    public DispatchedAttempt Dispatch(string stepRunId, string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return InTransaction(tx =>
        {
            var (runId, used) = Read(tx, "SELECT run_id, attempts_used FROM step_runs WHERE id = @id;", r => (r.GetString(0), r.GetInt32(1)), ("@id", stepRunId));
            var seq = (long)Scalar(tx, "UPDATE sequences SET value = value + 1 WHERE name = 'dispatch' RETURNING value;")!;
            var number = used + 1;
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            transitions.Apply(tx, new StateChange(EntityKind.StepRun, stepRunId, "pending", "running", "dispatch", System));
            Execute(tx, "UPDATE step_runs SET attempts_used = @n, pending_reason = NULL, started_at = coalesce(started_at, @at) WHERE id = @id;",
                ("@n", number), ("@at", now), ("@id", stepRunId));
            var attemptId = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
            Execute(tx, """
                INSERT INTO attempts (id, step_run_id, number, dispatch_seq, agent_id, state, dispatched_at)
                VALUES (@id, @step, @n, @seq, @agent, 'dispatched', @at);
                """, ("@id", attemptId), ("@step", stepRunId), ("@n", number), ("@seq", seq), ("@agent", agentId), ("@at", now));
            transitions.RecordCreation(tx, EntityKind.Attempt, attemptId, "dispatch", System);
            return new DispatchedAttempt(new AttemptKey(attemptId, (ulong)seq), runId, stepRunId, number);
        });
    }

    /// <inheritdoc />
    public IReadOnlyList<AttemptKey> Live(string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return InTransaction(tx => ReadAll(tx, "SELECT id, dispatch_seq FROM attempts WHERE agent_id = @agent AND state IN ('dispatched', 'running') ORDER BY dispatch_seq;",
            r => new AttemptKey(r.GetString(0), (ulong)r.GetInt64(1)), ("@agent", agentId)));
    }

    /// <inheritdoc />
    public (string AgentId, AttemptKey Attempt)? LiveOf(string stepRunId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepRunId);
        return InTransaction(tx =>
        {
            var found = ReadAll(tx, "SELECT agent_id, id, dispatch_seq FROM attempts WHERE step_run_id = @step AND state IN ('dispatched', 'running');",
                r => (r.GetString(0), new AttemptKey(r.GetString(1), (ulong)r.GetInt64(2))), ("@step", stepRunId));
            return found.Count == 0 ? ((string, AttemptKey)?)null : found[0];
        });
    }

    /// <inheritdoc />
    public AttemptOrigin? Origin(string agentId, AttemptKey attempt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return InTransaction(tx =>
        {
            var found = ReadAll(tx, """
                SELECT s.run_id, s.id, r.environment_id, s.node_id FROM attempts a
                JOIN step_runs s ON s.id = a.step_run_id JOIN runs r ON r.id = s.run_id
                WHERE a.id = @id AND a.dispatch_seq = @seq AND a.agent_id = @agent;
                """, r => new AttemptOrigin(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)),
                ("@id", attempt.AttemptId), ("@seq", (long)attempt.DispatchSeq), ("@agent", agentId));
            return found.Count == 0 ? null : found[0];
        });
    }

    /// <inheritdoc />
    public bool Started(string agentId, AttemptKey attempt) => InTransaction(tx =>
    {
        var current = Current(tx, agentId, attempt);
        if (current is null)
        {
            return false;
        }

        if (current.Value.State == "dispatched")
        {
            transitions.Apply(tx, new StateChange(EntityKind.Attempt, attempt.AttemptId, "dispatched", "running", "agent_started", System));
            Execute(tx, "UPDATE attempts SET started_at = @at WHERE id = @id;", ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@id", attempt.AttemptId));
        }

        return true;
    });

    /// <inheritdoc />
    public ResultStatus Complete(string agentId, AttemptResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.ResultId);
        return InTransaction(tx =>
        {
            var recorded = Scalar(tx, "SELECT result_id FROM attempts WHERE id = @id;", ("@id", result.Attempt.AttemptId)) as string;
            if (recorded == result.ResultId)
            {
                return ResultStatus.Duplicate;
            }

            var current = Current(tx, agentId, result.Attempt);
            if (current is null)
            {
                RecordRejected(tx, agentId, result);
                return ResultStatus.Stale;
            }

            var (stepRunId, state) = current.Value;
            if (state == "dispatched")
            {
                // The result can overtake AttemptStarted after a reconnection; the process did run.
                transitions.Apply(tx, new StateChange(EntityKind.Attempt, result.Attempt.AttemptId, "dispatched", "running", "agent_started", System));
            }

            var verdict = result.Outcome == AttemptOutcome.Succeeded ? CheckOutputs(tx, stepRunId, result) : OutputVerdict.Matches;
            if (result.Outcome == AttemptOutcome.Succeeded && verdict.FailureCategory is null)
            {
                // The state writes and the files go with the success, all or none: a refused file rolls the writes back.
                tx.Save(ResultSavepoint);
                if (ApplyState(tx, stepRunId, result) is { } refusal)
                {
                    // RF-028: a refused write fails the step as permanent.
                    verdict = new OutputVerdict("permanent", refusal.Cause, [], [], refusal.Variable);
                }
                else if (StoreFiles(tx, stepRunId, result, verdict) is { } stored)
                {
                    if (stored.FailureCategory is not null)
                    {
                        tx.Rollback(ResultSavepoint);
                    }

                    verdict = stored;
                }

                tx.Release(ResultSavepoint);
            }
            else if (result.Files is { Count: > 0 })
            {
                // A failed attempt keeps only the evidence the step kept, such as a screenshot (CA-013.3, DEC-131);
                // its outputs and tables go.
                KeepEvidence(tx, stepRunId, result);
            }

            var (attemptState, stepState, category) = result.Outcome switch
            {
                AttemptOutcome.Succeeded when verdict.FailureCategory is not null => ("failed", "failed", verdict.FailureCategory),
                AttemptOutcome.Succeeded => ("succeeded", "succeeded", (string?)null),
                AttemptOutcome.Cancelled => ("cancelled", "cancelled", null),
                _ => ("failed", "failed", result.FailureCategory ?? "internal"),
            };
            var cause = verdict.Cause;
            RecordRunData(tx, stepRunId, result, verdict, category);
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            transitions.Apply(tx, new StateChange(EntityKind.Attempt, result.Attempt.AttemptId, "running", attemptState, cause, System));
            Execute(tx, """
                UPDATE attempts SET result_id = @result, result_received_at = @now, finished_at = @finished, failure_category = @category
                WHERE id = @id;
                """, ("@result", result.ResultId), ("@now", now), ("@finished", result.FinishedAt.ToUnixTimeMilliseconds()), ("@category", category),
                ("@id", result.Attempt.AttemptId));
            if (stepState == "failed" && Retry(tx, stepRunId, category!) is { } delay)
            {
                transitions.Apply(tx, new StateChange(EntityKind.StepRun, stepRunId, "running", "waiting_retry", "retry_scheduled", System));
                Execute(tx, "UPDATE step_runs SET next_attempt_at = @next, failure_category = @category WHERE id = @id;",
                    ("@next", now + (long)delay.TotalMilliseconds), ("@category", category), ("@id", stepRunId));
                return ResultStatus.Accepted;
            }

            transitions.Apply(tx, new StateChange(EntityKind.StepRun, stepRunId, "running", stepState, cause, System));
            Execute(tx, "UPDATE step_runs SET finished_at = @now, failure_category = @category WHERE id = @id;", ("@now", now), ("@category", category), ("@id", stepRunId));
            return ResultStatus.Accepted;
        });
    }

    /// <inheritdoc />
    public bool Refused(string agentId, AttemptKey attempt, string cause = "dispatch_refused") => InTransaction(tx =>
    {
        var current = Current(tx, agentId, attempt);
        if (current is not { State: "dispatched" })
        {
            return false;
        }

        var stepRunId = current.Value.StepRunId;
        transitions.Apply(tx, new StateChange(EntityKind.Attempt, attempt.AttemptId, "dispatched", "refused", cause, System));
        transitions.Apply(tx, new StateChange(EntityKind.StepRun, stepRunId, "running", "pending", cause, System));
        // A refused dispatch consumes no try (rule 9), nor does one that never reached the agent.
        Execute(tx, "UPDATE step_runs SET attempts_used = attempts_used - 1 WHERE id = @id;", ("@id", stepRunId));
        return true;
    });

    /// <inheritdoc />
    public void Interrupt(string agentId, AttemptKey attempt) => InTransaction(tx =>
    {
        var current = Current(tx, agentId, attempt);
        if (current is null)
        {
            return false;
        }

        var (stepRunId, state) = current.Value;
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        transitions.Apply(tx, new StateChange(EntityKind.Attempt, attempt.AttemptId, state, "failed", "interrupted", System));
        Execute(tx, "UPDATE attempts SET finished_at = @now, failure_category = 'interrupted' WHERE id = @id;", ("@now", now), ("@id", attempt.AttemptId));

        // An idempotent step is repeated; any other fails as interrupted (CA-009.3, DEC-22).
        var stepType = Scalar(tx, "SELECT step_type_version_id FROM step_runs WHERE id = @id;", ("@id", stepRunId)) as string;
        if (retries is not null)
        {
            // M4: the step's retry policy limits the repeats of an idempotent step (DEC-92, item 2).
            if (Retry(tx, stepRunId, "interrupted") is { } delay)
            {
                transitions.Apply(tx, new StateChange(EntityKind.StepRun, stepRunId, "running", "waiting_retry", "interrupted", System));
                Execute(tx, "UPDATE step_runs SET next_attempt_at = @next, failure_category = 'interrupted' WHERE id = @id;",
                    ("@next", now + (long)delay.TotalMilliseconds), ("@id", stepRunId));
            }
            else
            {
                transitions.Apply(tx, new StateChange(EntityKind.StepRun, stepRunId, "running", "failed", "interrupted", System));
                Execute(tx, "UPDATE step_runs SET finished_at = @now, failure_category = 'interrupted' WHERE id = @id;", ("@now", now), ("@id", stepRunId));
            }
        }
        else if (stepType is not null && stepTypes.IsIdempotent(stepType))
        {
            transitions.Apply(tx, new StateChange(EntityKind.StepRun, stepRunId, "running", "waiting_retry", "interrupted", System));
            Execute(tx, "UPDATE step_runs SET next_attempt_at = @now, failure_category = 'interrupted' WHERE id = @id;", ("@now", now), ("@id", stepRunId));
            transitions.Apply(tx, new StateChange(EntityKind.StepRun, stepRunId, "waiting_retry", "pending", "retry_due", System));
            Execute(tx, "UPDATE step_runs SET next_attempt_at = NULL WHERE id = @id;", ("@id", stepRunId));
        }
        else
        {
            transitions.Apply(tx, new StateChange(EntityKind.StepRun, stepRunId, "running", "failed", "interrupted", System));
            Execute(tx, "UPDATE step_runs SET finished_at = @now, failure_category = 'interrupted' WHERE id = @id;", ("@now", now), ("@id", stepRunId));
        }

        return true;
    });

    /// <summary>The interval before the next attempt of the step, or null when it does not repeat (RF-003).</summary>
    private TimeSpan? Retry(SqliteTransaction tx, string stepRunId, string category)
    {
        if (retries is null)
        {
            return null;
        }

        var stepType = Scalar(tx, "SELECT step_type_version_id FROM step_runs WHERE id = @id;", ("@id", stepRunId)) as string;
        return retries.Next(tx, stepRunId, category, stepType is not null && stepTypes.IsIdempotent(stepType));
    }

    /// <summary>Writes the result's data to the run store, before the states commit (D3): the outputs of a step
    /// that succeeded, or the error of one that failed. A platform failure is recorded by its cause code and the
    /// mismatches as details, so the interface can show them in the user's language (RNF-017).</summary>
    private void RecordRunData(SqliteTransaction tx, string stepRunId, AttemptResult result, OutputVerdict verdict, string? category)
    {
        if (result.Outcome == AttemptOutcome.Cancelled || (category is null && verdict.Outputs.Count == 0))
        {
            return;
        }

        var storePath = Scalar(tx, "SELECT r.store_path FROM step_runs s JOIN runs r ON r.id = s.run_id WHERE s.id = @id;", ("@id", stepRunId)) as string;
        RunStore store;
        try
        {
            store = RunStore.Open(data.RunDirectory(storePath!));
        }
        catch (FileNotFoundException)
        {
            // A run without its store (Data model, section 8.2) has nowhere to keep data; recovery fails the run.
            Log.RunStoreMissing(logger, stepRunId, result.Attempt.AttemptId);
            return;
        }

        using (store)
        {
            if (category is null)
            {
                if (!verdict.Stored)
                {
                    store.WriteOutputs(stepRunId, verdict.Outputs);
                }
            }
            else if (verdict.Details is not null)
            {
                store.WriteAttemptError(result.Attempt.AttemptId, new AttemptError(category, verdict.Cause, verdict.Details), clock.GetUtcNow());
            }
            else if (verdict.Variable is not null)
            {
                store.WriteAttemptError(result.Attempt.AttemptId,
                    new AttemptError(category, verdict.Cause, new JsonObject { ["variable"] = verdict.Variable }.ToJsonString()), clock.GetUtcNow());
            }
            else if (verdict.FailureCategory is not null)
            {
                var details = new JsonObject
                {
                    ["problems"] = new JsonArray([.. verdict.Problems.Select(p => (JsonNode)new JsonObject
                    {
                        ["output"] = p.Output,
                        ["kind"] = JsonNamingPolicy.SnakeCaseLower.ConvertName(p.Kind.ToString()),
                        ["expected"] = p.Expected,
                    })]),
                };
                store.WriteAttemptError(result.Attempt.AttemptId, new AttemptError(category, verdict.Cause, details.ToJsonString()), clock.GetUtcNow());
            }
            else
            {
                store.WriteAttemptError(result.Attempt.AttemptId, new AttemptError(category, result.Message, ValidDetails(result.DetailsJson)), clock.GetUtcNow());
            }
        }
    }

    /// <summary>The files of a successful result (RF-010, CA-010.3): tables loaded into the run store with their rows
    /// checked (CA-004.6), artifacts registered, outputs written; null when the result has no files and its outputs
    /// take the usual way.</summary>
    private OutputVerdict? StoreFiles(SqliteTransaction tx, string stepRunId, AttemptResult result, OutputVerdict matched)
    {
        var stepType = Scalar(tx, "SELECT step_type_version_id FROM step_runs WHERE id = @id;", ("@id", stepRunId)) as string;
        var manifest = outputs.Manifest(stepType);
        if (manifest is null || !AttemptFileIntake.Concerns(result, manifest))
        {
            return null;
        }

        if (RunDirectoryOf(tx, stepRunId) is not { } runDirectory || !File.Exists(Path.Combine(runDirectory, RunStore.FileName)))
        {
            Log.RunStoreMissing(logger, stepRunId, result.Attempt.AttemptId);
            return null;
        }

        var verdict = AttemptFileIntake.Store(runDirectory, stepRunId, result, manifest, matched, clock.GetUtcNow());
        if (verdict.FailureCategory is not null)
        {
            Log.FilesRefused(logger, result.Attempt.AttemptId, stepRunId, verdict.Cause, verdict.Details ?? "{}");
        }
        else
        {
            Locate(tx, stepRunId, verdict.ArtifactIds);
        }

        return verdict;
    }

    private void KeepEvidence(SqliteTransaction tx, string stepRunId, AttemptResult result)
    {
        if (result.Outcome == AttemptOutcome.Succeeded || RunDirectoryOf(tx, stepRunId) is not { } runDirectory
            || !File.Exists(Path.Combine(runDirectory, RunStore.FileName)))
        {
            DiscardFiles(tx, stepRunId, result.Attempt.AttemptId);
            return;
        }

        try
        {
            Locate(tx, stepRunId, AttemptFileIntake.StoreEvidence(runDirectory, stepRunId, result, clock.GetUtcNow()));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
        {
            // Evidence is a help to the operator, never a reason to lose the result.
            Log.FilesRefused(logger, result.Attempt.AttemptId, stepRunId, "evidence_not_kept", "{}");
        }
    }

    /// <summary>Records which run holds each artifact, so the API finds its file (DEC-131).</summary>
    private void Locate(SqliteTransaction tx, string stepRunId, IReadOnlyList<string> artifactIds)
    {
        foreach (var id in artifactIds)
        {
            Execute(tx, "INSERT OR IGNORE INTO artifact_locations (artifact_id, run_id) SELECT @id, run_id FROM step_runs WHERE id = @step;",
                ("@id", id), ("@step", stepRunId));
        }
    }

    private void DiscardFiles(SqliteTransaction tx, string stepRunId, string attemptId)
    {
        if (RunDirectoryOf(tx, stepRunId) is { } runDirectory)
        {
            AttemptFileIntake.Discard(runDirectory, attemptId);
        }
    }

    private string? RunDirectoryOf(SqliteTransaction tx, string stepRunId) =>
        Scalar(tx, "SELECT r.store_path FROM step_runs s JOIN runs r ON r.id = s.run_id WHERE s.id = @id;", ("@id", stepRunId)) is string storePath
            ? data.RunDirectory(storePath)
            : null;

    /// <summary>Applies the state writes of a successful result (RF-028); without a <see cref="FlowState"/>
    /// (M1 compositions) a result that writes state is refused as undeclared.</summary>
    private StateRefusal? ApplyState(SqliteTransaction tx, string stepRunId, AttemptResult result)
    {
        if (string.IsNullOrEmpty(result.StateJson) || result.StateJson == "{}")
        {
            return null;
        }

        var refusal = state is null ? new StateRefusal("state_not_declared", string.Empty) : state.Apply(tx, stepRunId, result.StateJson);
        if (refusal is not null)
        {
            Log.StateRefused(logger, result.Attempt.AttemptId, stepRunId, refusal.Cause, refusal.Variable);
        }

        return refusal;
    }

    /// <summary>Error details are untrusted: anything but one JSON object is dropped.</summary>
    private static string ValidDetails(string detailsJson)
    {
        try
        {
            return string.IsNullOrEmpty(detailsJson) ? "{}" : JsonNode.Parse(detailsJson) is JsonObject o ? o.ToJsonString() : "{}";
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    /// <summary>Checks a successful result's outputs against the manifest of the step's type version
    /// (CA-004.6). Mismatches are logged by output name and kind, never with values: outputs are untrusted (T-09).</summary>
    private OutputVerdict CheckOutputs(SqliteTransaction tx, string stepRunId, AttemptResult result)
    {
        var stepType = Scalar(tx, "SELECT step_type_version_id FROM step_runs WHERE id = @id;", ("@id", stepRunId)) as string;
        var verdict = outputs.Check(stepType, result.OutputsJson, result.SpilledOutputs as IReadOnlyCollection<string>);
        if (verdict.FailureCategory is not null)
        {
            Log.OutputsRefused(logger, result.Attempt.AttemptId, stepRunId, stepType ?? "-", verdict.Cause,
                string.Join(", ", verdict.Problems.Select(p => $"{p.Output}: {p.Kind}{(p.Expected.Length > 0 ? $" ({p.Expected})" : "")}")));
        }

        return verdict;
    }

    /// <summary>The step run and state of <paramref name="attempt"/> when it is the current one on the agent.</summary>
    private (string StepRunId, string State)? Current(SqliteTransaction tx, string agentId, AttemptKey attempt)
    {
        var found = ReadAll(tx, """
            SELECT step_run_id, state FROM attempts
            WHERE id = @id AND dispatch_seq = @seq AND agent_id = @agent AND state IN ('dispatched', 'running');
            """, r => (r.GetString(0), r.GetString(1)), ("@id", attempt.AttemptId), ("@seq", (long)attempt.DispatchSeq), ("@agent", agentId));
        return found.Count == 0 ? null : found[0];
    }

    /// <summary>A refused result is recorded once per result id, with why it was refused (DEC-59, CA-015.7). A
    /// result for an attempt the core never knew cannot be recorded against it and is only refused.</summary>
    private void RecordRejected(SqliteTransaction tx, string agentId, AttemptResult result)
    {
        var attempt = ReadAll(tx, "SELECT step_run_id, dispatch_seq, agent_id FROM attempts WHERE id = @id;",
            r => (StepRun: r.GetString(0), Seq: (ulong)r.GetInt64(1), Agent: r.GetString(2)), ("@id", result.Attempt.AttemptId));
        if (attempt.Count == 0 || Scalar(tx, "SELECT 1 FROM attempt_rejected_results WHERE attempt_id = @id AND result_id = @result;",
            ("@id", result.Attempt.AttemptId), ("@result", result.ResultId)) is not null)
        {
            return;
        }

        var (stepRun, seq, owner) = attempt[0];
        var newer = Scalar(tx, "SELECT 1 FROM attempts WHERE step_run_id = @step AND dispatch_seq > @seq;", ("@step", stepRun), ("@seq", (long)seq)) is not null;
        var reason = newer || seq != result.Attempt.DispatchSeq ? "obsolete" : owner != agentId ? "wrong_agent" : "wrong_state";
        Execute(tx, """
            INSERT INTO attempt_rejected_results (id, attempt_id, result_id, agent_id, reason, received_at)
            VALUES (@id, @attempt, @result, @agent, @reason, @at);
            """, ("@id", Guid.CreateVersion7(clock.GetUtcNow()).ToString()), ("@attempt", result.Attempt.AttemptId), ("@result", result.ResultId),
            ("@agent", agentId), ("@reason", reason), ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()));
    }

    /// <summary>Runs <paramref name="work"/> in the caller's shared transaction, or in its own.</summary>
    private T InTransaction<T>(Func<SqliteTransaction, T> work)
    {
        var shared = PlatformDatabase.CurrentTransaction(connection);
        if (shared is not null)
        {
            return work(shared);
        }

        using var own = PlatformDatabase.BeginShared(connection);
        var result = work(own);
        own.Commit();
        return result;
    }

    private SqliteCommand Command(SqliteTransaction tx, string sql, (string Name, object? Value)[] parameters)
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

    private T Read<T>(SqliteTransaction tx, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] parameters)
    {
        var rows = ReadAll(tx, sql, map, parameters);
        return rows.Count == 1 ? rows[0] : throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"expected one row, found {rows.Count}"));
    }

    private List<T> ReadAll<T>(SqliteTransaction tx, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(map(reader));
        }

        return rows;
    }
}

/// <summary>Structured log messages of the ledger (RNF-006).</summary>
internal static partial class Log
{
    [LoggerMessage(EventId = 2101, EventName = "AttemptOutputsRefused", Level = LogLevel.Warning,
        Message = "Attempt {AttemptId} of step run {StepRunId} failed: its outputs do not match step type version {StepTypeVersionId} ({Cause}): {Problems}")]
    public static partial void OutputsRefused(ILogger logger, string attemptId, string stepRunId, string stepTypeVersionId, string cause, string problems);

    [LoggerMessage(EventId = 2102, EventName = "RunStoreMissing", Level = LogLevel.Error,
        Message = "The run of step run {StepRunId} has no run store: the result data of attempt {AttemptId} was not kept (Data model, section 8.2)")]
    public static partial void RunStoreMissing(ILogger logger, string stepRunId, string attemptId);

    [LoggerMessage(EventId = 2103, EventName = "AttemptStateRefused", Level = LogLevel.Warning,
        Message = "Attempt {AttemptId} of step run {StepRunId} failed: its state write was refused ({Cause}, variable {Variable})")]
    public static partial void StateRefused(ILogger logger, string attemptId, string stepRunId, string cause, string variable);

    [LoggerMessage(EventId = 2104, EventName = "AttemptFilesRefused", Level = LogLevel.Warning,
        Message = "Attempt {AttemptId} of step run {StepRunId} failed: its files do not match its outputs ({Cause}): {Details}")]
    public static partial void FilesRefused(ILogger logger, string attemptId, string stepRunId, string cause, string details);
}
