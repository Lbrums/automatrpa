extern alias CoreHost;

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The business calendars of an environment and their holidays (RF-022; API specification, section 4.2),
/// on the same installation as the flow routes.</summary>
public sealed partial class FlowRoutesTests
{
    private static readonly string[] Weekdays = ["monday", "tuesday", "wednesday", "thursday", "friday"];
    private static readonly string[] MondayAndSaturday = ["monday", "saturday"];

    private static async Task<Reply> SendFile(Caller caller, string path, string content, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(content, Encoding.UTF8, "text/csv") };
        request.Headers.Add(PublicApi.CsrfHeader, caller.Csrf);
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        var response = await caller.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, text.TrimStart().StartsWith('{') ? JsonNode.Parse(text)!.AsObject() : null, text, response);
    }

    [Fact]
    public async Task RF_022_calendars_are_written_by_the_administrator_read_with_schedule_manage_and_audited()
    {
        await Start();
        var admin = await As("administrator");
        var created = await Send(admin, HttpMethod.Post, "calendars?environment=development", new
        {
            name = "br-national",
            businessDays = Weekdays,
            holidays = new[] { new { date = "2026-12-25", name = "Natal" } },
        });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = (string)created.Body!["id"]!;
        Assert.Equal(("\"1\"", "development", 1, $"/api/v1/calendars/{id}"),
            (created.Response.Headers.ETag?.Tag, (string?)created.Body["environment"], (int)created.Body["holidayCount"]!, created.Response.Headers.Location?.ToString()));

        foreach (var role in LocalUsers.Roles.Where(r => r != "administrator"))
        {
            var caller = await As(role);
            // schedule.manage reads calendars (API specification, section 3.2): the Operator only.
            var reads = role == "operator" ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
            Assert.Equal(reads, (await Send(caller, HttpMethod.Get, "calendars?environment=development")).Status);
            Assert.Equal(reads, (await Send(caller, HttpMethod.Get, $"calendars/{id}")).Status);
            Assert.Equal(reads, (await Send(caller, HttpMethod.Get, $"calendars/{id}/holidays")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Post, "calendars?environment=development", new { name = "x" })).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Put, $"calendars/{id}", new { name = "x" })).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Delete, $"calendars/{id}")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Put, $"calendars/{id}/holidays", new { items = Array.Empty<object>() })).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFile(caller, $"calendars/{id}/holidays/import", "2027-01-01;Ano novo\n")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Post, $"calendars/{id}/seed", new { fromYear = 2026, toYear = 2026 })).Status);
        }

        // Six writes refused to each of the five other roles, and three reads to the four without schedule.manage.
        Assert.Equal(5 * 6 + 4 * 3, Audit("authorization.denied").Count(a => a.Result == "denied"));

        // The details carry the holidays; the list does not.
        var read = await Send(admin, HttpMethod.Get, $"calendars/{id}");
        Assert.Equal(("\"1\"", "Natal"), (read.Response.Headers.ETag?.Tag, (string?)read.Body!["holidays"]![0]!["name"]));
        var listed = await Send(admin, HttpMethod.Get, "calendars?environment=development");
        Assert.Equal(("br-national", (JsonNode?)null), ((string?)listed.Body!["items"]![0]!["name"], listed.Body["items"]![0]!["holidays"]));
        Assert.Empty((await Send(admin, HttpMethod.Get, "calendars?environment=production")).Body!["items"]!.AsArray());

        // Rename and the business days, with the version.
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(admin, HttpMethod.Put, $"calendars/{id}", new { name = "b3" }, ifMatch: "\"7\"")).Status);
        var updated = await Send(admin, HttpMethod.Put, $"calendars/{id}", new { name = "b3", businessDays = MondayAndSaturday }, ifMatch: "\"1\"");
        Assert.Equal((HttpStatusCode.OK, "\"2\"", "monday,saturday"),
            (updated.Status, updated.Response.Headers.ETag?.Tag, string.Join(",", updated.Body!["businessDays"]!.AsArray().Select(d => (string)d!))));

        // Replace the holidays: the list becomes the calendar's.
        var replaced = await Send(admin, HttpMethod.Put, $"calendars/{id}/holidays", new
        {
            items = new[] { new { date = "2027-01-01", name = "Ano novo" }, new { date = "2026-12-25", name = "Natal (B3)" } },
        }, ifMatch: "\"2\"");
        Assert.Equal((HttpStatusCode.OK, 3L, "2026-12-25"), (replaced.Status, (long)replaced.Body!["version"]!, (string?)replaced.Body["items"]![0]!["date"]));

        // Import a file: the file's names win for the dates the calendar has.
        var imported = await SendFile(admin, $"calendars/{id}/holidays/import", "2026-12-25;Natal\r\n2027-02-09;Carnaval\r\n", ifMatch: "\"3\"");
        Assert.Equal((HttpStatusCode.OK, 1, 1, 0, 4L), (imported.Status, (int)imported.Body!["added"]!, (int)imported.Body["updated"]!, (int)imported.Body["kept"]!,
            (long)imported.Body["calendar"]!["version"]!));

        // The national seed adds the dates the calendar lacks and keeps the others (CA-022.3 covers the dates).
        var seeded = await Send(admin, HttpMethod.Post, $"calendars/{id}/seed", new { fromYear = 2026, toYear = 2027, optionalDaysOff = true });
        Assert.Equal(HttpStatusCode.OK, seeded.Status);
        Assert.Equal((2 * 13 - 3, 0, 3), ((int)seeded.Body!["added"]!, (int)seeded.Body["updated"]!, (int)seeded.Body["kept"]!));
        Assert.Equal("Carnaval", (string?)seeded.Body["calendar"]!["holidays"]!.AsArray().Single(h => (string?)h!["date"] == "2027-02-09")!["name"]);
        using (var connection = PlatformDatabase.Open(core!.DatabasePath))
        {
            var calendar = new Calendars(connection, TimeProvider.System).Find(development, "b3")!;
            Assert.Equal((5L, 2 * 13), (calendar.Version, calendar.Holidays.Count));
            Assert.False(calendar.IsBusinessDay(new DateOnly(2026, 4, 3)));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, $"calendars/{id}", ifMatch: "\"5\"")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Get, $"calendars/{id}")).Status);

        // Every change is audited with the caller, the calendar and the counts, never the list (RF-020).
        Assert.Equal(
            [
                ("calendar.create", "allowed", "administrator", id), ("calendar.update", "allowed", "administrator", id),
                ("calendar.holidays.replace", "allowed", "administrator", id), ("calendar.holidays.import", "allowed", "administrator", id),
                ("calendar.seed", "allowed", "administrator", id), ("calendar.delete", "allowed", "administrator", id),
            ],
            Audit("calendar.").Select(a => (a.Action, a.Result, a.Actor, a.Target!)));
        var details = AuditDetails("calendar.");
        Assert.Contains("\"previousName\":\"br-national\"", details[1], StringComparison.Ordinal);
        Assert.Contains("\"added\":1,\"updated\":1,\"removed\":0,\"kept\":0", details[3], StringComparison.Ordinal);
        Assert.Contains("\"fromYear\":2026,\"toYear\":2027,\"optionalDaysOff\":true", details[4], StringComparison.Ordinal);
        Assert.DoesNotContain(details, d => d.Contains("Carnaval", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RF_022_calendar_names_holidays_files_and_seeds_are_validated()
    {
        await Start();
        var admin = await As("administrator");
        var id = (string)(await Send(admin, HttpMethod.Post, "calendars?environment=development", new { name = "b3" })).Body!["id"]!;

        Assert.Equal(HttpStatusCode.Conflict, (await Send(admin, HttpMethod.Post, "calendars?environment=development", new { name = "b3" })).Status);
        Assert.Equal(HttpStatusCode.Created, (await Send(admin, HttpMethod.Post, "calendars?environment=production", new { name = "b3" })).Status);
        var other = (string)(await Send(admin, HttpMethod.Post, "calendars?environment=development", new { name = "other" })).Body!["id"]!;
        Assert.Equal(HttpStatusCode.Conflict, (await Send(admin, HttpMethod.Put, $"calendars/{other}", new { name = "b3" })).Status);

        foreach (var bad in new object[]
        {
            new { name = "B3" }, new { name = "" }, new { other = 1 }, new { name = "x", businessDays = "monday" },
            new { name = "x", businessDays = new[] { "monday", "monday" } }, new { name = "x", businessDays = new[] { "funday" } },
            new { name = "x", holidays = new[] { new { date = "2026-02-30", name = "x" } } },
            new { name = "x", holidays = new[] { new { date = "2026-12-25", name = "a" }, new { date = "2026-12-25", name = "b" } } },
            new { name = "x", holidays = new[] { 1 } },
        })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Post, "calendars?environment=development", bad)).Status);
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Put, $"calendars/{id}/holidays", new { other = 1 })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await Send(admin, HttpMethod.Put, $"calendars/{id}/holidays", new { items = new[] { new { date = "2026-12-25", name = "" } } })).Status);
        var file = await SendFile(admin, $"calendars/{id}/holidays/import", "2026-12-25;Natal\n2026-12-31\n");
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "line 2: a holiday is written YYYY-MM-DD;name"), (file.Status, (string?)file.Body!["detail"]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendFile(admin, $"calendars/{id}/holidays/import", new string('x', CalendarRules.MaxImportBytes + 1))).Status);
        foreach (var bad in new object[]
        {
            new { fromYear = 2001, toYear = 2002 }, new { fromYear = 2027, toYear = 2026 }, new { fromYear = 2100, toYear = 2150 },
            new { fromYear = 2026 }, new { fromYear = 2026, toYear = 2026, optionalDaysOff = "yes" },
        })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Post, $"calendars/{id}/seed", bad)).Status);
        }

        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(admin, HttpMethod.Post, $"calendars/{id}/seed", new { fromYear = 2026, toYear = 2026 }, ifMatch: "x")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Get, "calendars/00000000-0000-0000-0000-000000000000")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Put, "calendars/missing/holidays", new { items = Array.Empty<object>() })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Delete, "calendars/missing")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(admin, HttpMethod.Post, $"calendars/{id}/seed", "not an object")).Status);
        // Mixed mode: the environment is required (API specification, section 2.2); unsafe methods need CSRF.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Get, "calendars")).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Post, "calendars", new { name = "x" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(admin, HttpMethod.Post, "calendars?environment=development", new { name = "x" }, csrf: false)).Status);
        Assert.Equal(["calendar.create", "calendar.create", "calendar.create"], Audit("calendar.").Select(a => a.Action));
    }

    [Fact]
    public async Task RF_022_a_calendar_a_schedule_uses_answers_409_on_delete()
    {
        await Start();
        var admin = await As("administrator");
        var id = (string)(await Send(admin, HttpMethod.Post, "calendars?environment=development", new { name = "used" })).Body!["id"]!;
        var flow = Seed(development, folderA, "scheduled");
        Sql($"""
            INSERT INTO schedules (id, environment_id, flow_id, name, recurrence, time_zone, calendar_id, created_by, created_at, updated_at)
            VALUES ('{Guid.CreateVersion7()}', '{development}', '{flow.FlowId}', 'daily', '{"{}"}', 'America/Sao_Paulo', '{id}', 'tester', 0, 0);
            """);

        var refused = await Send(admin, HttpMethod.Delete, $"calendars/{id}");
        Assert.Equal((HttpStatusCode.Conflict, "calendar.in_use"), (refused.Status, (string?)refused.Body!["code"]));
        Assert.Equal(HttpStatusCode.OK, (await Send(admin, HttpMethod.Get, $"calendars/{id}")).Status);
        Assert.DoesNotContain(Audit("calendar."), a => a.Action == "calendar.delete");
    }

    [Fact]
    public async Task CA_017_1_every_calendar_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start();
        var specified = RunRoutesTests.Operations().Where(o => o.Tags.Contains("Calendars"))
            .ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        var app = WebApplication.CreateSlimBuilder().Build();
        CalendarRoutes.Map(app.MapGroup(string.Empty), new CalendarRouteServices(PlatformDatabase.Open(core!.DatabasePath), core.Setup.Current, TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}")
            .Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(9, specified.Count);
        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), CalendarRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.Equal(Permissions.ScheduleManage, CalendarRoutes.ReadAlso);
    }
}
