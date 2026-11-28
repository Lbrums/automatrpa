using System.Globalization;
using System.Security.Cryptography;
using AutomatRpa.Abstractions.Notifications;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Scheduling.Notifications;

/// <summary>Options of <see cref="NotificationSender"/>.</summary>
public sealed class NotificationSenderOptions
{
    /// <summary>How many sends a mail gets before it is marked <c>failed</c>.</summary>
    public int MaxAttempts { get; init; } = 10;

    /// <summary>The wait after the first failed send; it doubles after each one.</summary>
    public TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest wait between two sends.</summary>
    public TimeSpan MaxRetry { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How many mails one pass sends at most.</summary>
    public int BatchSize { get; init; } = 20;

    /// <summary>The language of the mails (RNF-017: v1 ships pt-BR).</summary>
    public CultureInfo Culture { get; init; } = CultureInfo.GetCultureInfo("pt-BR");
}

/// <summary>Sends the mails of the notification outbox (RF-015, DEC-43) with retries and exponential backoff, over
/// SMTP with TLS only (<see cref="SmtpMailClient"/>, RNF-002). Each pass reads the installation's mail settings;
/// without them the mails wait. The SMTP password is a vault secret, released for the pass and zeroed after it
/// (RF-011); it never reaches a log, a setting or a response. A mail whose run no longer exists is abandoned.</summary>
/// <param name="connection">A platform database connection of the sender.</param>
/// <param name="settings">The installation's mail settings.</param>
/// <param name="notices">What the mails say about runs and flows.</param>
/// <param name="credentials">Releases the SMTP credential; null for servers without authentication only.</param>
/// <param name="client">The SMTP client.</param>
/// <param name="clock">The clock.</param>
/// <param name="options">Retries and batch size.</param>
/// <param name="log">Where problems are written: never a credential, an address or the server's text.</param>
public sealed class NotificationSender(
    SqliteConnection connection, IMailSettings settings, IRunNotices notices, IPlatformCredentials? credentials, SmtpMailClient client, TimeProvider clock,
    NotificationSenderOptions? options = null, Action<string>? log = null)
{
    /// <summary>The purpose of the credential release in the audit trail.</summary>
    public const string CredentialPurpose = "notification.smtp";

    private readonly NotificationSenderOptions options = options ?? new NotificationSenderOptions();

    /// <summary>Runs passes until <paramref name="cancellation"/> stops it.</summary>
    public async Task RunAsync(TimeSpan interval, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await PassAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // The loop must outlive any one failed pass; the next pass tries again.
            catch (Exception e)
#pragma warning restore CA1031
            {
                log?.Invoke($"a notification pass failed: {e.GetType().Name}");
            }

            try
            {
                await Task.Delay(interval, clock, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Sends the mails that are due.</summary>
    /// <returns>How many were sent.</returns>
    public async Task<int> PassAsync(CancellationToken cancellation = default)
    {
        if (settings.Current() is not { } mail)
        {
            return 0;
        }

        IReadOnlyList<OutboxMail> due;
        lock (PlatformDatabase.Gate(connection))
        {
            due = NotificationOutbox.Due(connection, clock.GetUtcNow(), options.BatchSize);
        }

        if (due.Count == 0)
        {
            return 0;
        }

        DeliveredCredential? credential = null;
        if (mail.CredentialSecret is { } secret)
        {
            credential = credentials?.Release(mail.CredentialEnvironmentId!, secret, "username_password", CredentialPurpose);
            if (credential is null)
            {
                log?.Invoke($"the SMTP credential '{secret}' could not be released; {due.Count} notification(s) wait");
                foreach (var row in due)
                {
                    Retry(row, permanent: false);
                }

                return 0;
            }
        }

        var sent = 0;
        try
        {
            foreach (var row in due)
            {
                cancellation.ThrowIfCancellationRequested();
                if (Compose(row, mail) is not { } outgoing)
                {
                    Record(row.Id, "abandoned", null);
                    continue;
                }

                try
                {
                    await client.SendAsync(mail, credential?.Value ?? ReadOnlyMemory<byte>.Empty, outgoing, cancellation).ConfigureAwait(false);
                    Record(row.Id, "sent", null);
                    sent++;
                }
                catch (MailTransportException e)
                {
                    log?.Invoke($"a notification was not sent ({e.Message}); attempt {row.Attempts + 1} of {options.MaxAttempts}");
                    Retry(row, e.Permanent);
                }
            }
        }
        finally
        {
            if (credential is not null)
            {
                CryptographicOperations.ZeroMemory(credential.Value);
            }
        }

        return sent;
    }

    private OutgoingMail? Compose(OutboxMail row, MailSettings mail)
    {
        if (row.RunId is { } runId)
        {
            return notices.Run(runId) is { } run ? MailComposer.ForRun(row.Event, run, row.Recipient, mail.RunLinkBase, options.Culture) : null;
        }

        if (row.ScheduleId is not { } scheduleId)
        {
            return null;
        }

        string? flowId, name;
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT flow_id, name FROM schedules WHERE id = @id;";
            command.Parameters.AddWithValue("@id", scheduleId);
            using var reader = command.ExecuteReader();
            (flowId, name) = reader.Read() ? (reader.GetString(0), reader.GetString(1)) : (null, null);
        }

        return flowId is not null && notices.Flow(flowId) is { } flow ? MailComposer.ForSchedule(flow, name!, row.Recipient, options.Culture) : null;
    }

    private void Retry(OutboxMail row, bool permanent)
    {
        var attempts = row.Attempts + 1;
        if (permanent || attempts >= options.MaxAttempts)
        {
            Record(row.Id, "failed", null);
            return;
        }

        var wait = TimeSpan.FromTicks(Math.Min(options.MaxRetry.Ticks, options.FirstRetry.Ticks * (1L << Math.Min(attempts - 1, 30))));
        Record(row.Id, "pending", clock.GetUtcNow() + wait);
    }

    private void Record(string id, string status, DateTimeOffset? next)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            NotificationOutbox.Record(connection, id, status, clock.GetUtcNow(), next);
        }
    }
}
