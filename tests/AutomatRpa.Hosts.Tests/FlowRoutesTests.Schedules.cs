extern alias CoreHost;

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The schedule routes (RF-007, RF-020, DEC-32; API specification, section 4.5) on the product's host:
/// the lifecycle with its audit records, the next fire shown (CA-007.2), pause (CA-007.6), the permissions, the
/// rule and the parameters checked against the flow's active version (CA-010.1), and the specification of the
/// routes (CA-017.1).</summary>
public sealed partial class FlowRoutesTests
{
    private static readonly object Daily = new { daily = new { at = new[] { "03:00" } } };

    /// <summary>A flow of development with a required parameter, published and made active outside the routes under test.</summary>
    private string ScheduledFlow(string folder, string key, bool active = true)
    {
        var content = $"""
            schema: automatrpa/flow/v1
            id: {key}
            params:
              region: {"{"} type: string, required: true {"}"}
            steps:
              - id: call
                uses: http.request@1.0.0
                with: {"{"} url: https://x.example {"}"}
            """.ReplaceLineEndings("\n");
        var published = core!.PublishFlow(new FlowPublishRequest(development, folder, key + ".flow.yaml", Encoding.UTF8.GetBytes(content), FlowOrigin.Cli, "tester"));
        Assert.True(published.IsPublished);
        if (active)
        {
            Sql("UPDATE flows SET active_version_id = @version WHERE id = @flow;", ("@version", published.VersionId!), ("@flow", published.FlowId!));
        }

        return published.FlowId!;
    }

    private static object NewSchedule(string flowId, object? recurrence = null, object? parameters = null, string zone = "UTC") => new
    {
        flowId,
        name = "nightly import",
        recurrence = recurrence ?? Daily,
        timeZone = zone,
        parameters = parameters ?? new { region = "south" },
        missedFireToleranceMs = 600000,
    };

