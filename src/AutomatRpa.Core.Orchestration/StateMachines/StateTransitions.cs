using System.Globalization;
using AutomatRpa.Abstractions.Notifications;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AutomatRpa.Core.Orchestration.StateMachines;

/// <summary>A requested change of state.</summary>
/// <param name="Kind">The entity.</param>
/// <param name="EntityId">Its id.</param>
/// <param name="From">The state the caller read; the change applies only if the entity is still in it.</param>
/// <param name="To">The new state.</param>
/// <param name="Cause">Stable code of the cause (<c>dispatch</c>, <c>completed</c>, <c>retry_scheduled</c>,
/// <c>lease_lost</c>...), lowercase letters, digits and underscores.</param>
/// <param name="Actor"><c>system</c> or the label of the principal that asked for it.</param>
public sealed record StateChange(EntityKind Kind, string EntityId, string From, string To, string Cause, string Actor);

/// <summary>One row of the state history (CA-023.2).</summary>
/// <param name="Id">Position in the history, increasing.</param>
/// <param name="Kind">The entity.</param>
/// <param name="EntityId">Its id.</param>
/// <param name="From">State before, or null for the creation.</param>
/// <param name="To">State after.</param>
/// <param name="At">When, in UTC with millisecond precision.</param>
/// <param name="Cause">Stable code of the cause.</param>
/// <param name="Actor"><c>system</c> or a principal label.</param>
/// <param name="ResourceVersion">The entity version after the change, the one the API returns (ADR-009).</param>
public sealed record StateTransitionRecord(
    long Id, EntityKind Kind, string EntityId, string? From, string To, DateTimeOffset At, string Cause, string Actor, long ResourceVersion);

/// <summary>A transition that is not in the published state machine (CA-023.1). It is an internal error: a
/// defect of the core, never of the user or of the step. The change is not applied, the caller's transaction
/// must be rolled back, and the refusal has already been logged when this is thrown.</summary>
public sealed class StateTransitionRefusedException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public StateTransitionRefusedException(EntityKind kind, string entityId, string? from, string to, Exception? inner = null)
        : base(string.Create(CultureInfo.InvariantCulture,
            $"internal error: {StateMachine.StorageName(kind)} {entityId} cannot go from {from ?? "(new)"} to {to} (CA-023.1)"), inner)
    {
        Kind = kind;
        EntityId = entityId;
        From = from;
        To = to;
    }

    /// <summary>The entity.</summary>
    public EntityKind Kind { get; }

    /// <summary>Its id.</summary>
    public string EntityId { get; }

    /// <summary>State before, or null for a creation.</summary>
    public string? From { get; }

    /// <summary>The refused state.</summary>
    public string To { get; }

    /// <summary>The failure category of RF-003 this error belongs to.</summary>
    public const string FailureCategory = "internal";
}

/// <summary>The entity is not in the state the caller read: another transaction changed it first, or it does
/// not exist. This is a normal outcome of concurrency (a result that arrives after a cancellation, for
/// example), not an internal error; the caller reads the entity again and decides.</summary>
public sealed class StateConflictException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public StateConflictException(EntityKind kind, string entityId, string expected, string? actual)
        : base(string.Create(CultureInfo.InvariantCulture,
            $"{StateMachine.StorageName(kind)} {entityId} is {actual ?? "missing"}, not {expected}"))
    {
        Kind = kind;
        EntityId = entityId;
        Expected = expected;
        Actual = actual;
    }

    /// <summary>The entity.</summary>
    public EntityKind Kind { get; }

    /// <summary>Its id.</summary>
    public string EntityId { get; }

    /// <summary>The state the caller expected.</summary>
    public string Expected { get; }

    /// <summary>The state found, or null when the entity does not exist.</summary>
    public string? Actual { get; }
}

/// <summary>Applies state changes to runs, step runs and attempts (RF-023). Every change is checked against the
/// published machine, bumps the entity version and writes its row in <c>state_transitions</c> inside the
/// caller's transaction, so the change and its history commit together (AP-05, Data model D2); the event of
/// the real-time channel is published by the caller after the commit (ADR-009). The database triggers enforce
/// the same table underneath; a refusal from either is logged as an internal error and thrown as
/// <see cref="StateTransitionRefusedException"/> (CA-023.1).</summary>
public sealed partial class StateTransitions(TimeProvider clock, ILogger<StateTransitions> logger)
{
    private const int MaxCodeLength = 64;

