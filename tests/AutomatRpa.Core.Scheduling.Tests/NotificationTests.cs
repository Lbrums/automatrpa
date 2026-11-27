using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using AutomatRpa.Abstractions.Notifications;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using AutomatRpa.Core.Scheduling.Notifications;
using AutomatRpa.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>Notifications by mail (RF-015, DEC-43, CA-015.5): the outbox filled with a run's final state, the sender
/// with retries and backoff, and the SMTP client that only speaks over TLS (RNF-002). Values are obviously fake.</summary>
public sealed class NotificationTests : IDisposable
{
    private const string OutputMarker = "fake-output-value-4242";
    private const string ParameterMarker = "fake-parameter-value-1717";
    private const string SecretMarker = "fake-smtp-password-0001";

    private readonly string directory = Directory.CreateTempSubdirectory("arp-notify-").FullName;
    private readonly TestClock clock = new(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
    private readonly SqliteConnection connection;
    private readonly FixedSettings settings = new();
    private int queueSeq;

    public NotificationTests()
    {
        var path = Path.Combine(directory, "platform.db");
        new Migrator(clock).Migrate(path, PlatformMigrations.All);
        connection = PlatformDatabase.Open(path);
        Execute("""
            INSERT INTO environments (id, kind, name) VALUES ('env', 'production', 'prod');
            INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder', 'env', 'f', 0);
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('flow', 'env', 'folder', 'billing_close', 't', 0);
            INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at)
              VALUES ('flow-v1', 'flow', 1, 'fake', 'sha256:00', 'automatrpa/flow/v1', 'cli', 't', 0);
            INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES
              ('user-ana', 'ana', 'Ana', 'local', 'fake', 0), ('user-bia', 'bia', 'Bia', 'local', 'fake', 0), ('user-caio', 'caio', 'Caio', 'local', 'fake', 0);
            INSERT INTO notification_rules (id, flow_id, event, user_id) VALUES
              ('rule-1', 'flow', 'run_failed', 'user-ana'), ('rule-2', 'flow', 'run_failed', 'user-bia'), ('rule-3', 'flow', 'run_expired', 'user-caio');
            INSERT INTO schedules (id, environment_id, flow_id, name, recurrence, time_zone, created_by, created_at, updated_at)
              VALUES ('schedule', 'env', 'flow', 'nightly close', '{}', 'America/Sao_Paulo', 't', 0, 0);
            """);
    }

    public void Dispose()
    {
        connection.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    private void Execute(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static readonly FakeRecipients Recipients = new(new Dictionary<string, string>
    {
        ["user-ana"] = "ana@example.test",
        ["user-bia"] = "bia@example.test",
    });

    /// <summary>A running run with a step that succeeded with an output and a step that failed.</summary>
    private string RunningRun(string id)
    {
        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        Execute($"""
            INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, queue_seq, trigger_kind, triggered_by, parameters_hash, requested_at, store_path)
              VALUES ('{id}', 'env', 'flow', 'flow-v1', 'queued', {++queueSeq}, 'manual', 't', 'sha256:00', {at}, 'runs/{id}');
            UPDATE runs SET state = 'running', started_at = {at} WHERE id = '{id}';
            INSERT INTO step_runs (id, run_id, node_id, kind, state) VALUES ('{id}-s1', '{id}', 'fetch_invoices', 'step', 'pending'), ('{id}-s2', '{id}', 'post_ledger', 'step', 'pending');
            UPDATE step_runs SET state = 'running' WHERE run_id = '{id}';
            UPDATE step_runs SET state = 'succeeded', finished_at = {at} WHERE id = '{id}-s1';
            UPDATE step_runs SET state = 'failed', failure_category = 'permanent', finished_at = {at + 1} WHERE id = '{id}-s2';
            """);
        var data = new RunDataRoot(Path.Combine(directory, "data"));
        using var store = RunStore.Create(data.RunDirectory($"runs/{id}"), id, "billing_close", 1, clock.GetUtcNow(),
            [new RunParameter("customer", "string", $"\"{ParameterMarker}\"")]);
        store.WriteOutputs($"{id}-s1", [new StepOutputValue("total", "string", $"\"{OutputMarker}\"")]);
        return id;
    }

    private StateTransitions Transitions() => new(clock, NullLogger<StateTransitions>.Instance) { Notifications = new NotificationOutbox(Recipients, clock) };

    private void End(string runId, string to, bool commit = true)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            Transitions().Apply(tx, new StateChange(EntityKind.Run, runId, to == "expired" ? "queued" : "running", to, "test", "system"));
            if (commit)
            {
                tx.Commit();
            }
        }
    }

    private NotificationSender Sender(FakeSmtpServer server, IPlatformCredentials? credentials = null, NotificationSenderOptions? options = null) =>
        new(connection, settings, new RunNotices(connection), credentials, new SmtpMailClient(new SmtpClientOptions
        {
            ServerCertificateValidation = server.Pinned,
            Timeout = TimeSpan.FromSeconds(10),
        }), clock, options);

    private static MailSettings Settings(FakeSmtpServer server, MailTlsMode tls, bool credential = false) => new(
        "localhost", server.Port, tls, "rpa@example.test", "https://rpa.example.test/", credential ? "env" : null, credential ? "smtp.notifications" : null);

    [Fact]
    public async Task CA_015_5_a_failed_run_mails_the_flow_the_run_the_step_and_the_link_without_any_output_data()
    {
        await using var server = new FakeSmtpServer(FakeSmtpServer.Mode.StartTls, "rpa-mailer", SecretMarker);
        settings.Value = Settings(server, MailTlsMode.StartTls, credential: true);
        var run = RunningRun("run-failed");

        // The final state queues one mail per user with an address (Caio's rule is for another event).
        End(run, "failed");
        Assert.Equal(["ana@example.test", "bia@example.test"],
            Rows("SELECT recipient FROM notification_outbox WHERE run_id = 'run-failed' AND status = 'pending' ORDER BY recipient"));

        var credentials = new FakeCredentials(SecretMarker);
        Assert.Equal(2, await Sender(server, credentials).PassAsync(TestContext.Current.CancellationToken));

        Assert.Equal(2, server.Mails.Count);
        var mail = server.Mails.Single(m => m.To == "ana@example.test");
        Assert.Equal("rpa@example.test", mail.From);
        Assert.Contains("billing_close", mail.Subject, StringComparison.Ordinal);
        Assert.Contains("billing_close", mail.Body, StringComparison.Ordinal);
        Assert.Contains(run, mail.Body, StringComparison.Ordinal);
        Assert.Contains("post_ledger", mail.Body, StringComparison.Ordinal);
        Assert.Contains("https://rpa.example.test/runs/run-failed", mail.Body, StringComparison.Ordinal);
        // CA-015.5, RNF-016: no output, parameter or secret reaches the mail.
        foreach (var marker in new[] { OutputMarker, ParameterMarker, SecretMarker })
        {
            Assert.DoesNotContain(marker, mail.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(marker, mail.Headers, StringComparison.Ordinal);
        }

        Assert.Contains("Auto-Submitted: auto-generated", mail.Headers, StringComparison.Ordinal);
        Assert.Equal(["rpa-mailer", "rpa-mailer"], server.Authenticated);
        Assert.Equal(("env", "smtp.notifications", "username_password", NotificationSender.CredentialPurpose), credentials.Released.Single());
        Assert.True(credentials.Value.All(b => b == 0), "the credential is zeroed after the pass");
        Assert.Equal(2L, Scalar("SELECT count(*) FROM notification_outbox WHERE status = 'sent' AND sent_at IS NOT NULL AND attempts = 1"));
        // Nothing before TLS but the greeting's EHLO and STARTTLS: no AUTH, MAIL or data in clear text (RNF-002).
        Assert.All(server.PlainCommands, c => Assert.Matches("^(EHLO .*|STARTTLS)$", c));
        Assert.Equal(0, await Sender(server).PassAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void CA_015_5_the_outbox_commits_with_the_final_state_and_a_rollback_queues_nothing()
    {
        var rolledBack = RunningRun("run-rolled-back");
        End(rolledBack, "failed", commit: false);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM notification_outbox"));
        Assert.Equal("running", Scalar($"SELECT state FROM runs WHERE id = '{rolledBack}'"));

        // An expired run notifies the rule of run_expired, and a user without an address gets nothing.
        Execute("INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, queue_seq, trigger_kind, triggered_by, parameters_hash, requested_at, store_path) VALUES ('run-expired', 'env', 'flow', 'flow-v1', 'queued', 99, 'manual', 't', 'sha256:00', 0, 'runs/x');");
        End("run-expired", "expired");
        Assert.Equal(0L, Scalar("SELECT count(*) FROM notification_outbox"));
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var outbox = new NotificationOutbox(new FakeRecipients(new Dictionary<string, string> { ["user-caio"] = "caio@example.test" }), clock);
            Assert.Equal(1, outbox.Enqueue(tx, new NotificationRequest(NotificationEvent.RunExpired, "flow", "run-expired", null)));
            // The scheduler's missed fire goes through the same interface (no rule for it here: nothing is queued).
            Assert.Equal(0, outbox.Enqueue(tx, new NotificationRequest(NotificationEvent.ScheduleMissed, "flow", null, "schedule")));
            Assert.Throws<ArgumentException>(() => outbox.Enqueue(tx, new NotificationRequest(NotificationEvent.ScheduleMissed, "flow", "run-expired", null)));
            tx.Commit();
        }

        Assert.Equal(["caio@example.test|run_expired"], Rows("SELECT recipient || '|' || event FROM notification_outbox"));
    }

    [Fact]
    public async Task CA_015_5_a_missed_schedule_fire_is_mailed_over_implicit_tls()
    {
        await using var server = new FakeSmtpServer(FakeSmtpServer.Mode.Implicit);
        settings.Value = Settings(server, MailTlsMode.Implicit);
        Execute("INSERT INTO notification_rules (id, flow_id, event, user_id) VALUES ('rule-4', 'flow', 'schedule_missed', 'user-ana');");
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            new NotificationOutbox(Recipients, clock).Enqueue(tx, new NotificationRequest(NotificationEvent.ScheduleMissed, "flow", null, "schedule"));
            tx.Commit();
        }

        Assert.Equal(1, await Sender(server).PassAsync(TestContext.Current.CancellationToken));
        var mail = Assert.Single(server.Mails);
        Assert.Contains("nightly close", mail.Body, StringComparison.Ordinal);
        Assert.Contains("billing_close", mail.Subject, StringComparison.Ordinal);
        Assert.Empty(server.PlainCommands);
    }

    [Fact]
    public async Task RF_015_a_mail_the_server_defers_is_retried_with_backoff_and_one_it_refuses_fails()
    {
        await using var server = new FakeSmtpServer(FakeSmtpServer.Mode.StartTls);
        settings.Value = Settings(server, MailTlsMode.StartTls);
        server.Defer.Add("ana@example.test");
        server.Refuse.Add("bia@example.test");
        End(RunningRun("run-retried"), "failed");
        var options = new NotificationSenderOptions { MaxAttempts = 3, FirstRetry = TimeSpan.FromSeconds(30) };

        Assert.Equal(0, await Sender(server, options: options).PassAsync(TestContext.Current.CancellationToken));
        Assert.Equal("failed", Scalar("SELECT status FROM notification_outbox WHERE recipient = 'bia@example.test'"));
        var start = clock.GetUtcNow().ToUnixTimeMilliseconds();
        Assert.Equal((start + 30_000, 1L), ((long)Scalar("SELECT next_attempt_at FROM notification_outbox WHERE recipient = 'ana@example.test'")!,
            (long)Scalar("SELECT attempts FROM notification_outbox WHERE recipient = 'ana@example.test'")!));

        // Not due yet: nothing is tried. Then the wait doubles, and the last attempt gives up.
        Assert.Equal(0, await Sender(server, options: options).PassAsync(TestContext.Current.CancellationToken));
        clock.Now = clock.Now.AddSeconds(30);
        await Sender(server, options: options).PassAsync(TestContext.Current.CancellationToken);
        Assert.Equal(clock.Now.ToUnixTimeMilliseconds() + 60_000, (long)Scalar("SELECT next_attempt_at FROM notification_outbox WHERE recipient = 'ana@example.test'")!);
        clock.Now = clock.Now.AddSeconds(60);
        await Sender(server, options: options).PassAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("failed", 3L), ((string)Scalar("SELECT status FROM notification_outbox WHERE recipient = 'ana@example.test'")!,
            (long)Scalar("SELECT attempts FROM notification_outbox WHERE recipient = 'ana@example.test'")!));

        // Once the server accepts again, a new failure is sent on the first pass; without settings, mails wait.
        server.Defer.Clear();
        End(RunningRun("run-later"), "failed");
        settings.Value = null;
        Assert.Equal(0, await Sender(server, options: options).PassAsync(TestContext.Current.CancellationToken));
        settings.Value = Settings(server, MailTlsMode.StartTls);
        Assert.Equal(1, await Sender(server, options: options).PassAsync(TestContext.Current.CancellationToken));
        Assert.Equal(new OutboxBacklog(0, 3, null), NotificationOutbox.Backlog(connection));
    }

    [Fact]
    public async Task RNF_002_a_server_without_starttls_gets_neither_the_credential_nor_the_mail()
    {
        await using var server = new FakeSmtpServer(FakeSmtpServer.Mode.PlainOnly, "rpa-mailer", SecretMarker);
        var credential = Encoding.UTF8.GetBytes($$"""{"username":"rpa-mailer","password":"{{SecretMarker}}"}""");
        var client = new SmtpMailClient(new SmtpClientOptions { ServerCertificateValidation = server.Pinned });
        var refused = await Assert.ThrowsAsync<MailTransportException>(() => client.SendAsync(Settings(server, MailTlsMode.StartTls, credential: true), credential,
            new OutgoingMail("ana@example.test", "s", "b"), TestContext.Current.CancellationToken));

        Assert.True(refused.Permanent);
        Assert.DoesNotContain(SecretMarker, refused.Message, StringComparison.Ordinal);
        Assert.Empty(server.Mails);
        Assert.All(server.PlainCommands, c => Assert.Matches("^(EHLO .*|QUIT)$", c));
    }

    [Fact]
    public async Task RNF_002_a_certificate_the_system_does_not_trust_is_refused()
    {
        await using var server = new FakeSmtpServer(FakeSmtpServer.Mode.Implicit);
        var client = new SmtpMailClient(new SmtpClientOptions { Timeout = TimeSpan.FromSeconds(10) });
        var refused = await Assert.ThrowsAsync<MailTransportException>(() => client.SendAsync(Settings(server, MailTlsMode.Implicit), ReadOnlyMemory<byte>.Empty,
            new OutgoingMail("ana@example.test", "s", "b"), TestContext.Current.CancellationToken));
        Assert.True(refused.Permanent);
        Assert.Empty(server.Mails);

        // An address that could inject a command or a header is refused before any connection.
        var pinned = new SmtpMailClient(new SmtpClientOptions { ServerCertificateValidation = server.Pinned });
        foreach (var bad in new[] { "ana@example.test\r\nRCPT TO:<x@example.test>", "Ana <ana@example.test>", "ana@example.test>" })
        {
            await Assert.ThrowsAsync<MailTransportException>(() => pinned.SendAsync(Settings(server, MailTlsMode.Implicit), ReadOnlyMemory<byte>.Empty,
                new OutgoingMail(bad, "s", "b"), TestContext.Current.CancellationToken));
        }

        Assert.Empty(server.Mails);
    }

    [Fact]
    public void CA_015_5_the_body_travels_in_base64_with_an_encoded_subject()
    {
        var settings = new MailSettings("localhost", 25, MailTlsMode.StartTls, "rpa@example.test", "https://rpa.example.test");
        var data = Encoding.ASCII.GetString(SmtpMailClient.Compose(settings, new OutgoingMail("ana@example.test", "Falha em ação\r\nBcc: x@example.test", ".\r\nline")));
        Assert.EndsWith("\r\n.\r\n", data, StringComparison.Ordinal);
        Assert.DoesNotContain("Bcc:", data, StringComparison.Ordinal);
        Assert.Single(data.Split("\r\n"), l => l == ".");
        Assert.Contains("Subject: =?UTF-8?B?", data, StringComparison.Ordinal);
    }

    private List<string> Rows(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private sealed class FixedSettings : IMailSettings
    {
        public MailSettings? Value { get; set; }

        public MailSettings? Current() => Value;
    }

    private sealed class FakeRecipients(Dictionary<string, string> addresses) : IMailRecipients
    {
        public IReadOnlyList<string> Addresses(DbTransaction transaction, IReadOnlyCollection<string> userIds) =>
            [.. userIds.Where(addresses.ContainsKey).Select(u => addresses[u]).Order(StringComparer.Ordinal)];
    }

    private sealed class FakeCredentials(string password) : IPlatformCredentials
    {
        public List<(string, string, string, string)> Released { get; } = [];

        public byte[] Value { get; private set; } = [];

        public DeliveredCredential? Release(string environmentId, string secretName, string kind, string purpose)
        {
            Released.Add((environmentId, secretName, kind, purpose));
            Value = Encoding.UTF8.GetBytes($$"""{"username":"rpa-mailer","password":"{{password}}"}""");
            return new DeliveredCredential(secretName, kind, Value);
        }
    }
}
