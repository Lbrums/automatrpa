using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Schedules;
using AutomatRpa.Flow.Schemas;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the schedule routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes; every use takes its gate, and the audit
/// trail works on it, so a change and its record commit together (RF-020).</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Clock">The clock.</param>
public sealed record ScheduleRouteServices(SqliteConnection Connection, Func<Installation?> Installation, TimeProvider Clock)
{
    /// <summary>The calendars of the configuration module (RF-022); null when none is available: a schedule then
    /// cannot name a calendar.</summary>
    public IBusinessCalendars? Calendars { get; init; }
}

/// <summary>The schedules of the public API (RF-007, RF-022, DEC-29, DEC-32; API specification, section 4.5). A
/// schedule belongs to the environment and the current folder of its flow, which authorize it (section 2.4): a
/// schedule the caller does not see answers 404; reading needs <c>history.view</c> and every change
/// <c>schedule.manage</c> (the Operator). Creating, changing, pausing, resuming and deleting are audited in the
/// transaction of the change (RF-007, RF-020), and a refusal as <c>authorization.denied</c>. The rule is checked
/// by the published schema <c>urn:automatrpa:schema:recurrence:v1</c> (ADR-011) and by the scheduler's own parser;
/// the parameters against the flow's active version, as <c>POST /runs</c> does (CA-010.1). The next fire shown is
/// the one the scheduler fires at (CA-007.2).</summary>
public static class ScheduleRoutes
{
    /// <summary>The longest name of a schedule.</summary>
    public const int MaxNameLength = 200;

