using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the calendar routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes; every use takes its gate, and the audit
/// trail works on it, so a change and its record commit together (RF-020).</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Clock">The clock.</param>
public sealed record CalendarRouteServices(SqliteConnection Connection, Func<Installation?> Installation, TimeProvider Clock);

/// <summary>The business calendars of an environment and their holidays (RF-022; API specification, section 4.2).
/// Writing needs <c>calendar.manage</c> (the Administrator); reading needs <c>calendar.manage</c> or
/// <c>schedule.manage</c> (section 3.2: "Leitura: schedule.manage"), on the calendar's environment. Every change
/// raises the calendar's version, answered as the ETag; <c>If-Match</c> with another version is a 412. Every change
/// is audited in its transaction with the calendar's name and the counts of holidays, never the whole list (RF-020).
/// The environment of a new calendar is named by the caller, as in the configuration routes (section 2.2).</summary>
public static class CalendarRoutes
{
    /// <summary>The permission each operation needs, as <c>x-permission</c> in the OpenAPI document (CA-017.1). The
    /// reads also accept <c>schedule.manage</c> (<see cref="ReadAlso"/>).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /calendars"] = Identity.Permissions.CalendarManage,
        ["POST /calendars"] = Identity.Permissions.CalendarManage,
        ["GET /calendars/{calendarId}"] = Identity.Permissions.CalendarManage,
        ["PUT /calendars/{calendarId}"] = Identity.Permissions.CalendarManage,
        ["DELETE /calendars/{calendarId}"] = Identity.Permissions.CalendarManage,
        ["GET /calendars/{calendarId}/holidays"] = Identity.Permissions.CalendarManage,
        ["PUT /calendars/{calendarId}/holidays"] = Identity.Permissions.CalendarManage,
        ["POST /calendars/{calendarId}/holidays/import"] = Identity.Permissions.CalendarManage,
        ["POST /calendars/{calendarId}/seed"] = Identity.Permissions.CalendarManage,
    };

    /// <summary>The permission that also reads calendars: schedules choose a calendar (API specification, section 3.2).</summary>
    public const string ReadAlso = Identity.Permissions.ScheduleManage;

    /// <summary>The days of the week as the API writes them, Monday first: bit <c>i</c> of the mask is day <c>i</c>.</summary>
    public static IReadOnlyList<string> Weekdays => WeekdayNames;

    private static readonly string[] WeekdayNames = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"];

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, CalendarRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/calendars", (HttpContext http) => handlers.List(http));
        api.MapPost("/calendars", Task<IResult> (HttpContext http) => handlers.Create(http));
        api.MapGet("/calendars/{calendarId}", (HttpContext http, string calendarId) => handlers.Get(http, calendarId));
        api.MapPut("/calendars/{calendarId}", Task<IResult> (HttpContext http, string calendarId) => handlers.Update(http, calendarId));
        api.MapDelete("/calendars/{calendarId}", (HttpContext http, string calendarId) => handlers.Delete(http, calendarId));
        api.MapGet("/calendars/{calendarId}/holidays", (HttpContext http, string calendarId) => handlers.Holidays(http, calendarId));
        api.MapPut("/calendars/{calendarId}/holidays", Task<IResult> (HttpContext http, string calendarId) => handlers.ReplaceHolidays(http, calendarId));
        api.MapPost("/calendars/{calendarId}/holidays/import", Task<IResult> (HttpContext http, string calendarId) => handlers.Import(http, calendarId));
        api.MapPost("/calendars/{calendarId}/seed", Task<IResult> (HttpContext http, string calendarId) => handlers.Seed(http, calendarId));
    }

    private sealed class Handlers(CalendarRouteServices services)
    {
        private readonly SqliteConnection connection = services.Connection;
        private readonly AuditTrail audit = new(services.Connection, services.Clock);
        private readonly Calendars calendars = new(services.Connection, services.Clock);

        private Lock Gate => PlatformDatabase.Gate(connection);

        public IResult List(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
            }

            lock (Gate)
            {
                if (!CanRead(caller, environment.Id))
                {
                    return Denied(http, caller, "calendar.list", environment.Id);
                }

                return Json(new JsonObject { ["items"] = new JsonArray([.. calendars.List(environment.Id).Select(c => (JsonNode)Summary(c))]) });
            }
        }

        public async Task<IResult> Create(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
            }

            if (Fields(body, out var name, out var days) is { } invalid)
            {
                return Invalid(http, invalid);
            }

            IReadOnlyList<CalendarHoliday> holidays = [];
            if (body["holidays"] is { } list && HolidayList(list, out holidays) is { } bad)
            {
                return Invalid(http, bad);
            }

            lock (Gate)
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.CalendarManage, environment.Id))
                {
                    return Denied(http, caller, "calendar.create", environment.Id);
                }

                using var tx = PlatformDatabase.BeginShared(connection);
                var created = calendars.Create(environment.Id, name, days, holidays);
                if (Refused(http, created) is { } refused)
                {
                    return refused;
                }

                var calendar = created.Calendar!;
                Audit(http, caller, "calendar.create", calendar, new JsonObject
                {
                    ["name"] = calendar.Name,
                    ["businessDays"] = Days(calendar.BusinessDays),
                    ["holidays"] = calendar.Holidays.Count,
                    ["after"] = calendar.Version,
                });
                tx.Commit();
                http.Response.Headers.Location = $"{PublicApi.Prefix}/calendars/{calendar.Id}";
                http.Response.Headers.ETag = ETag(calendar.Version);
                return Json(Details(calendar), 201);
            }
        }

        public IResult Get(HttpContext http, string id)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (calendars.Get(id) is not { } calendar)
                {
                    return NotFound(http);
                }

                if (!CanRead(caller, calendar.EnvironmentId))
                {
                    return Denied(http, caller, "calendar.read", calendar.EnvironmentId);
                }

                http.Response.Headers.ETag = ETag(calendar.Version);
                return Json(Details(calendar));
            }
        }

        public async Task<IResult> Update(HttpContext http, string id)
        {
            var caller = ApiCaller.Of(http)!;
            if (Reach(http, caller, id, "calendar.update") is { } unreachable)
            {
                return unreachable;
            }

            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            if (Fields(body, out var name, out var days) is { } invalid)
            {
                return Invalid(http, invalid);
            }

            return Write(http, caller, id, "calendar.update", (current, expected) =>
            {
                var result = calendars.Update(id, name, days, expected);
                return (result, new JsonObject
                {
                    ["name"] = name,
                    ["before"] = current.Version,
                    ["previousName"] = current.Name == name ? null : current.Name,
                    ["businessDays"] = Days(days),
                });
            });
        }

        public IResult Delete(HttpContext http, string id)
        {
            var caller = ApiCaller.Of(http)!;
            if (!IfMatch(http, out var expected))
            {
                return Stale(http);
            }

            lock (Gate)
            {
                if (calendars.Get(id) is not { } current)
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.CalendarManage, current.EnvironmentId))
                {
                    return Denied(http, caller, "calendar.delete", current.EnvironmentId);
                }

                using var tx = PlatformDatabase.BeginShared(connection);
                var deleted = calendars.Delete(id, expected);
                if (Refused(http, deleted) is { } refused)
                {
                    return refused;
                }

                Audit(http, caller, "calendar.delete", current, new JsonObject { ["name"] = current.Name, ["before"] = current.Version, ["holidays"] = deleted.Removed });
                tx.Commit();
                return Results.NoContent();
            }
        }

        public IResult Holidays(HttpContext http, string id)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (calendars.Get(id) is not { } calendar)
                {
                    return NotFound(http);
                }

                if (!CanRead(caller, calendar.EnvironmentId))
                {
                    return Denied(http, caller, "calendar.holidays.read", calendar.EnvironmentId);
                }

                http.Response.Headers.ETag = ETag(calendar.Version);
                return Json(HolidaysJson(calendar));
            }
        }

        public async Task<IResult> ReplaceHolidays(HttpContext http, string id)
        {
            var caller = ApiCaller.Of(http)!;
            if (Reach(http, caller, id, "calendar.holidays.replace") is { } unreachable)
            {
                return unreachable;
            }

            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            IReadOnlyList<CalendarHoliday> holidays = [];
            if ((body["items"] is { } items ? HolidayList(items, out holidays) : "items is required") is { } bad)
            {
                return Invalid(http, bad);
            }

            return Write(http, caller, id, "calendar.holidays.replace", (current, expected) =>
            {
                var result = calendars.ReplaceHolidays(id, holidays, expected);
                return (result, Counts(current, result));
            }, (calendar, _) => HolidaysJson(calendar));
        }

        public async Task<IResult> Import(HttpContext http, string id)
        {
            var caller = ApiCaller.Of(http)!;
            if (Reach(http, caller, id, "calendar.holidays.import") is { } unreachable)
            {
                return unreachable;
            }

            if (await Raw(http, CalendarRules.MaxImportBytes).ConfigureAwait(false) is not { } file)
            {
                return Invalid(http, $"the file has at most {CalendarRules.MaxImportBytes} bytes");
            }

            var (holidays, issue) = CalendarRules.ParseImport(file);
            if (issue is not null)
            {
                return Invalid(http, ImportProblem(issue));
            }

            return Write(http, caller, id, "calendar.holidays.import", (current, expected) =>
            {
                var result = calendars.MergeHolidays(id, holidays!, overwrite: true, expected);
                var detail = Counts(current, result);
                detail["lines"] = holidays!.Count;
                return (result, detail);
            }, Counted);
        }

        public async Task<IResult> Seed(HttpContext http, string id)
        {
            var caller = ApiCaller.Of(http)!;
            if (Reach(http, caller, id, "calendar.seed") is { } unreachable)
            {
                return unreachable;
            }

            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            if (body["fromYear"] is not JsonValue f || !f.TryGetValue<int>(out var from) || body["toYear"] is not JsonValue t || !t.TryGetValue<int>(out var to)
                || from < BrazilianHolidays.FirstYear || to > BrazilianHolidays.LastYear || to < from || to - from + 1 > BrazilianHolidays.MaxYears
                || (body["optionalDaysOff"] is { } o && (o is not JsonValue ov || !ov.TryGetValue<bool>(out _))))
            {
                return Invalid(http, $"fromYear and toYear are years from {BrazilianHolidays.FirstYear} to {BrazilianHolidays.LastYear}, at most {BrazilianHolidays.MaxYears} of them; optionalDaysOff is a boolean");
            }

            var optional = (bool?)body["optionalDaysOff"] ?? false;
            var holidays = BrazilianHolidays.Range(from, to, optional);
            return Write(http, caller, id, "calendar.seed", (current, expected) =>
            {
                var result = calendars.MergeHolidays(id, holidays, overwrite: false, expected);
                var detail = Counts(current, result);
                detail["seed"] = "br-national";
                detail["fromYear"] = from;
                detail["toYear"] = to;
                detail["optionalDaysOff"] = optional;
                return (result, detail);
            }, Counted);
        }

        /// <summary>The calendar and the permission, checked before the body is judged (API specification, section
        /// 2.4): 404 for no such calendar, 403 audited without <c>calendar.manage</c>; null when the change may go on.
        /// <see cref="Write"/> checks both again with the change.</summary>
        private IResult? Reach(HttpContext http, ApiPrincipal caller, string id, string action)
        {
            lock (Gate)
            {
                if (calendars.Get(id) is not { } current)
                {
                    return NotFound(http);
                }

                return Identity.Permissions.Allows(caller.Roles, Identity.Permissions.CalendarManage, current.EnvironmentId)
                    ? null
                    : Denied(http, caller, action, current.EnvironmentId);
            }
        }

        /// <summary>One change of an existing calendar: the version check, the permission, the change and its audit
        /// in one transaction.</summary>
        private IResult Write(HttpContext http, ApiPrincipal caller, string id, string action, Func<CalendarDetails, long?, (CalendarWrite Result, JsonObject Detail)> change,
            Func<CalendarDetails, CalendarWrite, JsonObject>? answer = null)
        {
            if (!IfMatch(http, out var expected))
            {
                return Stale(http);
            }

            lock (Gate)
            {
                if (calendars.Get(id) is not { } current)
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.CalendarManage, current.EnvironmentId))
                {
                    return Denied(http, caller, action, current.EnvironmentId);
                }

                using var tx = PlatformDatabase.BeginShared(connection);
                var (result, detail) = change(current, expected);
                if (Refused(http, result) is { } refused)
                {
                    return refused;
                }

                var after = result.Calendar!;
                detail["after"] = after.Version;
                Audit(http, caller, action, after, detail);
                tx.Commit();
                http.Response.Headers.ETag = ETag(after.Version);
                return Json(answer is null ? Details(after) : answer(after, result));
            }
        }

        private static JsonObject Counts(CalendarDetails current, CalendarWrite result) => new()
        {
            ["name"] = current.Name,
            ["before"] = current.Version,
            ["added"] = result.Added,
            ["updated"] = result.Updated,
            ["removed"] = result.Removed,
            ["kept"] = result.Kept,
        };

        private JsonObject Counted(CalendarDetails calendar, CalendarWrite result) => new()
        {
            ["added"] = result.Added,
            ["updated"] = result.Updated,
            ["kept"] = result.Kept,
            ["calendar"] = Details(calendar),
        };

        private static IResult? Refused(HttpContext http, CalendarWrite result) => result.Outcome switch
        {
            CalendarOutcome.Done => null,
            CalendarOutcome.NotFound => NotFound(http),
            CalendarOutcome.Stale => Stale(http),
            CalendarOutcome.NameTaken => PublicApi.ProblemResult(http, 409, "resource.name_taken", "A calendar with this name exists in the environment", null),
            CalendarOutcome.InUse => PublicApi.ProblemResult(http, 409, "calendar.in_use", "A schedule uses the calendar", null),
            _ => Invalid(http, $"a calendar has at most {Calendars.MaxHolidays} holidays"),
        };

        /// <summary>The name and the business days of a create or an update; the message when invalid.</summary>
        private static string? Fields(JsonObject body, out string name, out int days)
        {
            name = (body["name"] as JsonValue)?.TryGetValue<string>(out var text) == true ? text : string.Empty;
            days = BusinessCalendarDefaults;
            if (!CalendarRules.IsCalendarName(name))
            {
                return "name is 1 to 64 lower-case letters, digits, '-', '_' or '.', starting with a letter or a digit";
            }

            if (body["businessDays"] is null)
            {
                return null;
            }

            if (body["businessDays"] is not JsonArray list)
            {
                return "businessDays is a list of days of the week, monday to sunday";
            }

            days = 0;
            foreach (var item in list)
            {
                var index = item is JsonValue v && v.TryGetValue<string>(out var day) ? Array.IndexOf(WeekdayNames, day) : -1;
                if (index < 0 || (days & (1 << index)) != 0)
                {
                    return "businessDays is a list of days of the week, monday to sunday, each at most once";
                }

                days |= 1 << index;
            }

            return null;
        }

        private const int BusinessCalendarDefaults = Abstractions.Environments.BusinessCalendar.Weekdays;

        /// <summary>A holiday list of a body; the message when invalid.</summary>
        private static string? HolidayList(JsonNode list, out IReadOnlyList<CalendarHoliday> holidays)
        {
            holidays = [];
            if (list is not JsonArray items || items.Count > Calendars.MaxHolidays || items.Any(i => i is not JsonObject))
            {
                return $"the holidays are a list of at most {Calendars.MaxHolidays} objects, each with date (YYYY-MM-DD) and name";
            }

            var (checkedList, issue) = CalendarRules.Check([.. items.Select(i => (Text(i!["date"]), Text(i!["name"])))]);
            if (issue is not null)
            {
                return $"holiday {issue.Line}: {Problem(issue.Problem)}";
            }

            holidays = checkedList!;
            return null;
        }

        private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private static string ImportProblem(CalendarIssue issue) => issue.Line == 0
            ? $"the file is UTF-8 text of at most {CalendarRules.MaxImportBytes} bytes"
            : $"line {issue.Line}: {Problem(issue.Problem)}";

        private static string Problem(CalendarProblem problem) => problem switch
        {
            CalendarProblem.Syntax => "a holiday is written YYYY-MM-DD;name",
            CalendarProblem.Date => $"the date is a real date YYYY-MM-DD from {CalendarRules.FirstYear} to {CalendarRules.LastYear}",
            CalendarProblem.Name => $"the name has 1 to {CalendarRules.MaxHolidayName} characters, without control characters",
            CalendarProblem.Duplicate => "the date appears more than once",
            _ => "the file is too large",
        };

        private static bool CanRead(ApiPrincipal caller, string environmentId) =>
            Identity.Permissions.Allows(caller.Roles, Identity.Permissions.CalendarManage, environmentId) ||
            Identity.Permissions.Allows(caller.Roles, ReadAlso, environmentId);

        private InstallationEnvironment? Environment(HttpContext http)
        {
            var installation = services.Installation();
            if (installation is null)
            {
                return null;
            }

            var name = http.Request.Query["environment"].ToString();
            if (name.Length == 0)
            {
                return installation.Mode == "mixed" || installation.Environments.Count != 1 ? null : installation.Environments[0];
            }

            return installation.Environments.FirstOrDefault(e => e.Name == name);
        }

        private string EnvironmentName(string environmentId) =>
            services.Installation()?.Environments.FirstOrDefault(e => e.Id == environmentId)?.Name ?? environmentId;

        private JsonObject Summary(CalendarDetails calendar) => new()
        {
            ["id"] = calendar.Id,
            ["name"] = calendar.Name,
            ["environment"] = EnvironmentName(calendar.EnvironmentId),
            ["businessDays"] = Days(calendar.BusinessDays),
            ["holidayCount"] = calendar.Holidays.Count,
            ["updatedAt"] = RunRoutes.Time(calendar.UpdatedAt),
            ["version"] = calendar.Version,
        };

        private JsonObject Details(CalendarDetails calendar)
        {
            var details = Summary(calendar);
            details["holidays"] = Items(calendar);
            return details;
        }

        private static JsonObject HolidaysJson(CalendarDetails calendar) => new() { ["items"] = Items(calendar), ["version"] = calendar.Version };

        private static JsonArray Items(CalendarDetails calendar) =>
            [.. calendar.Holidays.Select(h => (JsonNode)new JsonObject { ["date"] = h.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["name"] = h.Name })];

        private static JsonArray Days(int mask) => [.. Enumerable.Range(0, 7).Where(i => (mask & (1 << i)) != 0).Select(i => (JsonNode)Weekdays[i])];

        private static bool IfMatch(HttpContext http, out long? expected)
        {
            expected = null;
            if (http.Request.Headers.IfMatch.ToString() is not { Length: > 0 } ifMatch)
            {
                return true;
            }

            if (!long.TryParse(ifMatch.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
            {
                return false;
            }

            expected = version;
            return true;
        }

        private IResult Denied(HttpContext http, ApiPrincipal caller, string action, string environmentId)
        {
            var shared = PlatformDatabase.CurrentTransaction(connection);
            var own = shared is null ? PlatformDatabase.BeginShared(connection) : null;
            try
            {
                Append(http, caller, "authorization.denied", null, environmentId,
                    new JsonObject { ["code"] = "permission.denied", ["permission"] = Identity.Permissions.CalendarManage, ["operation"] = action }, "denied");
                own?.Commit();
            }
            finally
            {
                own?.Dispose();
            }

            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        private void Audit(HttpContext http, ApiPrincipal caller, string action, CalendarDetails calendar, JsonObject detail) =>
            Append(http, caller, action, calendar, calendar.EnvironmentId, detail);

        private void Append(HttpContext http, ApiPrincipal caller, string action, CalendarDetails? target, string environmentId, JsonObject detail, string result = "allowed") =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, target is null ? null : "calendar", target?.Id, target?.Name, environmentId, "api", result,
                http.TraceIdentifier, detail.ToJsonString()));

        private static async Task<JsonObject?> Body(HttpContext http)
        {
            var raw = await Raw(http, int.MaxValue).ConfigureAwait(false);
            try
            {
                return raw is null ? null : JsonNode.Parse(raw) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>The body, or null when it is longer than <paramref name="limit"/> bytes (read no further).</summary>
        private static async Task<byte[]?> Raw(HttpContext http, int limit)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await http.Request.Body.ReadAsync(chunk, http.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        private static string ETag(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

        private static IResult Stale(HttpContext http) =>
            PublicApi.ProblemResult(http, 412, "concurrency.stale", "The resource changed since the given version", null);

        private static IResult Invalid(HttpContext http, string detail) =>
            PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

        private static IResult Malformed(HttpContext http) =>
            PublicApi.ProblemResult(http, 400, "request.malformed", "The body is not a JSON object", null);

        private static IResult NotFound(HttpContext http) => PublicApi.ProblemResult(http, 404, "resource.not_found", "Not found", null);

        private static IResult Json(JsonObject body, int status = 200) =>
            Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, status);
    }
}