    /// <summary>The notification outbox of the queue and schedule module, wired by the host (RF-015, DEC-43): a run
    /// that ends <c>failed</c> or <c>expired</c> queues its mails in the same transaction as its final state, so a crash
    /// never loses one and a rollback never sends one. Null queues nothing.</summary>
    public INotificationOutbox? Notifications { get; init; }

    /// <summary>Records the creation of an entity that the caller has just inserted in the same transaction:
    /// the first history row, from no state to the initial one.</summary>
    /// <returns>The entity version.</returns>
    public long RecordCreation(SqliteTransaction transaction, EntityKind kind, string entityId, string cause, string actor)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        CheckCode(cause, nameof(cause));
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var connection = Connection(transaction);
        using var read = Command(connection, transaction, $"SELECT state, version FROM {Table(kind)} WHERE id = @id;");
        read.Parameters.AddWithValue("@id", entityId);
        string state;
        long version;
        using (var reader = read.ExecuteReader())
        {
            if (!reader.Read())
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                    $"{StateMachine.StorageName(kind)} {entityId} must be inserted before its creation is recorded"));
            }

            state = reader.GetString(0);
            version = reader.GetInt64(1);
        }

        if (!StateMachine.InitialStates(kind).Contains(state))
        {
            throw Refused(kind, entityId, null, state, null);
        }

        Insert(connection, transaction, kind, entityId, null, state, cause, actor, version);
        return version;
    }

    /// <summary>Applies <paramref name="change"/> inside <paramref name="transaction"/>.</summary>
    /// <returns>The entity version after the change.</returns>
    /// <exception cref="StateTransitionRefusedException">The machine has no such transition (CA-023.1).</exception>
    /// <exception cref="StateConflictException">The entity is no longer in <see cref="StateChange.From"/>.</exception>
    public long Apply(SqliteTransaction transaction, StateChange change)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(change);
        ArgumentException.ThrowIfNullOrWhiteSpace(change.EntityId);
        CheckCode(change.Cause, nameof(change));
        ArgumentException.ThrowIfNullOrWhiteSpace(change.Actor);

        if (!StateMachine.IsAllowed(change.Kind, change.From, change.To))
        {
            throw Refused(change.Kind, change.EntityId, change.From, change.To, null);
        }

        var connection = Connection(transaction);
        // A refused dispatch gives the try back (ADR-007 rule 9): the attempt keeps no number, as the CHECK of
        // the attempts table requires in the same statement.
        var number = change.Kind == EntityKind.Attempt && change.To == "refused" ? ", number = NULL" : string.Empty;
        using var update = Command(connection, transaction,
            $"UPDATE {Table(change.Kind)} SET state = @to, version = version + 1{number} WHERE id = @id AND state = @from RETURNING version;");
        update.Parameters.AddWithValue("@to", change.To);
        update.Parameters.AddWithValue("@id", change.EntityId);
        update.Parameters.AddWithValue("@from", change.From);
        object? result;
        try
        {
            result = update.ExecuteScalar();
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19 && e.Message.Contains("(CA-023.1)", StringComparison.Ordinal))
        {
            // The trigger refused what the code allowed: this copy and the table disagree.
            throw Refused(change.Kind, change.EntityId, change.From, change.To, e);
        }

        if (result is null)
        {
            using var read = Command(connection, transaction, $"SELECT state FROM {Table(change.Kind)} WHERE id = @id;");
            read.Parameters.AddWithValue("@id", change.EntityId);
            throw new StateConflictException(change.Kind, change.EntityId, change.From, read.ExecuteScalar() as string);
        }

        var version = (long)result;
        Insert(connection, transaction, change.Kind, change.EntityId, change.From, change.To, change.Cause, change.Actor, version);
        if (change.Kind == EntityKind.Run && Notifications is { } outbox && change.To is "failed" or "expired")
        {
            using var flow = Command(connection, transaction, "SELECT flow_id FROM runs WHERE id = @id;");
            flow.Parameters.AddWithValue("@id", change.EntityId);
            var notice = change.To == "failed" ? NotificationEvent.RunFailed : NotificationEvent.RunExpired;
            outbox.Enqueue(transaction, new NotificationRequest(notice, (string)flow.ExecuteScalar()!, change.EntityId, null));
        }

        return version;
    }

    /// <summary>The state history of a run: its own transitions and those of its step runs and attempts, in
    /// the order they happened (CA-023.2).</summary>
    public static IReadOnlyList<StateTransitionRecord> History(SqliteConnection connection, string runId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        using var command = Command(connection, null,
            "SELECT id, entity_kind, entity_id, from_state, to_state, at, cause, actor, resource_version " +
            "FROM state_transitions WHERE run_id = @run ORDER BY id;");
        command.Parameters.AddWithValue("@run", runId);
        using var reader = command.ExecuteReader();
        var rows = new List<StateTransitionRecord>();
        while (reader.Read())
        {
            rows.Add(new StateTransitionRecord(
                reader.GetInt64(0),
                Kind(reader.GetString(1)),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetInt64(8)));
        }

        return rows;
    }

    private void Insert(
        SqliteConnection connection, SqliteTransaction transaction, EntityKind kind, string entityId, string? from, string to,
        string cause, string actor, long version)
    {
        var runId = kind switch
        {
            EntityKind.Run => "@id",
            EntityKind.StepRun => "(SELECT run_id FROM step_runs WHERE id = @id)",
            _ => "(SELECT s.run_id FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE a.id = @id)",
        };
        using var insert = Command(connection, transaction,
            "INSERT INTO state_transitions (entity_kind, entity_id, run_id, from_state, to_state, at, cause, actor, resource_version) " +
            $"VALUES (@kind, @id, {runId}, @from, @to, @at, @cause, @actor, @version);");
        insert.Parameters.AddWithValue("@kind", StateMachine.StorageName(kind));
        insert.Parameters.AddWithValue("@id", entityId);
        insert.Parameters.AddWithValue("@from", (object?)from ?? DBNull.Value);
        insert.Parameters.AddWithValue("@to", to);
        insert.Parameters.AddWithValue("@at", clock.GetUtcNow().ToUnixTimeMilliseconds());
        insert.Parameters.AddWithValue("@cause", cause);
        insert.Parameters.AddWithValue("@actor", actor);
        insert.Parameters.AddWithValue("@version", version);
        insert.ExecuteNonQuery();
    }

    private StateTransitionRefusedException Refused(EntityKind kind, string entityId, string? from, string to, Exception? inner)
    {
        LogRefused(logger, inner, StateMachine.StorageName(kind), entityId, from ?? "(new)", to);
        return new StateTransitionRefusedException(kind, entityId, from, to, inner);
    }

    [LoggerMessage(EventId = 2301, EventName = "StateTransitionRefused", Level = LogLevel.Error,
        Message = "Internal error: transition of {EntityKind} {EntityId} from {FromState} to {ToState} is not in the state machine (CA-023.1)")]
    private static partial void LogRefused(ILogger logger, Exception? exception, string entityKind, string entityId, string fromState, string toState);

    private static void CheckCode(string code, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code, parameter);
        if (code.Length > MaxCodeLength || !char.IsAsciiLetterLower(code[0]) ||
            !code.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_'))
        {
            throw new ArgumentException($"the cause must be a stable code of lowercase letters, digits and underscores, got '{code}'", parameter);
        }
    }

    private static SqliteConnection Connection(SqliteTransaction transaction) =>
        transaction.Connection ?? throw new ArgumentException("the transaction has already finished", nameof(transaction));

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private static string Table(EntityKind kind) => kind switch
    {
        EntityKind.Run => "runs",
        EntityKind.StepRun => "step_runs",
        EntityKind.Attempt => "attempts",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static EntityKind Kind(string stored) => stored switch
    {
        "run" => EntityKind.Run,
        "step_run" => EntityKind.StepRun,
        "attempt" => EntityKind.Attempt,
        _ => throw new InvalidOperationException($"unexpected entity kind '{stored}' in the history of a run"),
    };
}