    /// <summary>The largest tolerance of a missed fire: 31 days (DEC-29).</summary>
    public const long MaxToleranceMs = 31L * 24 * 60 * 60 * 1000;

    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /schedules"] = Identity.Permissions.HistoryView,
        ["POST /schedules"] = Identity.Permissions.ScheduleManage,
        ["POST /schedules/preview"] = Identity.Permissions.ScheduleManage,
        ["GET /schedules/{scheduleId}"] = Identity.Permissions.HistoryView,
        ["PUT /schedules/{scheduleId}"] = Identity.Permissions.ScheduleManage,
        ["DELETE /schedules/{scheduleId}"] = Identity.Permissions.ScheduleManage,
        ["POST /schedules/{scheduleId}/pause"] = Identity.Permissions.ScheduleManage,
        ["POST /schedules/{scheduleId}/resume"] = Identity.Permissions.ScheduleManage,
        ["GET /schedules/{scheduleId}/fires"] = Identity.Permissions.HistoryView,
    };

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, ScheduleRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/schedules", (HttpContext http) => handlers.List(http));
        api.MapPost("/schedules", Task<IResult> (HttpContext http) => handlers.Create(http));
        api.MapPost("/schedules/preview", Task<IResult> (HttpContext http) => handlers.Preview(http));
        api.MapGet("/schedules/{scheduleId}", (HttpContext http, string scheduleId) => handlers.Get(http, scheduleId));
        api.MapPut("/schedules/{scheduleId}", Task<IResult> (HttpContext http, string scheduleId) => handlers.Replace(http, scheduleId));
        api.MapDelete("/schedules/{scheduleId}", (HttpContext http, string scheduleId) => handlers.Delete(http, scheduleId));
        api.MapPost("/schedules/{scheduleId}/pause", (HttpContext http, string scheduleId) => handlers.SetStatus(http, scheduleId, "paused"));
        api.MapPost("/schedules/{scheduleId}/resume", (HttpContext http, string scheduleId) => handlers.SetStatus(http, scheduleId, "active"));
        api.MapGet("/schedules/{scheduleId}/fires", (HttpContext http, string scheduleId) => handlers.Fires(http, scheduleId));
    }

    private sealed class Handlers(ScheduleRouteServices services)
    {
        private const int DefaultLimit = 50;
        private const int MaxLimit = 200;

        private readonly SqliteConnection connection = services.Connection;
        private readonly AuditTrail audit = new(services.Connection, services.Clock);
        private readonly ScheduleStore store = new(services.Connection, services.Clock);
        private readonly RunQueries flows = new(services.Connection);
        private readonly ScheduleRules rules = new(services.Calendars);

        private Lock Gate => PlatformDatabase.Gate(connection);

        public IResult List(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
            }

            if (Limit(http) is not { } limit)
            {
                return Invalid(http, $"limit is an integer from 1 to {MaxLimit}");
            }

            long? afterAt = null;
            string? afterId = null;
            if (http.Request.Query["cursor"].ToString() is { Length: > 0 } cursor)
            {
                if (DecodeCursor(cursor) is not { } position || !long.TryParse(position[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var at))
                {
                    return Invalid(http, "cursor is not a cursor of this list");
                }

                (afterAt, afterId) = (at, position[1]);
            }

            var flowFilter = http.Request.Query["flowId"].ToString() is { Length: > 0 } f ? f : null;
            lock (Gate)
            {
                if (!caller.Roles.Any(g => g.EnvironmentId == environment.Id && Identity.Permissions.Allows([g], Identity.Permissions.HistoryView, environment.Id, g.FolderId)))
                {
                    return Denied(http, caller, "schedule.list", Identity.Permissions.HistoryView, null, null, environment.Id);
                }

                var rows = store.List(environment.Id, flowFilter, afterAt, afterId, limit + 1);
                var page = rows.Take(limit).ToList();
                var flowCache = new Dictionary<string, TriggerFlow?>(StringComparer.Ordinal);
                var items = new JsonArray();
                foreach (var schedule in page)
                {
                    if (!flowCache.TryGetValue(schedule.FlowId, out var flow))
                    {
                        flowCache[schedule.FlowId] = flow = flows.Flow(schedule.FlowId, null, null);
                    }

                    if (flow is not null && Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
                    {
                        items.Add(ScheduleJson(schedule, flow));
                    }
                }

                var next = rows.Count > limit ? EncodeCursor(page[^1].CreatedAt.ToString(CultureInfo.InvariantCulture), page[^1].Id) : null;
                return Json(new JsonObject { ["items"] = items, ["page"] = new JsonObject { ["limit"] = limit, ["nextCursor"] = next } });
            }
        }

        public IResult Get(HttpContext http, string scheduleId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (Visible(caller, scheduleId) is not { } found)
                {
                    return NotFound(http);
                }

                http.Response.Headers.ETag = ETag(found.Schedule.Version);
                return Json(ScheduleJson(found.Schedule, found.Flow));
            }
        }

        public async Task<IResult> Create(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            string[] known = ["flowId", "name", "recurrence", "timeZone", "parameters", "calendarId", "nonBusinessDayPolicy", "missedFireToleranceMs", "status"];
            if (body.FirstOrDefault(p => !known.Contains(p.Key, StringComparer.Ordinal)) is { Key: { } unknown })
            {
                return Invalid(http, $"unknown member {unknown}");
            }

            if (Text(body["flowId"]) is not { } flowId)
            {
                return Invalid(http, "flowId is required");
            }

            var status = body.ContainsKey("status") ? Text(body["status"]) : "active";
            if (status is not ("active" or "paused"))
            {
                return Invalid(http, "status is active or paused");
            }

            lock (Gate)
            {
                var flow = flows.Flow(flowId, null, null);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.ScheduleManage, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, "schedule.create", Identity.Permissions.ScheduleManage, "flow", flow.Id, flow.EnvironmentId);
                }

                if (Definition(http, body, flow, out var definition, out var calculator) is { } problem)
                {
                    return problem;
                }

                var next = status == "active" ? calculator!.Next(services.Clock.GetUtcNow()) : null;
                if (status == "active" && next is null)
                {
                    return Invalid(http, "the rule has no fire after now");
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                var created = store.Create(flow.EnvironmentId, flow.Id, definition!, status!, next?.ToUnixTimeMilliseconds(), caller.Username);
                Audit(http, caller, "schedule.create", created, new JsonObject
                {
                    ["flowId"] = flow.Id,
                    ["status"] = created.Status,
                    ["recurrence"] = JsonNode.Parse(created.RecurrenceJson),
                    ["timeZone"] = created.TimeZone,
                    ["calendarId"] = created.CalendarId,
                    ["version"] = created.Version,
                });
                transaction.Commit();
                http.Response.Headers.ETag = ETag(created.Version);
                http.Response.Headers.Location = $"{PublicApi.Prefix}/schedules/{created.Id}";
                return Json(ScheduleJson(created, flow), 201);
            }
        }

        public async Task<IResult> Replace(HttpContext http, string scheduleId)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            if (!IfMatch(http, out var expected))
            {
                return Stale(http);
            }

            lock (Gate)
            {
                if (Visible(caller, scheduleId) is not { } found)
                {
                    return NotFound(http);
                }

                var (current, flow) = found;
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.ScheduleManage, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, "schedule.update", Identity.Permissions.ScheduleManage, "schedule", current.Id, flow.EnvironmentId);
                }

                // The body is judged only once the schedule is in reach and the caller may change it (section 2.4).
                string[] known = ["flowId", "name", "recurrence", "timeZone", "parameters", "calendarId", "nonBusinessDayPolicy", "missedFireToleranceMs"];
                if (body.FirstOrDefault(p => !known.Contains(p.Key, StringComparer.Ordinal)) is { Key: { } unknown })
                {
                    return Invalid(http, $"unknown member {unknown}");
                }

                if (body.ContainsKey("flowId") && Text(body["flowId"]) != current.FlowId)
                {
                    return Invalid(http, "a schedule keeps its flow: flowId cannot change");
                }

                if (Definition(http, body, flow, out var definition, out var calculator) is { } problem)
                {
                    return problem;
                }

                var next = current.Status == "active" ? calculator!.Next(services.Clock.GetUtcNow()) : null;
                if (current.Status == "active" && next is null)
                {
                    return Invalid(http, "the rule has no fire after now");
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                if (store.Update(current.Id, definition!, next?.ToUnixTimeMilliseconds(), expected) is not { } after)
                {
                    return Stale(http);
                }

                Audit(http, caller, "schedule.update", after, new JsonObject
                {
                    ["flowId"] = flow.Id,
                    ["before"] = new JsonObject { ["recurrence"] = JsonNode.Parse(current.RecurrenceJson), ["timeZone"] = current.TimeZone, ["version"] = current.Version },
                    ["after"] = new JsonObject { ["recurrence"] = JsonNode.Parse(after.RecurrenceJson), ["timeZone"] = after.TimeZone, ["version"] = after.Version },
                });
                transaction.Commit();
                http.Response.Headers.ETag = ETag(after.Version);
                return Json(ScheduleJson(after, flow));
            }
        }

        public IResult Delete(HttpContext http, string scheduleId)
        {
            var caller = ApiCaller.Of(http)!;
            if (!IfMatch(http, out var expected))
            {
                return Stale(http);
            }

            lock (Gate)
            {
                if (Visible(caller, scheduleId) is not { } found)
                {
                    return NotFound(http);
                }

                var (current, flow) = found;
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.ScheduleManage, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, "schedule.delete", Identity.Permissions.ScheduleManage, "schedule", current.Id, flow.EnvironmentId);
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                if (!store.Delete(current.Id, expected))
                {
                    return Stale(http);
                }

                Audit(http, caller, "schedule.delete", current, new JsonObject { ["flowId"] = flow.Id, ["version"] = current.Version });
                transaction.Commit();
                return Results.NoContent();
            }
        }

        /// <summary>Pause (CA-007.6: a paused schedule has no next fire and never fires) or resume (the next fire after
        /// now; the times passed while paused are not fires). Asking for the state the schedule is in changes nothing
        /// and records nothing.</summary>
        public IResult SetStatus(HttpContext http, string scheduleId, string status)
        {
            var caller = ApiCaller.Of(http)!;
            if (!IfMatch(http, out var expected))
            {
                return Stale(http);
            }

            var action = status == "paused" ? "schedule.pause" : "schedule.resume";
            lock (Gate)
            {
                if (Visible(caller, scheduleId) is not { } found)
                {
                    return NotFound(http);
                }

                var (current, flow) = found;
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.ScheduleManage, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, action, Identity.Permissions.ScheduleManage, "schedule", current.Id, flow.EnvironmentId);
                }

                if (expected is { } v && v != current.Version)
                {
                    return Stale(http);
                }

                if (current.Status == status)
                {
                    http.Response.Headers.ETag = ETag(current.Version);
                    return Json(ScheduleJson(current, flow));
                }

                long? next = null;
                if (status == "active")
                {
                    var calculation = rules.Calculate(current);
                    if (calculation.Calculator is not { } calculator)
                    {
                        return Invalid(http, calculation.Problem!);
                    }

                    // A single run in the past stays without a next fire: it has finished.
                    next = calculator.Next(services.Clock.GetUtcNow())?.ToUnixTimeMilliseconds();
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                if (store.SetStatus(current.Id, status, next, current.Version) is not { } after)
                {
                    return Stale(http);
                }

                Audit(http, caller, action, after, new JsonObject { ["flowId"] = flow.Id, ["status"] = after.Status, ["version"] = after.Version });
                transaction.Commit();
                http.Response.Headers.ETag = ETag(after.Version);
                return Json(ScheduleJson(after, flow));
            }
        }

        public IResult Fires(HttpContext http, string scheduleId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Limit(http) is not { } limit)
            {
                return Invalid(http, $"limit is an integer from 1 to {MaxLimit}");
            }

            long? before = null;
            if (http.Request.Query["cursor"].ToString() is { Length: > 0 } cursor)
            {
                if (DecodeCursor(cursor) is not { } position || !long.TryParse(position[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var at))
                {
                    return Invalid(http, "cursor is not a cursor of this list");
                }

                before = at;
            }

            lock (Gate)
            {
                if (Visible(caller, scheduleId) is not { } found)
                {
                    return NotFound(http);
                }

                var rows = store.Fires(found.Schedule.Id, before, limit + 1);
                var page = rows.Take(limit).ToList();
                var next = rows.Count > limit ? EncodeCursor(page[^1].DueAt.ToString(CultureInfo.InvariantCulture), page[^1].Id) : null;
                return Json(new JsonObject
                {
                    ["items"] = new JsonArray([.. page.Select(f => (JsonNode)new JsonObject
                    {
                        ["id"] = f.Id,
                        ["dueAt"] = RunRoutes.Time(f.DueAt),
                        ["dueLocal"] = LocalTime(f.DueAt, found.Schedule.TimeZone),
                        ["firedAt"] = RunRoutes.Time(f.FiredAt),
                        ["outcome"] = f.Outcome,
                        ["runId"] = f.RunId,
                    })]),
                    ["page"] = new JsonObject { ["limit"] = limit, ["nextCursor"] = next },
                });
            }
        }

        /// <summary>POST /schedules/preview (CA-007.1): the next fires of a rule before it is saved, from now.</summary>
        public async Task<IResult> Preview(HttpContext http)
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

            var count = 10;
            if (body["count"] is { } c && (c is not JsonValue cv || cv.GetValueKind() != JsonValueKind.Number || !cv.TryGetValue(out count) || count is < 1 or > 50))
            {
                return Invalid(http, "count is an integer from 1 to 50");
            }

            lock (Gate)
            {
                if (!caller.Roles.Any(g => g.EnvironmentId == environment.Id && Identity.Permissions.Allows([g], Identity.Permissions.ScheduleManage, environment.Id, g.FolderId)))
                {
                    return Denied(http, caller, "schedule.preview", Identity.Permissions.ScheduleManage, null, null, environment.Id);
                }

                if (Rule(http, body, environment.Id, out var calculator) is { } problem)
                {
                    return problem;
                }

                var fires = calculator!.NextFires(services.Clock.GetUtcNow(), count);
                return Json(new JsonObject
                {
                    ["fires"] = new JsonArray([.. fires.Select(f => (JsonNode)new JsonObject
                    {
                        ["at"] = RunRoutes.Time(f.ToUnixTimeMilliseconds()),
                        ["local"] = f.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
                    })]),
                });
            }
        }

        /// <summary>The definition of a POST or PUT body for <paramref name="flow"/>, with its calculator; a problem
        /// result when a member is invalid.</summary>
        private IResult? Definition(HttpContext http, JsonObject body, TriggerFlow flow, out ScheduleDefinition? definition, out FireCalculator? calculator)
        {
            definition = null;
            if (Text(body["name"]) is not { Length: > 0 and <= MaxNameLength } name || name.Trim().Length == 0)
            {
                calculator = null;
                return Invalid(http, $"name is a text of 1 to {MaxNameLength} characters");
            }

            long tolerance = 0;
            if (body["missedFireToleranceMs"] is { } t
                && (t is not JsonValue tv || tv.GetValueKind() != JsonValueKind.Number || !tv.TryGetValue(out tolerance) || tolerance is < 0 or > MaxToleranceMs))
            {
                calculator = null;
                return Invalid(http, $"missedFireToleranceMs is an integer from 0 to {MaxToleranceMs}");
            }

            if (body["parameters"] is { } given && given is not JsonObject)
            {
                calculator = null;
                return Invalid(http, "parameters is an object");
            }

            if (Rule(http, body, flow.EnvironmentId, out calculator) is { } problem)
            {
                return problem;
            }

            // CA-010.1: the parameters fit the version that runs now; the scheduler checks them again at each fire.
            if (flow.ActiveVersionId is not { } active || flows.Version(flow.Id, active, null) is not { } version)
            {
                return Invalid(http, "the flow has no active version");
            }

            var parameters = body["parameters"] as JsonObject ?? [];
            var (_, problems) = RunParameters.Check(version.Content, parameters);
            if (problems.Count > 0)
            {
                return PublicApi.ProblemResult(http, 422, "params.invalid", "The parameters do not match the flow", null, problems);
            }

            var calendarId = Text(body["calendarId"]);
            definition = new ScheduleDefinition(name, body["recurrence"]!.ToJsonString(), Text(body["timeZone"])!, parameters.ToJsonString(), calendarId,
                // A policy applies only to a rule that can land on a non-business day; skip when none is given.
                calendarId is null || Recurrence.Parse(body["recurrence"], out _) is not { UsesPolicy: true } ? null : Text(body["nonBusinessDayPolicy"]) ?? "skip", tolerance);
            return null;
        }

        /// <summary>The calculator of the rule, zone, calendar and policy of a body; a problem result when one of them
        /// is invalid. The rule passes the published schema first (ADR-011), then the scheduler's parser.</summary>
        private IResult? Rule(HttpContext http, JsonObject body, string environmentId, out FireCalculator? calculator)
        {
            calculator = null;
            var recurrence = body["recurrence"];
            var failures = SchemaCatalog.Default.Validator(SchemaCatalog.RecurrenceV1).Validate(recurrence);
            if (failures.Count > 0)
            {
                return RuleInvalid(http, [.. failures.Select(f => (f.InstancePointer, SchemaMessage(f)))]);
            }

            if (Recurrence.Parse(recurrence, out var problems) is not { } rule)
            {
                return RuleInvalid(http, [.. problems.Select(p => (p.Path, p.Message))]);
            }

            var zone = Text(body["timeZone"]);
            if (!ScheduleTimeZones.IsKnown(zone))
            {
                return Invalid(http, "timeZone is a zone of the IANA database, such as America/Sao_Paulo (RNF-007)");
            }

            var calendarId = body["calendarId"] is null ? null : Text(body["calendarId"]);
            if (body["calendarId"] is not null && calendarId is null)
            {
                return Invalid(http, "calendarId is the id of a calendar or null");
            }

            var policy = body["nonBusinessDayPolicy"] is null ? null : Text(body["nonBusinessDayPolicy"]);
            if (body["nonBusinessDayPolicy"] is not null && (policy is null || !ScheduleRules.Policies.Contains(policy)))
            {
                return Invalid(http, "nonBusinessDayPolicy is skip, previous, next or null");
            }

            if (calendarId is not null && (services.Calendars?.ById(calendarId) is not { } calendar || calendar.EnvironmentId != environmentId))
            {
                return Invalid(http, "calendarId names a calendar of the environment");
            }

            if (calendarId is null && (rule.NeedsCalendar || policy is not null))
            {
                return Invalid(http, "businessDays, businessDaysOnly and nonBusinessDayPolicy need a calendar (calendarId)");
            }

            if (calendarId is not null && !rule.UsesPolicy && policy is not null)
            {
                return Invalid(http, "nonBusinessDayPolicy does not apply to a rule that fires only on business days");
            }

            var calculation = rules.Calculate(rule, zone!, calendarId, policy);
            if (calculation.Calculator is null)
            {
                return Invalid(http, calculation.Problem!);
            }

            calculator = calculation.Calculator;
            return null;
        }

        /// <summary>The message of a schema failure, from the keyword and its value, never library text (ADR-011).</summary>
        private static string SchemaMessage(SchemaFailure failure) => failure.Keyword switch
        {
            "required" => "a required member is missing",
            "additionalProperties" => "unknown member",
            "type" => $"the value is not of type {failure.KeywordValue?.ToJsonString()}",
            "enum" => $"the value is not one of {failure.KeywordValue?.ToJsonString()}",
            "pattern" => $"the value does not have the form of {failure.Rule}",
            "oneOf" => $"the rule has exactly one of {failure.KeywordValue?.ToJsonString() ?? "its kinds"}",
            "minimum" or "maximum" => $"the value is out of range ({failure.Keyword} {failure.KeywordValue?.ToJsonString()})",
            "minItems" or "maxItems" or "minLength" or "maxLength" => $"the size is out of range ({failure.Keyword} {failure.KeywordValue?.ToJsonString()})",
            "uniqueItems" => "an item is listed twice",
            _ => $"the value does not satisfy {failure.Keyword}",
        };

        private static IResult RuleInvalid(HttpContext http, List<(string Pointer, string Message)> problems) =>
            PublicApi.ProblemResult(http, 422, "schedule.recurrence_invalid", "The recurrence rule is invalid", null,
                [.. problems.Select(p => (JsonNode)new JsonObject { ["code"] = "schedule.recurrence_invalid", ["path"] = "recurrence" + p.Pointer, ["message"] = p.Message })]);

        /// <summary>The schedule and its flow when the caller sees the flow's folder; null otherwise (404).</summary>
        private (ScheduleRecord Schedule, TriggerFlow Flow)? Visible(ApiPrincipal caller, string scheduleId)
        {
            if (store.Get(scheduleId) is not { } schedule || flows.Flow(schedule.FlowId, null, null) is not { } flow
                || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
            {
                return null;
            }

            return (schedule, flow);
        }

        private JsonObject ScheduleJson(ScheduleRecord schedule, TriggerFlow flow) => new()
        {
            ["id"] = schedule.Id,
            ["environment"] = services.Installation()?.Environments.FirstOrDefault(e => e.Id == schedule.EnvironmentId)?.Name ?? schedule.EnvironmentId,
            ["flowId"] = schedule.FlowId,
            ["flowKey"] = flow.Key,
            ["name"] = schedule.Name,
            ["status"] = schedule.Status,
            ["recurrence"] = JsonNode.Parse(schedule.RecurrenceJson),
            ["timeZone"] = schedule.TimeZone,
            ["parameters"] = JsonNode.Parse(schedule.ParametersJson),
            ["calendarId"] = schedule.CalendarId,
            ["nonBusinessDayPolicy"] = schedule.NonBusinessDayPolicy,
            ["missedFireToleranceMs"] = schedule.MissedFireToleranceMs,
            ["nextFireAt"] = schedule.NextFireAt is { } next ? RunRoutes.Time(next) : null,
            ["nextFireLocal"] = schedule.NextFireAt is { } local ? LocalTime(local, schedule.TimeZone) : null,
            ["lastFireAt"] = schedule.LastFireAt is { } last ? RunRoutes.Time(last) : null,
            ["createdBy"] = schedule.CreatedBy,
            ["createdAt"] = RunRoutes.Time(schedule.CreatedAt),
            ["updatedAt"] = RunRoutes.Time(schedule.UpdatedAt),
            ["version"] = schedule.Version,
        };

        private static string? LocalTime(long at, string zone) => ScheduleTimeZones.IsKnown(zone)
            ? ScheduleTimeZones.Local(DateTimeOffset.FromUnixTimeMilliseconds(at), zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)
            : null;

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

        private static int? Limit(HttpContext http)
        {
            var text = http.Request.Query["limit"].ToString();
            if (text.Length == 0)
            {
                return DefaultLimit;
            }

            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit is >= 1 and <= MaxLimit ? limit : null;
        }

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

        private IResult Denied(HttpContext http, ApiPrincipal caller, string action, string permission, string? targetKind, string? targetId, string environmentId)
        {
            var shared = PlatformDatabase.CurrentTransaction(connection);
            var own = shared is null ? PlatformDatabase.BeginShared(connection) : null;
            try
            {
                audit.Append(new AuditEntry("user", caller.UserId, caller.Username, "authorization.denied", targetKind, targetId, null, environmentId, "api", "denied",
                    http.TraceIdentifier, new JsonObject { ["code"] = "permission.denied", ["permission"] = permission, ["operation"] = action }.ToJsonString()));
                own?.Commit();
            }
            finally
            {
                own?.Dispose();
            }

            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        private void Audit(HttpContext http, ApiPrincipal caller, string action, ScheduleRecord schedule, JsonObject detail) =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, "schedule", schedule.Id, schedule.Name, schedule.EnvironmentId, "api", "allowed",
                http.TraceIdentifier, detail.ToJsonString()));

        private static async Task<JsonObject?> Body(HttpContext http)
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted).ConfigureAwait(false);
            if (buffer.Length > 1024 * 1024)
            {
                return null;
            }

            try
            {
                return JsonNode.Parse(buffer.ToArray()) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        private static string EncodeCursor(string first, string second) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"s1|{first}|{second}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static string[]? DecodeCursor(string cursor)
        {
            if (cursor.Length > 512)
            {
                return null;
            }

            try
            {
                var padded = cursor.Replace('-', '+').Replace('_', '/');
                padded += new string('=', (4 - (padded.Length % 4)) % 4);
                var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split('|');
                return parts.Length == 3 && parts[0] == "s1" ? parts[1..] : null;
            }
            catch (FormatException)
            {
                return null;
            }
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
