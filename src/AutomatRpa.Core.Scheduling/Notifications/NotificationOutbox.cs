using System.Data.Common;
using AutomatRpa.Abstractions.Notifications;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Scheduling.Notifications;

/// <summary>A mail of the outbox to send.</summary>
/// <param name="Id">The row.</param>
/// <param name="Event">What happened.</param>
/// <param name="RunId">The run, for a failed or expired run.</param>
/// <param name="ScheduleId">The schedule, for a missed fire.</param>
/// <param name="Recipient">The mail address.</param>
/// <param name="Attempts">How many sends were tried already.</param>
public sealed record OutboxMail(string Id, NotificationEvent Event, string? RunId, string? ScheduleId, string Recipient, int Attempts);

/// <summary>The backlog of the outbox, for the health route (RNF-006).</summary>
/// <param name="Pending">Mails still to send.</param>
/// <param name="Failed">Mails that gave up after their last attempt.</param>
/// <param name="OldestPendingAt">When the oldest pending mail was queued, Unix milliseconds, or null.</param>
public sealed record OutboxBacklog(long Pending, long Failed, long? OldestPendingAt);

/// <summary>The durable outbox of notification mails (Data model <c>notification_outbox</c>; RF-015, DEC-43). A row
/// keeps only the event, the run or the schedule and the address: the text is composed when it is sent, from the
/// flow and the run, never with output data, parameter values or secrets (CA-015.5).</summary>
/// <param name="recipients">The users' addresses, from the identity module.</param>
/// <param name="clock">The clock.</param>
public sealed class NotificationOutbox(IMailRecipients recipients, TimeProvider clock) : INotificationOutbox
{
    /// <inheritdoc />
    /// <remarks>The scheduler calls it inside the transaction that records the missed fire, with
    /// <c>new NotificationRequest(NotificationEvent.ScheduleMissed, flowId, null, scheduleId)</c>.</remarks>
    public int Enqueue(DbTransaction transaction, NotificationRequest request)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(request);
        if ((request.Event == NotificationEvent.ScheduleMissed) != (request.ScheduleId is not null) || (request.ScheduleId is null) == (request.RunId is null))
        {
            throw new ArgumentException("a missed schedule names its schedule, a run event its run", nameof(request));
        }

        var tx = (SqliteTransaction)transaction;
        var users = new List<string>();
        using (var rules = Command(tx, "SELECT user_id FROM notification_rules WHERE flow_id = @flow AND event = @event AND user_id IS NOT NULL;",
            ("@flow", request.FlowId), ("@event", NotificationEvents.Code(request.Event))))
        using (var reader = rules.ExecuteReader())
        {
            while (reader.Read())
            {
                users.Add(reader.GetString(0));
            }
        }

        if (users.Count == 0)
        {
            return 0;
        }

        var now = clock.GetUtcNow();
        var queued = 0;
        foreach (var address in recipients.Addresses(transaction, users))
        {
            using var insert = Command(tx, """
                INSERT INTO notification_outbox (id, event, run_id, schedule_id, recipient, next_attempt_at, created_at)
                VALUES (@id, @event, @run, @schedule, @recipient, @at, @at);
                """, ("@id", Guid.CreateVersion7(now).ToString()), ("@event", NotificationEvents.Code(request.Event)), ("@run", request.RunId),
                ("@schedule", request.ScheduleId), ("@recipient", address), ("@at", now.ToUnixTimeMilliseconds()));
            insert.ExecuteNonQuery();
            queued++;
        }

        return queued;
    }

    /// <summary>Up to <paramref name="limit"/> pending mails due at <paramref name="now"/>, oldest first.</summary>
    public static IReadOnlyList<OutboxMail> Due(SqliteConnection connection, DateTimeOffset now, int limit)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var command = Command(connection, null, """
            SELECT id, event, run_id, schedule_id, recipient, attempts FROM notification_outbox
            WHERE status = 'pending' AND next_attempt_at <= @now ORDER BY next_attempt_at, id LIMIT @limit;
            """, ("@now", now.ToUnixTimeMilliseconds()), ("@limit", limit));
        using var reader = command.ExecuteReader();
        var mails = new List<OutboxMail>();
        while (reader.Read())
        {
            mails.Add(new OutboxMail(reader.GetString(0), NotificationEvents.Parse(reader.GetString(1)) ?? NotificationEvent.RunFailed,
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetInt32(5)));
        }

        return mails;
    }

    /// <summary>Records the outcome of one send: <c>sent</c>, <c>failed</c> or <c>abandoned</c> end it; <c>pending</c>
    /// with <paramref name="next"/> waits for another attempt.</summary>
    public static void Record(SqliteConnection connection, string id, string status, DateTimeOffset now, DateTimeOffset? next)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var command = Command(connection, null, """
            UPDATE notification_outbox SET status = @status, attempts = attempts + 1, next_attempt_at = @next,
              sent_at = CASE WHEN @status = 'sent' THEN @now ELSE sent_at END
            WHERE id = @id AND status = 'pending';
            """, ("@status", status), ("@next", next?.ToUnixTimeMilliseconds()), ("@now", now.ToUnixTimeMilliseconds()), ("@id", id));
        command.ExecuteNonQuery();
    }

    /// <summary>The backlog of the outbox.</summary>
    public static OutboxBacklog Backlog(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var command = Command(connection, null, """
            SELECT count(CASE WHEN status = 'pending' THEN 1 END), count(CASE WHEN status = 'failed' THEN 1 END),
                   min(CASE WHEN status = 'pending' THEN created_at END)
            FROM notification_outbox;
            """);
        using var reader = command.ExecuteReader();
        reader.Read();
        return new OutboxBacklog(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2));
    }

    private static SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters) =>
        Command(tx.Connection!, tx, sql, parameters);

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx ?? PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }
}
