extern alias CoreHost;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Notifications;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Notifications;
using AutomatRpa.TestSupport;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Hosts.Tests;

/// <summary>Monitoring on the real core host (RF-015, RNF-006; API specification, sections 4.3 and 4.9): the
/// notification rules of a flow and the mail of a failed run over TLS (DEC-43, CA-015.5), the metrics in the
/// Prometheus text format that match the history (CA-015.6), the detailed health, and the schedule filter of the
/// history (CA-015.3). Values are obviously fake.</summary>
public sealed partial class RunRoutesTests
{
    private const string Marker = "Ana-param-marker-7";

    private void MonitoringMap(RouteGroupBuilder api)
    {
        var flows = PlatformDatabase.Open(core!.DatabasePath);
        var monitoring = PlatformDatabase.Open(core.DatabasePath);
        stop.Token.Register(() =>
        {
            flows.Dispose();
            monitoring.Dispose();
        });
        var runtime = core;
        FlowRoutes.Map(api, new FlowRouteServices(flows, () => runtime.Setup.Current(), TimeProvider.System, CultureInfo.GetCultureInfo("pt-BR")));
        MonitoringRoutes.Map(api, new MonitoringRouteServices(monitoring, () => runtime.Setup.Current(),
            new MailSettingsStore(monitoring, () => runtime.Setup.Current()?.Id, TimeProvider.System), "1.2.3-test", TimeProvider.System));
    }

    /// <summary>A flow whose first step echoes the name parameter (an output) and whose second step fails.</summary>
    private string FailingFlow(string key, string folder)
    {
        var text = $$$"""
            schema: automatrpa/flow/v1
            id: {{{key}}}
            params:
              name: { type: string, required: true }
              amount: { type: decimal, required: true }
            steps:
              - id: greet
                uses: test.echo@1.0.0
                with:
                  message: ${{ params.name }}
              - id: post_ledger
                uses: test.echo@1.0.0
                with:
                  message: boom
            """.ReplaceLineEndings("\n");
        var published = core!.PublishFlow(new FlowPublishRequest(environmentId, folder, key + ".flow.yaml", Encoding.UTF8.GetBytes(text), FlowOrigin.Cli, "tester"));
        Assert.True(published.IsPublished, string.Join("; ", published.Diagnostics.Select(d => d.Code)));
        Execute($"UPDATE flows SET active_version_id = '{published.VersionId}' WHERE id = '{published.FlowId}';");
        return published.FlowId!;
    }

    private void Mail(FakeSmtpServer server)
    {
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        var installation = core.Setup.Current()!.Id;
        new MailSettingsStore(connection, () => installation, TimeProvider.System)
            .Write(new MailSettings("localhost", server.Port, MailTlsMode.StartTls, "rpa@example.test", "https://rpa.example.test"), "test");
    }