    [Fact]
    public async Task RF_007_a_schedule_is_created_changed_paused_resumed_and_deleted_with_an_audit_record_for_each()
    {
        await Start();
        var flowId = ScheduledFlow(folderA, "scheduled");
        var operatorCaller = await As("operator");

        var created = await Send(operatorCaller, HttpMethod.Post, "schedules", NewSchedule(flowId));
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = (string)created.Body!["id"]!;
        Assert.Equal(("\"1\"", "active", "development", "scheduled"),
            (created.Response.Headers.ETag?.Tag, (string?)created.Body["status"], (string?)created.Body["environment"], (string?)created.Body["flowKey"]));
        Assert.EndsWith($"/schedules/{id}", created.Response.Headers.Location!.ToString(), StringComparison.Ordinal);

        // CA-007.2: the next fire shown is the rule's next time, the same as the preview of the rule.
        var preview = await Send(operatorCaller, HttpMethod.Post, "schedules/preview?environment=development", new { recurrence = Daily, timeZone = "UTC", count = 3 });
        Assert.Equal(HttpStatusCode.OK, preview.Status);
        Assert.Equal(3, preview.Body!["fires"]!.AsArray().Count);
        Assert.Equal((string?)preview.Body["fires"]![0]!["at"], (string?)created.Body["nextFireAt"]);
        Assert.EndsWith("T03:00:00.000Z", (string)created.Body["nextFireAt"]!, StringComparison.Ordinal);
        Assert.EndsWith("T03:00:00+00:00", (string)created.Body["nextFireLocal"]!, StringComparison.Ordinal);

        var listed = await Send(await As("reader"), HttpMethod.Get, "schedules?environment=development");
        Assert.Equal([id], listed.Body!["items"]!.AsArray().Select(s => (string)s!["id"]!));
        Assert.Empty((await Send(await As("reader"), HttpMethod.Get, "schedules?environment=production")).Body!["items"]!.AsArray());
        Assert.Equal(HttpStatusCode.OK, (await Send(await As("reader"), HttpMethod.Get, $"schedules/{id}")).Status);

        // A change with a stale version is refused; the current one replaces the rule and computes the next fire again.
        var changed = NewSchedule(flowId, new { cron = "30 4 * * *" }, zone: "America/Sao_Paulo");
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(operatorCaller, HttpMethod.Put, $"schedules/{id}", changed, ifMatch: "\"7\"")).Status);
        var replaced = await Send(operatorCaller, HttpMethod.Put, $"schedules/{id}", changed, ifMatch: "\"1\"");
        Assert.Equal((HttpStatusCode.OK, 2L), (replaced.Status, (long)replaced.Body!["version"]!));
        Assert.EndsWith("T07:30:00.000Z", (string)replaced.Body["nextFireAt"]!, StringComparison.Ordinal);
        Assert.EndsWith("T04:30:00-03:00", (string)replaced.Body["nextFireLocal"]!, StringComparison.Ordinal);

        // CA-007.6: a paused schedule shows it and has no next fire; pausing again changes nothing.
        var paused = await Send(operatorCaller, HttpMethod.Post, $"schedules/{id}/pause");
        Assert.Equal(("paused", (string?)null, 3L), ((string?)paused.Body!["status"], (string?)paused.Body["nextFireAt"], (long)paused.Body["version"]!));
        Assert.Equal(3L, (long)(await Send(operatorCaller, HttpMethod.Post, $"schedules/{id}/pause")).Body!["version"]!);
        using (var connection = PlatformDatabase.Open(core!.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT status || ':' || coalesce(next_fire_at, 'null') FROM schedules WHERE id = @id;";
            command.Parameters.AddWithValue("@id", id);
            Assert.Equal("paused:null", (string)command.ExecuteScalar()!);
        }

        var resumed = await Send(operatorCaller, HttpMethod.Post, $"schedules/{id}/resume");
        Assert.Equal(("active", (string?)replaced.Body["nextFireAt"]), ((string?)resumed.Body!["status"], (string?)resumed.Body["nextFireAt"]));

        var fires = await Send(await As("reader"), HttpMethod.Get, $"schedules/{id}/fires");
        Assert.Equal(HttpStatusCode.OK, fires.Status);
        Assert.Empty(fires.Body!["items"]!.AsArray());

        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(operatorCaller, HttpMethod.Delete, $"schedules/{id}", ifMatch: "\"1\"")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(operatorCaller, HttpMethod.Delete, $"schedules/{id}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(operatorCaller, HttpMethod.Get, $"schedules/{id}")).Status);

        // RF-007, RF-020: each change is audited once, with the caller and the schedule.
        Assert.Equal(
            [("schedule.create", "allowed", "operator", id), ("schedule.update", "allowed", "operator", id), ("schedule.pause", "allowed", "operator", id),
             ("schedule.resume", "allowed", "operator", id), ("schedule.delete", "allowed", "operator", id)],
            Audit("schedule.").Select(a => (a.Action, a.Result, a.Actor, a.Target)));
        Assert.DoesNotContain(AuditDetails("schedule."), d => d.Contains("south", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CA_019_1_only_the_operator_manages_schedules_and_a_folder_outside_the_grants_answers_404()
    {
        await Start();
        var flowId = ScheduledFlow(folderA, "guarded");
        var id = (string)(await Send(await As("operator"), HttpMethod.Post, "schedules", NewSchedule(flowId))).Body!["id"]!;
        AddUser("only.b", ("operator", development, folderB));

        foreach (var role in new[] { "administrator", "developer", "approver", "reader", "auditor" })
        {
            var caller = await As(role);
            // history.view: every role reads; schedule.manage: the Operator only (RF-019; API specification, section 3.1).
            Assert.Equal(HttpStatusCode.OK, (await Send(caller, HttpMethod.Get, $"schedules/{id}")).Status);
            Assert.Equal(HttpStatusCode.OK, (await Send(caller, HttpMethod.Get, $"schedules/{id}/fires")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Post, "schedules", NewSchedule(flowId))).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Put, $"schedules/{id}", NewSchedule(flowId))).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Post, $"schedules/{id}/pause")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Delete, $"schedules/{id}")).Status);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await Send(caller, HttpMethod.Post, "schedules/preview?environment=development", new { recurrence = Daily, timeZone = "UTC" })).Status);
        }

        // Five refusals for each of the five roles, each audited as authorization.denied.
        Assert.Equal(25, Audit("authorization.denied").Count(a => a.Result == "denied"));

        // A schedule of a folder the caller has no grant in does not exist for it (CA-019.7).
        var outside = await As("only.b");
        Assert.Equal(HttpStatusCode.NotFound, (await Send(outside, HttpMethod.Get, $"schedules/{id}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(outside, HttpMethod.Post, $"schedules/{id}/pause")).Status);
        Assert.Empty((await Send(outside, HttpMethod.Get, "schedules?environment=development")).Body!["items"]!.AsArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(await As("operator"), HttpMethod.Post, "schedules", NewSchedule(flowId), csrf: false)).Status);
        Assert.Equal(["schedule.create"], Audit("schedule.").Select(a => a.Action));
    }

    [Fact]
    public async Task CA_016_2_a_reader_that_forces_an_action_the_interface_hides_is_refused_by_the_api_and_audited()
    {
        await Start();
        var flowId = ScheduledFlow(folderA, "hidden");
        var id = (string)(await Send(await As("operator"), HttpMethod.Post, "schedules", NewSchedule(flowId))).Body!["id"]!;
        var reader = await As("reader");

        // The operation screens hide these actions from a Reader (RF-016); calling them directly changes nothing.
        var forced = new (HttpMethod Method, string Path, object? Body)[]
        {
            (HttpMethod.Post, "schedules", NewSchedule(flowId)),
            (HttpMethod.Post, $"schedules/{id}/pause", null),
            (HttpMethod.Delete, $"schedules/{id}", null),
            (HttpMethod.Post, "calendars?environment=development", new { name = "forced" }),
            (HttpMethod.Put, $"flows/{flowId}/notifications", new { rules = Array.Empty<object>() }),
            (HttpMethod.Put, "settings/notifications/mail", new { host = "smtp.fake.example", port = 465, tls = "implicit", sender = "a@fake.example", runLinkBase = "https://x.example" }),
        };
        foreach (var (method, path, body) in forced)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, method, path, body)).Status);
        }

        Assert.Equal(forced.Length, Audit("authorization.denied").Count(a => a.Result == "denied" && a.Actor == "reader"));
        Assert.Equal("active", (string?)(await Send(reader, HttpMethod.Get, $"schedules/{id}")).Body!["status"]);
        Assert.Equal(["schedule.create"], Audit("schedule.").Select(a => a.Action));
        Assert.Empty(Audit("calendar."));
        Assert.Empty(Audit("settings."));
    }

    [Fact]
    public async Task CA_010_1_a_schedule_is_refused_when_its_rule_zone_calendar_or_parameters_do_not_fit()
    {
        await Start();
        var flowId = ScheduledFlow(folderA, "checked");
        var inactive = ScheduledFlow(folderA, "inactive", active: false);
        var caller = await As("operator");

        async Task<(HttpStatusCode Status, string? Code, string? Path)> Post(object body)
        {
            var reply = await Send(caller, HttpMethod.Post, "schedules", body);
            return (reply.Status, (string?)reply.Body?["code"], (string?)reply.Body?["errors"]?[0]?["path"]);
        }

        // The parameters fit the active version as POST /runs checks them (CA-010.1).
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "params.invalid", "parameters.region"), await Post(NewSchedule(flowId, parameters: new { })));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "params.invalid", "parameters.other"), await Post(NewSchedule(flowId, parameters: new { region = "x", other = 1 })));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "params.invalid", "parameters.region"), await Post(NewSchedule(flowId, parameters: new { region = 5 })));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(NewSchedule(inactive))).Status);

        // The rule: the published schema first, then what a schema cannot say, with the location in the rule.
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "schedule.recurrence_invalid", "recurrence/daily/at/0"),
            await Post(NewSchedule(flowId, JsonNode.Parse("""{"daily":{"at":["25:00"]}}"""))));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "schedule.recurrence_invalid", "recurrence/daily/every"),
            await Post(NewSchedule(flowId, new { daily = new { every = new { minutes = 15, from = "18:00", to = "08:00" } } })));
        Assert.Equal("schedule.recurrence_invalid", (await Post(NewSchedule(flowId, new { cron = "61 * * * *" }))).Code);
        Assert.Equal("schedule.recurrence_invalid", (await Post(NewSchedule(flowId, new { hourly = true }))).Code);

        // The zone, the calendar (none is available to this host yet) and the rule's future.
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), ((await Post(NewSchedule(flowId, zone: "Mars/Olympus"))).Status, (await Post(NewSchedule(flowId, zone: "Mars/Olympus"))).Code));
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await Post(new { flowId, name = "n", recurrence = Daily, timeZone = "UTC", parameters = new { region = "x" }, calendarId = Guid.CreateVersion7().ToString() })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(NewSchedule(flowId, JsonNode.Parse("""{"monthly":{"businessDays":[5],"at":["06:00"]}}""")))).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await Post(new { flowId, name = "n", recurrence = Daily, timeZone = "UTC", parameters = new { region = "x" }, nonBusinessDayPolicy = "next" })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(NewSchedule(flowId, new { once = "2020-01-01T09:00" }))).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(new { flowId, name = "", recurrence = Daily, timeZone = "UTC", parameters = new { region = "x" } })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(new { flowId, name = "n", recurrence = Daily, timeZone = "UTC", parameters = new { region = "x" }, missedFireToleranceMs = -1 })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(new { flowId, name = "n", recurrence = Daily, timeZone = "UTC", parameters = new { region = "x" }, color = "red" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(NewSchedule(Guid.CreateVersion7().ToString()))).Status);

        // A paused schedule may be created, and has no next fire.
        var paused = await Send(caller, HttpMethod.Post, "schedules", new { flowId, name = "later", recurrence = Daily, timeZone = "UTC", parameters = new { region = "x" }, status = "paused" });
        Assert.Equal((HttpStatusCode.Created, "paused", (string?)null), (paused.Status, (string?)paused.Body!["status"], (string?)paused.Body["nextFireAt"]));

        // A change cannot move a schedule to another flow; the preview names its environment in mixed mode.
        var other = ScheduledFlow(folderA, "other_flow");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(caller, HttpMethod.Put, $"schedules/{(string)paused.Body["id"]!}", NewSchedule(other))).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(caller, HttpMethod.Post, "schedules/preview", new { recurrence = Daily, timeZone = "UTC" })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await Send(caller, HttpMethod.Post, "schedules/preview?environment=development", new { recurrence = Daily, timeZone = "UTC", count = 51 })).Status);
        Assert.Equal(["schedule.create"], Audit("schedule.").Select(a => a.Action));
    }

    [Fact]
    public async Task CA_007_2_the_core_fires_a_due_schedule_in_its_maintenance_loop_with_the_active_version_and_the_parameters()
    {
        await Start();
        var flowId = ScheduledFlow(folderA, "fired");
        var caller = await As("operator");
        var created = await Send(caller, HttpMethod.Post, "schedules", NewSchedule(flowId, JsonNode.Parse("""{"cron":"* * * * *"}""")));
        var id = (string)created.Body!["id"]!;

        // Bring the next fire to the current minute, as if the schedule had been saved a minute earlier: the core's
        // loop (every 250 ms) fires it with the host's own run request.
        var minute = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 60000 * 60000;
        Sql("UPDATE schedules SET next_fire_at = @due, updated_at = @before WHERE id = @id;", ("@due", minute), ("@before", minute - 1), ("@id", id));
        JsonArray fires = [];
        for (var i = 0; i < 100 && fires.Count == 0; i++)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            fires = (await Send(caller, HttpMethod.Get, $"schedules/{id}/fires")).Body!["items"]!.AsArray();
        }

        var fire = fires.First(f => (string?)f!["outcome"] == "run_created")!;
        var run = await Send(caller, HttpMethod.Get, $"runs/{(string)fire["runId"]!}");
        Assert.Equal(("schedule", id, flowId), ((string?)run.Body!["triggerKind"], (string?)run.Body["scheduleId"], (string?)run.Body["flow"]!["id"]));
        var after = await Send(caller, HttpMethod.Get, $"schedules/{id}");
        Assert.True(DateTimeOffset.Parse((string)after.Body!["nextFireAt"]!, System.Globalization.CultureInfo.InvariantCulture) > DateTimeOffset.FromUnixTimeMilliseconds(minute));
    }

    [Fact]
    public async Task CA_022_1_a_schedule_on_business_days_uses_a_calendar_of_its_environment()
    {
        await Start();
        var flowId = ScheduledFlow(folderA, "business");
        var admin = await As("administrator");
        var holidays = Enumerable.Range(0, 60).Select(d => DateTime.UtcNow.Date.AddDays(d)).Where(d => d.Day <= 3)
            .Select(d => new { date = d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), name = "fake holiday" }).ToArray();
        var calendar = (string)(await Send(admin, HttpMethod.Post, "calendars?environment=development", new { name = "fake-br", businessDays = Weekdays, holidays })).Body!["id"]!;
        var elsewhere = (string)(await Send(admin, HttpMethod.Post, "calendars?environment=production", new { name = "fake-p", businessDays = Weekdays })).Body!["id"]!;
        var caller = await As("operator");
        var rule = JsonNode.Parse("""{"monthly":{"businessDays":[1],"at":["06:00"]}}""");

        var created = await Send(caller, HttpMethod.Post, "schedules", new
        {
            flowId,
            name = "first business day",
            recurrence = rule,
            timeZone = "America/Sao_Paulo",
            parameters = new { region = "x" },
            calendarId = calendar,
        });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Equal((calendar, (string?)null), ((string?)created.Body!["calendarId"], (string?)created.Body["nonBusinessDayPolicy"]));

        // The first business day of a month: a weekday after the holidays of the 1st to the 3rd.
        var next = DateTimeOffset.Parse((string)created.Body["nextFireLocal"]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(next.Day > 3 && next.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday), next.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(Enumerable.Range(4, next.Day - 4).Select(d => new DateTime(next.Year, next.Month, d)).All(d => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday));
        var preview = await Send(caller, HttpMethod.Post, "schedules/preview?environment=development", new { recurrence = rule, timeZone = "America/Sao_Paulo", calendarId = calendar, count = 1 });
        Assert.Equal((string?)created.Body["nextFireAt"], (string?)preview.Body!["fires"]![0]!["at"]);

        // A calendar of another environment is refused; a calendar in use cannot be deleted (calendar.in_use).
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(caller, HttpMethod.Post, "schedules", new
        {
            flowId,
            name = "n",
            recurrence = rule,
            timeZone = "UTC",
            parameters = new { region = "x" },
            calendarId = elsewhere,
        })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(caller, HttpMethod.Post, "schedules", new
        {
            flowId,
            name = "n",
            recurrence = rule,
            timeZone = "UTC",
            parameters = new { region = "x" },
            calendarId = calendar,
            nonBusinessDayPolicy = "next",
        })).Status);
        Assert.Equal("calendar.in_use", (string?)(await Send(admin, HttpMethod.Delete, $"calendars/{calendar}")).Body!["code"]);
    }

    [Fact]
    public async Task CA_017_1_every_schedule_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start();
        var specified = RunRoutesTests.Operations().Where(o => o.Tags.Contains("Schedules"))
            .ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        var app = WebApplication.CreateSlimBuilder().Build();
        ScheduleRoutes.Map(app.MapGroup(string.Empty), new ScheduleRouteServices(PlatformDatabase.Open(core!.DatabasePath), core.Setup.Current, TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}")
            .Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), ScheduleRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
    }
}