    [Fact]
    public async Task CA_015_5_a_failed_run_of_a_flow_set_to_notify_mails_its_flow_run_step_and_link_over_tls_without_output_data()
    {
        await using var server = new FakeSmtpServer(FakeSmtpServer.Mode.StartTls);
        await Start(monitoring: true, smtp: new SmtpClientOptions { ServerCertificateValidation = server.Pinned });
        User("ops", "operator");
        User("reader", "reader");
        User("ops.b", "operator", "folder-b");
        Execute("UPDATE users SET email = 'ops@example.test' WHERE username = 'ops';");
        var opsId = Query("SELECT id FROM users WHERE username = 'ops';", r => r.GetString(0)).Single();
        var flowId = FailingFlow("billing_close", "folder-a");
        var ops = await Login("ops");

        // The rules of the flow (DEC-43): a user, never its address in the answer or the audit trail.
        var (status, body, _) = await Send(ops, HttpMethod.Put, $"flows/{flowId}/notifications", new { rules = new[] { new { @event = "run_failed", userId = opsId } } });
        Assert.True(status == HttpStatusCode.OK, body?.ToJsonString());
        var rule = body!["rules"]!.AsArray().Single()!;
        Assert.Equal(("run_failed", opsId, "ops", true), ((string)rule["event"]!, (string)rule["userId"]!, (string)rule["username"]!, (bool)rule["hasEmail"]!));
        Assert.DoesNotContain("ops@example.test", body.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(body.ToJsonString(), (await Send(ops, HttpMethod.Get, $"flows/{flowId}/notifications")).Body!.ToJsonString());
        var detail = Query("SELECT detail FROM audit_events WHERE action = 'flow.notifications.update';", r => r.GetString(0)).Single();
        Assert.Contains(opsId, detail, StringComparison.Ordinal);
        Assert.DoesNotContain("example.test", detail, StringComparison.Ordinal);

        // Groups wait for the directory (M7); unknown users and events are refused; folders and permissions hold.
        var group = await Send(ops, HttpMethod.Put, $"flows/{flowId}/notifications", new { rules = new[] { new { @event = "run_failed", groupSid = "S-1-5-21-1-2-3-1100" } } });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "notification.groups_not_supported"), (group.Status, (string?)group.Body!["code"]));
        foreach (var bad in new object[]
        {
            new { rules = new[] { new { @event = "run_failed", userId = Guid.CreateVersion7().ToString() } } },
            new { rules = new[] { new { @event = "run_succeeded", userId = opsId } } },
            new { rules = "all" },
        })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(ops, HttpMethod.Put, $"flows/{flowId}/notifications", bad)).Status);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(await Login("reader"), HttpMethod.Get, $"flows/{flowId}/notifications")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(await Login("ops.b"), HttpMethod.Get, $"flows/{flowId}/notifications")).Status);
        Assert.Equal((HttpStatusCode.Forbidden, "csrf.invalid"), ((await Send(ops, HttpMethod.Put, $"flows/{flowId}/notifications", new { rules = Array.Empty<object>() }, csrf: false)).Status, "csrf.invalid"));

        // A run that fails: the mail leaves through STARTTLS with the flow, the run, the failed step and the link.
        Mail(server);
        await StartAgent();
        var runId = await Trigger(ops, flowId, Marker);
        Assert.Equal("failed", await Eventually(() => State(runId), s => s is "succeeded" or "failed", 90));
        var mail = await server.WaitForMail(30);
        Assert.Equal(("rpa@example.test", "ops@example.test"), (mail.From, mail.To));
        Assert.Contains("billing_close", mail.Subject, StringComparison.Ordinal);
        Assert.Contains(runId, mail.Body, StringComparison.Ordinal);
        Assert.Contains("post_ledger", mail.Body, StringComparison.Ordinal);
        Assert.Contains($"https://rpa.example.test/runs/{runId}", mail.Body, StringComparison.Ordinal);
        // The greet step's output and the run's parameter are the marker: neither reaches the mail (CA-015.5, RNF-016).
        Assert.DoesNotContain(Marker, mail.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker, mail.Headers, StringComparison.Ordinal);
        Assert.All(server.PlainCommands, c => Assert.Matches("^(EHLO .*|STARTTLS)$", c));
        Assert.Equal("sent", await Eventually(() => Query($"SELECT status FROM notification_outbox WHERE run_id = '{runId}';", r => r.GetString(0)).Single(),
            s => s == "sent", 10));
    }

    [Fact]
    public async Task CA_015_6_the_exposed_metrics_match_the_history_numbers_for_the_same_period()
    {
        await Start(scheduling: TimeSpan.FromHours(1), monitoring: true);
        User("ops", "operator");
        User("ops.a", "operator", "folder-a");
        var flowA = Flow("flow_a", "folder-a");
        var flowB = Flow("flow_b", "folder-b");
        var ops = await Login("ops");
        await Trigger(ops, flowA, "A1");
        await Trigger(ops, flowB, "B1");
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var cut = Uri.EscapeDataString(DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        await Trigger(ops, flowA, "A2");
        var b2 = await Trigger(ops, flowB, "B2");
        await Trigger(ops, flowB, "B3");
        Assert.Equal(HttpStatusCode.Accepted, (await Send(ops, HttpMethod.Post, $"runs/{b2}/cancel")).Status);

        async Task<int> History(Person person, string query)
        {
            var count = 0;
            string? cursor = null;
            do
            {
                var page = (await Send(person, HttpMethod.Get, "runs" + query + (cursor is null ? string.Empty : "&cursor=" + cursor))).Body!;
                count += page["items"]!.AsArray().Count;
                cursor = page["page"]!["nextCursor"]?.GetValue<string>();
            }
            while (cursor is not null);
            return count;
        }

        foreach (var (person, period) in new[] { (ops, string.Empty), (ops, $"&requestedFrom={cut}"), (ops, $"&requestedTo={cut}"), (await Login("ops.a"), string.Empty) })
        {
            var (text, response) = await Metrics(person, "?x=1" + period);
            Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
            var samples = Samples(text, "automatrpa_runs");
            foreach (var state in new[] { "queued", "running", "succeeded", "failed", "cancelled", "expired" })
            {
                Assert.Equal(await History(person, $"?limit=2&state={state}{period}"), samples.Where(s => s.Labels.Contains($"state=\"{state}\"")).Sum(s => (int)s.Value));
                Assert.Equal(await History(person, $"?limit=2&state={state}&flow={flowA}{period}"),
                    samples.Where(s => s.Labels.Contains($"state=\"{state}\"") && s.Labels.Contains("flow=\"flow_a\"")).Sum(s => (int)s.Value));
            }

            Assert.Equal(await History(person, "?limit=2&state=queued"), (int)Samples(text, "automatrpa_queue_runs").Single().Value);
        }

        // A folder operator sees only its folder, and nothing of the agents or the outbox of the whole environment.
        var (folderText, _) = await Metrics(await Login("ops.a"), string.Empty);
        Assert.DoesNotContain("flow_b", folderText, StringComparison.Ordinal);
        Assert.Empty(Samples(folderText, "automatrpa_agents"));
        Assert.Empty(Samples(folderText, "automatrpa_notifications_pending"));
        var (allText, _) = await Metrics(ops, string.Empty);
        Assert.Equal(0, Samples(allText, "automatrpa_notifications_pending").Single().Value);
        Assert.Equal(3, Samples(allText, "automatrpa_agents").Count);
        Assert.Contains("# TYPE automatrpa_runs gauge", allText, StringComparison.Ordinal);
    }

    private static async Task<(string Text, HttpResponseMessage Response)> Metrics(Person person, string query)
    {
        var response = await person.Http.GetAsync("metrics" + query, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), response);
    }

    private static List<(string Labels, double Value)> Samples(string text, string name) =>
        [.. text.Split('\n').Where(l => l.StartsWith(name + "{", StringComparison.Ordinal) || l.StartsWith(name + " ", StringComparison.Ordinal))
            .Select(l => (l[..l.LastIndexOf(' ')], double.Parse(l[(l.LastIndexOf(' ') + 1)..], CultureInfo.InvariantCulture)))];

    [Fact]
    public async Task RNF_006_the_health_reports_the_core_the_database_the_agents_and_the_mail_backlog_to_metrics_readers_only()
    {
        await Start(monitoring: true);
        User("ops", "operator");
        User("reader", "reader");
        var ops = await Login("ops");
        var reader = await Login("reader");

        var (status, health, _) = await Send(ops, HttpMethod.Get, "health");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("degraded", "up", "up", "1.2.3-test"), ((string)health!["status"]!, (string)health["database"]!["status"]!, (string)health["core"]!["status"]!,
            (string)health["version"]!));
        var environment = health["environments"]!.AsArray().Single()!;
        Assert.Equal(("degraded", 0L), ((string)environment["status"]!, (long)environment["agents"]!["connected"]!));
        Assert.Equal((false, 0L, "up"), ((bool)health["notifications"]!["mailConfigured"]!, (long)health["notifications"]!["pending"]!,
            (string)health["notifications"]!["status"]!));

        // metrics.read: the Reader has neither the health nor the metrics; bad parameters are refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, HttpMethod.Get, "health")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, HttpMethod.Get, "metrics")).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(ops, HttpMethod.Get, "metrics?environment=nope")).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(ops, HttpMethod.Get, "metrics?requestedFrom=yesterday")).Status);

        // With an agent connected the environment is up, and the slots appear in the metrics.
        await StartAgent();
        var up = await Eventually(async () => (string)(await Send(ops, HttpMethod.Get, "health")).Body!["status"]!, s => s == "up", 30);
        Assert.Equal("up", up);
        var (text, _) = await Metrics(ops, string.Empty);
        Assert.Equal(2, Samples(text, "automatrpa_slots_available").Single().Value);
        Assert.Equal(1, Samples(text, "automatrpa_agents").Single(s => s.Labels.Contains("status=\"connected\"", StringComparison.Ordinal)).Value);
    }

    private static async Task<T> Eventually<T>(Func<Task<T>> read, Func<T, bool> done, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var value = await read();
            if (done(value) || DateTime.UtcNow > deadline)
            {
                return value;
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task CA_015_3_the_schedule_filter_of_the_history_returns_only_the_runs_of_that_schedule()
    {
        await Start(scheduling: TimeSpan.FromHours(1));
        User("ops", "operator");
        var flowA = Flow("flow_a", "folder-a");
        var ops = await Login("ops");
        var fired = await Trigger(ops, flowA, "A1");
        await Trigger(ops, flowA, "A2");
        Execute($"""
            INSERT INTO schedules (id, environment_id, flow_id, name, recurrence, time_zone, created_by, created_at, updated_at)
              VALUES ('schedule-1', @e, '{flowA}', 'nightly', '{"{}"}', 'America/Sao_Paulo', 't', 0, 0);
            UPDATE runs SET schedule_id = 'schedule-1' WHERE id = '{fired}';
            """);

        var items = (await Send(ops, HttpMethod.Get, "runs?schedule=schedule-1")).Body!["items"]!.AsArray();
        Assert.Equal([fired], items.Select(r => (string)r!["id"]!));
        Assert.Equal("schedule-1", (string?)items[0]!["scheduleId"]);
        Assert.Empty((await Send(ops, HttpMethod.Get, "runs?schedule=schedule-2")).Body!["items"]!.AsArray());
    }

    [Fact]
    public async Task CA_017_1_every_metrics_and_health_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start(scheduling: TimeSpan.FromHours(1));
        // GET /health/live belongs to the API itself (PublicApi), with no authentication (RNF-002, Q-AP.8).
        var specified = Operations().Where(o => o.Tags.Contains("Health") && o.Path != "/health/live")
            .ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        var app = WebApplication.CreateSlimBuilder().Build();
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        MonitoringRoutes.Map(app.MapGroup(string.Empty), new MonitoringRouteServices(connection, core.Setup.Current, null, "1.2.3-test", TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}").Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), MonitoringRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("mail.example.test", 587, "rpa@example.test", "https://rpa.example.test", null, null, null)]
    [InlineData("mail.example.test", 0, "rpa@example.test", "https://rpa.example.test", null, null, "port")]
    [InlineData("mail example", 587, "rpa@example.test", "https://rpa.example.test", null, null, "host")]
    [InlineData("mail.example.test", 587, "RPA <rpa@example.test>", "https://rpa.example.test", null, null, "sender")]
    [InlineData("mail.example.test", 587, "rpa@example.test", "http://rpa.example.test", null, null, "runLinkBase")]
    [InlineData("mail.example.test", 587, "rpa@example.test", "https://rpa.example.test", "env", null, "a credential")]
    [InlineData("mail.example.test", 465, "rpa@example.test", "https://rpa.example.test", "env", "smtp.notifications", null)]
    public void RNF_002_mail_settings_name_a_vault_secret_and_an_https_link_and_hold_no_password(
        string host, int port, string sender, string link, string? environment, string? secret, string? problem)
    {
        var settings = new MailSettings(host, port, MailTlsMode.StartTls, sender, link, environment, secret);
        var found = MailSettingsStore.Problem(settings);
        if (problem is null)
        {
            Assert.Null(found);
            var stored = MailSettingsStore.Json(settings).ToJsonString();
            Assert.DoesNotContain("password", stored, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.StartsWith(problem, found, StringComparison.Ordinal);
        }
    }
}
