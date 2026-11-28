using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Notifications;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Orchestration.Idempotency;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Notifications;
using AutomatRpa.Flow;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the flow routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes. Every use takes its
/// <c>PlatformDatabase.Gate</c>; the audit trail and the step-type manifests work on the same connection, so an
/// audited change and its record commit together (RF-020).</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Clock">The clock.</param>
/// <param name="ProductCulture">The culture of the diagnostics when the caller names none the catalog has
/// (RNF-017: v1 ships pt-BR).</param>
public sealed record FlowRouteServices(SqliteConnection Connection, Func<Installation?> Installation, TimeProvider Clock, CultureInfo ProductCulture)
{
    /// <summary>The audit trail on <see cref="Connection"/>; by default <see cref="AuditTrail"/>.</summary>
    public IAuditTrail? Audit { get; init; }

    /// <summary>The step-type manifests of an environment, for the validator (ADR-005), read on
    /// <see cref="Connection"/>; by default those of <see cref="CatalogStepTypes"/>.</summary>
    public Func<string, IReadOnlyList<string>>? StepTypeManifests { get; init; }

    /// <summary>How long an <c>Idempotency-Key</c> is kept: at least 24 hours (API specification, section 2.6,
    /// provisional).</summary>
    public TimeSpan IdempotencyLifetime { get; init; } = TimeSpan.FromHours(24);
}

/// <summary>The routes of flows and flow versions of the public API (RF-001, RF-016, RF-017, RF-025; API
/// specification, section 4.3). Authorization follows section 2.4: a flow outside the caller's folders answers
/// 404 <c>resource.not_found</c>; a visible one without the permission answers 403 <c>permission.denied</c>, and the
/// refusal is audited. <c>ide.use</c> holds only in development environments (RF-019, RF-026). Every change is
/// written with its audit record and its idempotency key in one transaction (RF-020, CA-017.2).</summary>
public static class FlowRoutes
{
    /// <summary>The header of a response repeated for an idempotency key (API specification, section 2.6).</summary>
    public const string ReplayedHeader = "Idempotent-Replayed";

    /// <summary>The idempotency header.</summary>
    public const string IdempotencyHeader = "Idempotency-Key";

    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1, CA-019.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /flows"] = Identity.Permissions.HistoryView,
        ["GET /folders"] = Identity.Permissions.HistoryView,
        ["POST /flows"] = Identity.Permissions.IdeUse,
        ["POST /flows/validate"] = Identity.Permissions.IdeUse,
        ["GET /flows/{flowId}"] = Identity.Permissions.HistoryView,
        ["GET /flows/{flowId}/settings"] = Identity.Permissions.FlowSettingsManage,
        ["PUT /flows/{flowId}/settings"] = Identity.Permissions.FlowSettingsManage,
        ["GET /flows/{flowId}/notifications"] = Identity.Permissions.FlowSettingsManage,
        ["PUT /flows/{flowId}/notifications"] = Identity.Permissions.FlowSettingsManage,
        ["GET /flows/{flowId}/versions"] = Identity.Permissions.DefinitionRead,
        ["POST /flows/{flowId}/versions"] = Identity.Permissions.IdeUse,
        ["PUT /flows/{flowId}/active-version"] = Identity.Permissions.IdeUse,
        ["POST /flows/{flowId}/revert"] = Identity.Permissions.PromotionApprove,
        ["GET /flow-versions/{versionId}"] = Identity.Permissions.DefinitionRead,
        ["GET /flow-versions/{versionId}/content"] = Identity.Permissions.DefinitionRead,
    };

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, FlowRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/flows", (HttpContext http) => handlers.ListFlows(http));
        api.MapGet("/folders", (HttpContext http) => handlers.ListFolders(http));
        api.MapPost("/flows", Task<IResult> (HttpContext http) => handlers.CreateFlow(http));
        api.MapPost("/flows/validate", Task<IResult> (HttpContext http) => handlers.Validate(http));
        api.MapGet("/flows/{flowId}", (HttpContext http, string flowId) => handlers.GetFlow(http, flowId));
        api.MapGet("/flows/{flowId}/settings", (HttpContext http, string flowId) => handlers.GetSettings(http, flowId));
        api.MapPut("/flows/{flowId}/settings", Task<IResult> (HttpContext http, string flowId) => handlers.PutSettings(http, flowId));
        api.MapGet("/flows/{flowId}/notifications", (HttpContext http, string flowId) => handlers.GetNotifications(http, flowId));
        api.MapPut("/flows/{flowId}/notifications", Task<IResult> (HttpContext http, string flowId) => handlers.PutNotifications(http, flowId));
        api.MapGet("/flows/{flowId}/versions", (HttpContext http, string flowId) => handlers.ListVersions(http, flowId));
        api.MapPost("/flows/{flowId}/versions", Task<IResult> (HttpContext http, string flowId) => handlers.PublishVersion(http, flowId));
        api.MapPut("/flows/{flowId}/active-version", Task<IResult> (HttpContext http, string flowId) => handlers.ActivateVersion(http, flowId));
        api.MapPost("/flows/{flowId}/revert", (HttpContext http, string flowId) => handlers.Revert(http, flowId));
        api.MapGet("/flow-versions/{versionId}", (HttpContext http, string versionId) => handlers.GetVersion(http, versionId, content: false));
        api.MapGet("/flow-versions/{versionId}/content", (HttpContext http, string versionId) => handlers.GetVersion(http, versionId, content: true));
    }

    private sealed class Handlers(FlowRouteServices services)
    {
        private const int DefaultLimit = 50;
        private const int MaxLimit = 200;
        private const int MaxMessage = 500;
        private const int MaxFileName = 255;

        private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");
        private static readonly CultureInfo Portuguese = CultureInfo.GetCultureInfo("pt-BR");

        private readonly SqliteConnection connection = services.Connection;
        private readonly IAuditTrail audit = services.Audit ?? new AuditTrail(services.Connection, services.Clock);
        private readonly Func<string, IReadOnlyList<string>> manifests = services.StepTypeManifests ?? new CatalogStepTypes(services.Connection).Manifests;
        private readonly FlowQueries queries = new(services.Connection);
        private readonly FlowSettingsStore settingsStore = new(services.Connection, services.Clock);
        private readonly Folders folders = new(services.Connection);
        private readonly NotificationRules rules = new(services.Connection);
        private readonly LocalUsers users = new(services.Connection, services.Audit ?? new AuditTrail(services.Connection, services.Clock), services.Clock);
        private readonly IdempotencyKeys keys = new(services.Connection, services.Clock);

        /// <summary>GET /folders (DEC-37, DEC-117; history.view): the folders of the environment the caller sees,
        /// by name; a caller without a role there gets an empty list.</summary>
        public IResult ListFolders(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Environment(http, http.Request.Query["environment"].ToString() is { Length: > 0 } name ? name : null) is not { } environment)
            {
                return EnvironmentProblem(http);
            }

            var visible = VisibleFolders(caller.Roles, environment.Id);
            IReadOnlyList<Folder> rows;
            lock (PlatformDatabase.Gate(connection))
            {
                rows = folders.List(environment.Id);
            }

            return Json(new JsonObject
            {
                ["items"] = new JsonArray([.. rows.Where(f => visible is null || visible.Contains(f.Id))
                    .Select(f => (JsonNode?)new JsonObject { ["id"] = f.Id, ["environment"] = environment.Name, ["name"] = f.Name })]),
            });
        }

        public IResult ListFlows(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            var query = http.Request.Query;
            if (Environment(http, query["environment"].ToString() is { Length: > 0 } name ? name : null) is not { } environment)
            {
                return EnvironmentProblem(http);
            }

            if (Limit(http) is not { } limit)
            {
                return Invalid(http, "limit is an integer from 1 to 200");
            }

            FlowListPosition? after = null;
            if (query["cursor"].ToString() is { Length: > 0 } cursor)
            {
                if (DecodeCursor(cursor, "f") is not [var at, var id] || !long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var createdAt))
                {
                    return Invalid(http, "the cursor is not one this route gave");
                }

                after = new FlowListPosition(createdAt, id);
            }

            var folder = query["folder"].ToString() is { Length: > 0 } f ? f : null;
            var q = query["q"].ToString() is { Length: > 0 } text ? text : null;
            if (q is { Length: > 64 })
            {
                return Invalid(http, "q has at most 64 characters");
            }

            var visible = VisibleFolders(caller.Roles, environment.Id);
            IReadOnlyList<FlowRecord> rows;
            lock (PlatformDatabase.Gate(connection))
            {
                rows = queries.Flows(environment.Id, visible, folder, q, after, limit + 1);
            }

            var page = rows.Take(limit).ToList();
            var next = rows.Count > limit ? EncodeCursor("f", page[^1].CreatedAt.ToString(CultureInfo.InvariantCulture), page[^1].Id) : null;
            return Json(new JsonObject
            {
                ["items"] = new JsonArray([.. page.Select(r => (JsonNode?)FlowJson(r))]),
                ["page"] = new JsonObject { ["limit"] = limit, ["nextCursor"] = next },
            });
        }

        public IResult GetFlow(HttpContext http, string flowId)
        {
            var caller = ApiCaller.Of(http)!;
            FlowRecord? flow;
            lock (PlatformDatabase.Gate(connection))
            {
                flow = queries.Flow(flowId);
            }

            if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
            {
                return NotFound(http);
            }

            http.Response.Headers.ETag = ETag(flow.Version);
            return Json(FlowJson(flow));
        }

        /// <summary>GET /flows/{id}/settings (RF-008; flow.settings.manage): the flow's runtime settings, the
        /// defaults when none were set, with their version as the ETag (0 before the first change).</summary>
        public IResult GetSettings(HttpContext http, string flowId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (PlatformDatabase.Gate(connection))
            {
                var flow = queries.Flow(flowId);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.FlowSettingsManage, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, "flow.settings.read", Identity.Permissions.FlowSettingsManage, "flow", flow.Id, flow.Key, flow.EnvironmentId);
                }

                var state = settingsStore.Read(flow.Id);
                http.Response.Headers.ETag = ETag(state.Version);
                return Json(SettingsJson(state.Settings));
            }
        }

        /// <summary>PUT /flows/{id}/settings (RF-008; flow.settings.manage, audited <c>flow.settings.update</c>):
        /// replaces the settings. A field left out takes its default (no limit, policy <c>queue</c>, no maximum wait,
        /// priority <c>normal</c>). <c>If-Match</c>, when sent, must be the current ETag; a stale one is a 412.</summary>
        public async Task<IResult> PutSettings(HttpContext http, string flowId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Reach(http, caller, flowId, Identity.Permissions.FlowSettingsManage, "flow.settings.update") is { } unreachable)
            {
                return unreachable;
            }

            if (await Body(http).ConfigureAwait(false) is not { } request)
            {
                return Malformed(http);
            }

            if (Settings(request.Body) is not { } settings)
            {
                return Invalid(http,
                    "maxConcurrentRuns is an integer from 1 or null, overlapPolicy is allow, queue or drop, maxQueueWaitMs is an integer from 1 or null, defaultPriority is high, normal or low");
            }

            long? expected = null;
            if (http.Request.Headers.IfMatch.ToString() is { Length: > 0 } ifMatch)
            {
                if (!long.TryParse(ifMatch.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
                {
                    return Stale(http);
                }

                expected = version;
            }

            lock (PlatformDatabase.Gate(connection))
            {
                var flow = queries.Flow(flowId);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.FlowSettingsManage, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, "flow.settings.update", Identity.Permissions.FlowSettingsManage, "flow", flow.Id, flow.Key, flow.EnvironmentId);
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                var before = settingsStore.Read(flow.Id);
                if (settingsStore.Write(flow.Id, settings, expected, caller.Username) is not { } after)
                {
                    return Stale(http);
                }

                Audit(http, caller, "flow.settings.update", "flow", flow.Id, flow.Key, flow.EnvironmentId, "allowed",
                    new JsonObject { ["before"] = SettingsJson(before.Settings), ["after"] = SettingsJson(after.Settings), ["version"] = after.Version });
                transaction.Commit();
                http.Response.Headers.ETag = ETag(after.Version);
                return Json(SettingsJson(after.Settings));
            }
        }

        /// <summary>GET /flows/{id}/notifications (RF-015, DEC-43; flow.settings.manage): who is told by mail when a run
        /// of the flow fails or expires, or a fire of its schedules is missed. A user shows whether it has an address,
        /// never the address itself.</summary>
        public IResult GetNotifications(HttpContext http, string flowId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (PlatformDatabase.Gate(connection))
            {
                var flow = queries.Flow(flowId);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.FlowSettingsManage, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, "flow.notifications.read", Identity.Permissions.FlowSettingsManage, "flow", flow.Id, flow.Key, flow.EnvironmentId);
                }

                return Json(NotificationsJson(rules.Of(flow.Id)));
            }
        }

        /// <summary>PUT /flows/{id}/notifications (RF-015, DEC-43; flow.settings.manage, audited
        /// <c>flow.notifications.update</c>): replaces the rules. Each rule names an event and a user of the
        /// installation; an Active Directory group (<c>groupSid</c>) comes with the directory (M7) and is refused.</summary>
        public async Task<IResult> PutNotifications(HttpContext http, string flowId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Reach(http, caller, flowId, Identity.Permissions.FlowSettingsManage, "flow.notifications.update") is { } unreachable)
            {
                return unreachable;
            }

            if (await Body(http).ConfigureAwait(false) is not { } request)
            {
                return Malformed(http);
            }

            if (request.Body.Any(p => p.Key != "rules") || request.Body["rules"] is not JsonArray list || list.Count > NotificationRules.MaxRules)
            {
                return Invalid(http, $"the body is {{\"rules\": [...]}} with at most {NotificationRules.MaxRules} rules");
            }

            var wanted = new List<(NotificationEvent Event, string UserId)>();
            foreach (var item in list)
            {
                if (item is JsonObject rule && rule.ContainsKey("groupSid"))
                {
                    return PublicApi.ProblemResult(http, 422, "notification.groups_not_supported",
                        "Notifications to directory groups come with the Active Directory integration", null);
                }

                if (item is not JsonObject r || r.Any(p => p.Key is not ("event" or "userId"))
                    || NotificationEvents.Parse(r["event"] is JsonValue e && e.TryGetValue<string>(out var code) ? code : null) is not { } notice
                    || r["userId"] is not JsonValue u || !u.TryGetValue<string>(out var userId) || string.IsNullOrWhiteSpace(userId))
                {
                    return Invalid(http, "a rule is {\"event\": \"run_failed\" | \"run_expired\" | \"schedule_missed\", \"userId\": \"...\"}");
                }

                wanted.Add((notice, userId));
            }

            lock (PlatformDatabase.Gate(connection))
            {
                var flow = queries.Flow(flowId);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.FlowSettingsManage, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, "flow.notifications.update", Identity.Permissions.FlowSettingsManage, "flow", flow.Id, flow.Key, flow.EnvironmentId);
                }

                if (wanted.FirstOrDefault(w => users.Find(w.UserId) is null) is { UserId: { } unknown })
                {
                    return PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", $"there is no user {unknown}");
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                var before = rules.Of(flow.Id);
                var after = rules.Replace(flow.Id, wanted.Select(w => new NotificationRule(w.Event, w.UserId)));
                Audit(http, caller, "flow.notifications.update", "flow", flow.Id, flow.Key, flow.EnvironmentId, "allowed",
                    new JsonObject { ["before"] = RulesAudit(before), ["after"] = RulesAudit(after) });
                transaction.Commit();
                return Json(NotificationsJson(after));
            }
        }

        private JsonObject NotificationsJson(IReadOnlyList<NotificationRule> list) => new()
        {
            ["rules"] = new JsonArray([.. list.Select(r =>
            {
                var user = users.Find(r.UserId);
                return (JsonNode)new JsonObject
                {
                    ["event"] = NotificationEvents.Code(r.Event),
                    ["userId"] = r.UserId,
                    ["username"] = user?.Username,
                    ["displayName"] = user?.DisplayName,
                    ["hasEmail"] = user?.Email is not null,
                };
            })]),
        };

        // The audit record names users by id, never by address (RNF-016).
        private static JsonArray RulesAudit(IReadOnlyList<NotificationRule> list) =>
            [.. list.Select(r => (JsonNode)new JsonObject { ["event"] = NotificationEvents.Code(r.Event), ["userId"] = r.UserId })];

        /// <summary>The settings of a PUT body, or null when a value is out of its range or a field is unknown.</summary>
        private static FlowSettingsRecord? Settings(JsonObject body)
        {
            string[] known = ["maxConcurrentRuns", "overlapPolicy", "maxQueueWaitMs", "defaultPriority"];
            if (body.Any(p => !known.Contains(p.Key, StringComparer.Ordinal)))
            {
                return null;
            }

            static bool Positive(JsonNode? node, out long? value)
            {
                value = null;
                if (node is null)
                {
                    return true;
                }

                if (node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<long>(out var n) && n >= 1)
                {
                    value = n;
                    return true;
                }

                return false;
            }

            if (!Positive(body["maxConcurrentRuns"], out var limit) || !Positive(body["maxQueueWaitMs"], out var wait))
            {
                return null;
            }

            var defaults = FlowSettingsRecord.Defaults;
            var policy = body.ContainsKey("overlapPolicy") ? Text(body, "overlapPolicy") : defaults.OverlapPolicy;
            var priority = body.ContainsKey("defaultPriority") ? Text(body, "defaultPriority") : defaults.DefaultPriority;
            if (policy is null || !FlowSettingsStore.OverlapPolicies.Contains(policy) || priority is null || !FlowSettingsStore.Priorities.Contains(priority))
            {
                return null;
            }

            return new FlowSettingsRecord(limit, policy, wait, priority);
        }

        private static JsonObject SettingsJson(FlowSettingsRecord settings) => new()
        {
            ["maxConcurrentRuns"] = settings.MaxConcurrentRuns,
            ["overlapPolicy"] = settings.OverlapPolicy,
            ["maxQueueWaitMs"] = settings.MaxQueueWaitMs,
            ["defaultPriority"] = settings.DefaultPriority,
        };

        private static IResult Stale(HttpContext http) =>
            PublicApi.ProblemResult(http, 412, "concurrency.stale", "The resource changed since the given version", null);

        public async Task<IResult> CreateFlow(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } request)
            {
                return Malformed(http);
            }

            var (body, raw) = request;
            if (Text(body, "folderId") is not { } folderId || Text(body, "content") is not { } content)
            {
                return Invalid(http, "folderId and content are required");
            }

            if (Text(body, "message") is { Length: > MaxMessage })
            {
                return Invalid(http, "message has at most 500 characters");
            }

            if (Environment(http, Text(body, "environment")) is not { } environment)
            {
                return EnvironmentProblem(http);
            }

            if (Key(http, out var key) is { } badKey)
            {
                return badKey;
            }

            lock (PlatformDatabase.Gate(connection))
            {
                var folder = folders.Find(folderId);
                if (folder is null || folder.EnvironmentId != environment.Id || !Identity.Permissions.Sees(caller.Roles, environment.Id, folder.Id))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.IdeUse, environment.Id, folder.Id))
                {
                    return Denied(http, caller, "flow.create", Identity.Permissions.IdeUse, "folder", folder.Id, folder.Name, environment.Id);
                }

                var catalog = Catalog(environment.Id);
                using var transaction = PlatformDatabase.BeginShared(connection);
                var claim = key is null ? null : new IdempotencyClaim($"user:{caller.UserId}:flows.create", key, RequestHash("createFlow", null, raw),
                    services.IdempotencyLifetime);
                string? earlier;
                try
                {
                    earlier = claim is null ? null : keys.Claimed(claim, transaction);
                }
                catch (IdempotencyKeyReusedException)
                {
                    return Reused(http);
                }

                if (earlier is not null)
                {
                    var replayed = queries.Flow(earlier);
                    return Replay(http, replayed is null ? null : FlowJson(replayed), replayed?.Version);
                }

                var publication = new FlowPublisher(connection, catalog, services.Clock, new EnvironmentKinds(connection)).Publish(new FlowPublishRequest(
                    environment.Id, folder.Id, string.Empty, Encoding.UTF8.GetBytes(content), caller.CsrfToken is null ? FlowOrigin.Api : FlowOrigin.Ide, caller.Username, Text(body, "message"),
                    FlowPublishTarget.NewFlow));
                if (publication.Diagnostics.Count > 0)
                {
                    return FlowInvalid(http, publication.Diagnostics);
                }

                if (publication.Refusal is not null)
                {
                    return PublicApi.ProblemResult(http, 409, "resource.name_taken", "A flow with this key exists in the environment", null);
                }

                if (claim is not null)
                {
                    keys.Record(claim, "flow", publication.FlowId!, transaction);
                }

                Audit(http, caller, "flow.create", "flow", publication.FlowId, publication.FlowKey, environment.Id, "allowed", new JsonObject
                {
                    ["folderId"] = folder.Id,
                    ["versionId"] = publication.VersionId,
                    ["versionNumber"] = publication.VersionNumber,
                    ["contentHash"] = publication.ContentHash,
                });
                var created = queries.Flow(publication.FlowId!)!;
                transaction.Commit();
                http.Response.Headers.Location = $"{PublicApi.Prefix}/flows/{created.Id}";
                http.Response.Headers.ETag = ETag(created.Version);
                return Json(FlowJson(created), 201);
            }
        }

        public async Task<IResult> Validate(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } request)
            {
                return Malformed(http);
            }

            var body = request.Body;
            if (Text(body, "content") is not { } content)
            {
                return Invalid(http, "content is required");
            }

            var fileName = Text(body, "fileName");
            if (fileName is { Length: > MaxFileName })
            {
                return Invalid(http, "fileName has at most 255 characters");
            }

            if (Environment(http, Text(body, "environment")) is not { } environment)
            {
                return EnvironmentProblem(http);
            }

            IStepTypeCatalog catalog;
            lock (PlatformDatabase.Gate(connection))
            {
                // A folder grant is enough: validating reads nothing of any folder.
                if (!caller.Roles.Any(g => Identity.Permissions.Allows([g], Identity.Permissions.IdeUse, environment.Id, g.FolderId)))
                {
                    return Denied(http, caller, "flow.validate", Identity.Permissions.IdeUse, null, null, null, environment.Id);
                }

                catalog = Catalog(environment.Id);
            }

            var result = new FlowValidator(catalog).Validate(fileName ?? string.Empty, Encoding.UTF8.GetBytes(content));
            return Json(new JsonObject
            {
                ["valid"] = result.IsValid,
                ["diagnostics"] = Diagnostics(http, result.Diagnostics),
                ["contentHash"] = result.ContentHash,
            });
        }

        public IResult ListVersions(HttpContext http, string flowId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Limit(http) is not { } limit)
            {
                return Invalid(http, "limit is an integer from 1 to 200");
            }

            int? before = null;
            if (http.Request.Query["cursor"].ToString() is { Length: > 0 } cursor)
            {
                if (DecodeCursor(cursor, "v") is not [var number, var cursorFlow] || cursorFlow != flowId
                    || !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                {
                    return Invalid(http, "the cursor is not one this route gave");
                }

                before = parsed;
            }

            IReadOnlyList<FlowVersionRecord> rows;
            lock (PlatformDatabase.Gate(connection))
            {
                var flow = queries.Flow(flowId);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.DefinitionRead, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, "flow.version.list", Identity.Permissions.DefinitionRead, "flow", flow.Id, flow.Key, flow.EnvironmentId);
                }

                rows = queries.Versions(flowId, before, limit + 1);
            }

            var page = rows.Take(limit).ToList();
            var next = rows.Count > limit ? EncodeCursor("v", page[^1].Number.ToString(CultureInfo.InvariantCulture), flowId) : null;
            return Json(new JsonObject
            {
                ["items"] = new JsonArray([.. page.Select(v => (JsonNode?)VersionJson(v, summary: true))]),
                ["page"] = new JsonObject { ["limit"] = limit, ["nextCursor"] = next },
            });
        }

        public async Task<IResult> PublishVersion(HttpContext http, string flowId)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } request)
            {
                return Malformed(http);
            }

            var (body, raw) = request;
            if (Text(body, "content") is not { } content)
            {
                return Invalid(http, "content is required");
            }

            if (Text(body, "message") is { Length: > MaxMessage })
            {
                return Invalid(http, "message has at most 500 characters");
            }

            if (Key(http, out var key) is { } badKey)
            {
                return badKey;
            }

            lock (PlatformDatabase.Gate(connection))
            {
                var flow = queries.Flow(flowId);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.IdeUse, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, "flow.version.create", Identity.Permissions.IdeUse, "flow", flow.Id, flow.Key, flow.EnvironmentId);
                }

                var catalog = Catalog(flow.EnvironmentId);
                using var transaction = PlatformDatabase.BeginShared(connection);
                var claim = key is null ? null : new IdempotencyClaim($"user:{caller.UserId}:flows.versions.create", key,
                    RequestHash("publishFlowVersion", flow.Id, raw), services.IdempotencyLifetime);
                string? earlier;
                try
                {
                    earlier = claim is null ? null : keys.Claimed(claim, transaction);
                }
                catch (IdempotencyKeyReusedException)
                {
                    return Reused(http);
                }

                if (earlier is not null)
                {
                    var replayed = queries.Version(earlier);
                    return Replay(http, replayed is null ? null : VersionJson(replayed, summary: false), null);
                }

                var publication = new FlowPublisher(connection, catalog, services.Clock, new EnvironmentKinds(connection)).Publish(new FlowPublishRequest(
                    flow.EnvironmentId, flow.FolderId, flow.Key + ".flow.yaml", Encoding.UTF8.GetBytes(content), caller.CsrfToken is null ? FlowOrigin.Api : FlowOrigin.Ide, caller.Username,
                    Text(body, "message"), FlowPublishTarget.ExistingFlow, flow.Id));
                if (publication.Diagnostics.Count > 0)
                {
                    return FlowInvalid(http, publication.Diagnostics);
                }

                if (publication.Refusal is not null)
                {
                    return Invalid(http, "the id of the document is not the key of this flow");
                }

                if (claim is not null)
                {
                    keys.Record(claim, "flow_version", publication.VersionId!, transaction);
                }

                if (publication.Created)
                {
                    Audit(http, caller, "flow.version.create", "flow_version", publication.VersionId, $"{flow.Key}@{publication.VersionNumber}", flow.EnvironmentId,
                        "allowed", new JsonObject
                        {
                            ["flowId"] = flow.Id,
                            ["versionNumber"] = publication.VersionNumber,
                            ["contentHash"] = publication.ContentHash,
                        });
                }

                var version = queries.Version(publication.VersionId!)!;
                transaction.Commit();
                if (publication.Created)
                {
                    http.Response.Headers.Location = $"{PublicApi.Prefix}/flow-versions/{version.Id}";
                }

                return Json(VersionJson(version, summary: false), publication.Created ? 201 : 200);
            }
        }

        /// <summary>POST /flows/{id}/revert (CA-027.5; promotion.approve): reactivates, in one operation, the
        /// version that was active before the current one, audited with both versions. An optional <c>If-Match</c>
        /// with the flow's ETag guards against a change in between; a flow with no earlier active version answers
        /// 409 <c>flow.no_previous_version</c>.</summary>
        public IResult Revert(HttpContext http, string flowId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Reach(http, caller, flowId, Identity.Permissions.PromotionApprove, "flow.version.revert") is { } unreachable)
            {
                return unreachable;
            }

            long? expected = null;
            var ifMatch = http.Request.Headers.IfMatch.ToString();
            if (ifMatch.Length > 0 && ifMatch != "*")
            {
                if (!long.TryParse(ifMatch.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var given))
                {
                    return PublicApi.ProblemResult(http, 412, "concurrency.stale", "The flow changed since it was read", null);
                }

                expected = given;
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                var before = queries.Flow(flowId)!;
                if (expected is { } wanted && wanted != before.Version)
                {
                    return PublicApi.ProblemResult(http, 412, "concurrency.stale", "The flow changed since it was read", null);
                }

                if (new Promotions(connection, services.Clock).Revert(flowId, caller.Username, expected) is not { } reverted)
                {
                    return PublicApi.ProblemResult(http, 409, "flow.no_previous_version", "The flow has no earlier active version", null);
                }

                var flow = queries.Flow(flowId)!;
                Audit(http, caller, "flow.version.revert", "flow", flow.Id, flow.Key, flow.EnvironmentId, "allowed", new JsonObject
                {
                    ["versionId"] = reverted.Reactivated,
                    ["versionNumber"] = flow.ActiveVersion?.Number,
                    ["replacedVersionId"] = reverted.Replaced,
                    ["replacedVersionNumber"] = before.ActiveVersion?.Number,
                    ["before"] = before.Version,
                    ["after"] = flow.Version,
                });
                transaction.Commit();
                http.Response.Headers.ETag = ETag(flow.Version);
                return Json(FlowJson(flow));
            }
        }

        /// <summary>PUT /flows/{id}/active-version (RF-027; ide.use): activates a saved version of the flow, in
        /// development only; production activates through promotion. <c>If-Match</c> with the flow's ETag is
        /// required. Activating the active version changes nothing and is not audited again.</summary>
        public async Task<IResult> ActivateVersion(HttpContext http, string flowId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Reach(http, caller, flowId, Identity.Permissions.IdeUse, "flow.version.activate") is { } unreachable)
            {
                return unreachable;
            }

            if (await Body(http).ConfigureAwait(false) is not { } request)
            {
                return Malformed(http);
            }

            if (Text(request.Body, "versionId") is not { Length: 36 } versionId || !Guid.TryParseExact(versionId, "D", out _))
            {
                return Invalid(http, "versionId is the id of a version of this flow");
            }

            var ifMatch = http.Request.Headers.IfMatch.ToString();
            if (ifMatch.Length == 0)
            {
                return PublicApi.ProblemResult(http, 428, "concurrency.required", "If-Match is required", null);
            }

            if (!long.TryParse(ifMatch.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var expected))
            {
                return PublicApi.ProblemResult(http, 412, "concurrency.stale", "The flow changed since it was read", null);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                var outcome = new FlowPublisher(connection, new InMemoryStepTypeCatalog([]), services.Clock, new EnvironmentKinds(connection)).Activate(flowId, versionId, expected, caller.Username);
                switch (outcome)
                {
                    case FlowActivation.NotFound:
                        return NotFound(http);
                    case FlowActivation.NotOfFlow:
                        return Invalid(http, "versionId is the id of a version of this flow");
                    case FlowActivation.Stale:
                        return PublicApi.ProblemResult(http, 412, "concurrency.stale", "The flow changed since it was read", null);
                    case FlowActivation.NotDevelopment:
                        return PublicApi.ProblemResult(http, 409, "flow.activation_requires_promotion", "Outside development a version is activated by promotion", null);
                    case FlowActivation.Activated:
                        var activated = queries.Flow(flowId)!;
                        Audit(http, caller, "flow.version.activate", "flow", activated.Id, activated.Key, activated.EnvironmentId, "allowed", new JsonObject
                        {
                            ["versionId"] = versionId,
                            ["versionNumber"] = activated.ActiveVersion?.Number,
                            ["before"] = expected,
                            ["after"] = activated.Version,
                        });
                        break;
                    default:
                        break;
                }

                var flow = queries.Flow(flowId)!;
                transaction.Commit();
                http.Response.Headers.ETag = ETag(flow.Version);
                return Json(FlowJson(flow));
            }
        }

        public IResult GetVersion(HttpContext http, string versionId, bool content)
        {
            var caller = ApiCaller.Of(http)!;
            FlowVersionRecord? version;
            lock (PlatformDatabase.Gate(connection))
            {
                version = queries.Version(versionId);
                var flow = version is null ? null : queries.Flow(version.FlowId);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.DefinitionRead, flow.EnvironmentId, flow.FolderId))
                {
                    return Denied(http, caller, content ? "flow.version.download" : "flow.version.read", Identity.Permissions.DefinitionRead, "flow_version",
                        version!.Id, $"{flow.Key}@{version.Number}", flow.EnvironmentId);
                }

                if (!content)
                {
                    return Json(VersionJson(version!, summary: false));
                }

                // Every download is audited (RNF-016; API security, flow.version.download).
                using var transaction = PlatformDatabase.BeginShared(connection);
                Audit(http, caller, "flow.version.download", "flow_version", version!.Id, $"{flow.Key}@{version.Number}", flow.EnvironmentId, "allowed",
                    new JsonObject { ["flowId"] = flow.Id, ["contentHash"] = version.ContentHash });
                transaction.Commit();
                http.Response.Headers.ContentDisposition = $"attachment; filename=\"{flow.Key}.flow.yaml\"";
                return Results.Text(version.Content!, "text/yaml; charset=utf-8", Encoding.UTF8);
            }
        }

        /// <summary>The environment a list or a creation works on (API specification, section 2.2): named by the
        /// caller, required in mixed mode and implied otherwise.</summary>
        private InstallationEnvironment? Environment(HttpContext http, string? name)
        {
            var installation = services.Installation();
            if (installation is null)
            {
                return null;
            }

            if (name is null)
            {
                return installation.Mode == "mixed" || installation.Environments.Count != 1 ? null : installation.Environments[0];
            }

            return installation.Environments.FirstOrDefault(e => e.Name == name);
        }

        private static IResult EnvironmentProblem(HttpContext http) =>
            Invalid(http, "environment names an environment of the installation; it is required in mixed mode");

        private string EnvironmentName(string environmentId) =>
            services.Installation()?.Environments.FirstOrDefault(e => e.Id == environmentId)?.Name ?? environmentId;

        /// <summary>The folders of <paramref name="environmentId"/> the caller sees; null when it sees all of them.</summary>
        private static List<string>? VisibleFolders(IReadOnlyList<RoleGrant> roles, string environmentId)
        {
            if (roles.Any(g => g.EnvironmentId == environmentId && g.FolderId is null && Identity.Permissions.Allows([g], Identity.Permissions.HistoryView, environmentId, null)))
            {
                return null;
            }

            return [.. roles.Where(g => g.EnvironmentId == environmentId && g.FolderId is not null)
                .Select(g => g.FolderId!).Distinct(StringComparer.Ordinal).Where(f => Identity.Permissions.Sees(roles, environmentId, f))];
        }

        private InMemoryStepTypeCatalog Catalog(string environmentId) => new([.. manifests(environmentId).Select(StepTypeManifest.Parse)]);

        private static int? Limit(HttpContext http)
        {
            var text = http.Request.Query["limit"].ToString();
            if (text.Length == 0)
            {
                return DefaultLimit;
            }

            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit is >= 1 and <= MaxLimit ? limit : null;
        }

        private static IResult? Key(HttpContext http, out string? key)
        {
            key = http.Request.Headers[IdempotencyHeader].ToString() is { Length: > 0 } given ? given : null;
            return key is { Length: < 8 or > 128 } ? Invalid(http, "Idempotency-Key has 8 to 128 characters") : null;
        }

        private static string RequestHash(string operation, string? resource, byte[] body)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes($"{operation}\n{resource}\n"));
            hash.AppendData(body);
            return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        private static async Task<(JsonObject Body, byte[] Raw)?> Body(HttpContext http)
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted).ConfigureAwait(false);
            var raw = buffer.ToArray();
            try
            {
                return JsonNode.Parse(raw) is JsonObject body ? (body, raw) : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? Text(JsonObject body, string name) =>
            body[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        private static string EncodeCursor(string kind, string first, string second) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{kind}1|{first}|{second}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static string[]? DecodeCursor(string cursor, string kind)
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
                return parts.Length == 3 && parts[0] == kind + "1" ? parts[1..] : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static string ETag(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

        private static string Time(long unixMs) =>
            DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        private JsonObject FlowJson(FlowRecord flow)
        {
            var json = new JsonObject
            {
                ["id"] = flow.Id,
                ["key"] = flow.Key,
                ["environment"] = EnvironmentName(flow.EnvironmentId),
                ["folderId"] = flow.FolderId,
                ["description"] = flow.Description,
                ["activeVersion"] = flow.ActiveVersion is null ? null : VersionJson(flow.ActiveVersion, summary: true),
            };
            if (flow.Settings is { } settings)
            {
                json["settings"] = new JsonObject
                {
                    ["maxConcurrentRuns"] = settings.MaxConcurrentRuns,
                    ["overlapPolicy"] = settings.OverlapPolicy,
                    ["maxQueueWaitMs"] = settings.MaxQueueWaitMs,
                    ["defaultPriority"] = settings.DefaultPriority,
                };
            }

            json["archivedAt"] = flow.ArchivedAt is { } archived ? Time(archived) : null;
            json["version"] = flow.Version;
            return json;
        }

        private static JsonObject VersionJson(FlowVersionRecord version, bool summary)
        {
            var json = new JsonObject
            {
                ["id"] = version.Id,
                ["number"] = version.Number,
                ["contentHash"] = version.ContentHash,
                ["origin"] = version.Origin,
                ["createdBy"] = version.CreatedBy,
                ["createdAt"] = Time(version.CreatedAt),
            };
            if (!summary)
            {
                json["flowId"] = version.FlowId;
                json["message"] = version.Message;
                if (version.Content is not null)
                {
                    json["content"] = version.Content;
                }
            }

            return json;
        }

        /// <summary>The diagnostics as <c>Diagnostic</c> objects, with the message of the platform catalog in the
        /// caller's culture (CA-001.2, ADR-011), never library text.</summary>
        private JsonArray Diagnostics(HttpContext http, IEnumerable<FlowDiagnostic> diagnostics)
        {
            var culture = CultureOf(http);
            return [.. diagnostics.Select(d =>
            {
                var json = new JsonObject { ["code"] = d.Code, ["message"] = DiagnosticMessages.Format(d, culture) };
                if (d.File.Length > 0)
                {
                    json["file"] = d.File;
                }

                json["line"] = d.Line;
                json["column"] = d.Column;
                json["path"] = d.Path;
                return (JsonNode?)json;
            })];
        }

        /// <summary>The caller's culture: the first language of <c>Accept-Language</c> the catalog has (pt-BR or
        /// English), else the product's.</summary>
        private CultureInfo CultureOf(HttpContext http)
        {
            foreach (var language in http.Request.GetTypedHeaders().AcceptLanguage.OrderByDescending(l => l.Quality ?? 1))
            {
                var tag = language.Value.Value ?? string.Empty;
                if (tag.StartsWith("pt", StringComparison.OrdinalIgnoreCase))
                {
                    return Portuguese;
                }

                if (tag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                {
                    return English;
                }
            }

            return services.ProductCulture;
        }

        private IResult FlowInvalid(HttpContext http, IReadOnlyList<FlowDiagnostic> diagnostics) =>
            PublicApi.ProblemResult(http, 422, "flow.invalid", "The flow document is invalid", null, Diagnostics(http, diagnostics));

        private static IResult Invalid(HttpContext http, string detail) =>
            PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

        private static IResult Malformed(HttpContext http) =>
            PublicApi.ProblemResult(http, 400, "request.malformed", "The body is not a JSON object", null);

        private static IResult NotFound(HttpContext http) => PublicApi.ProblemResult(http, 404, "resource.not_found", "Not found", null);

        private static IResult Reused(HttpContext http) =>
            PublicApi.ProblemResult(http, 422, "idempotency_key_reused", "The Idempotency-Key was used with another request", null);

        private static IResult Replay(HttpContext http, JsonObject? resource, long? version)
        {
            if (resource is null)
            {
                return NotFound(http);
            }

            http.Response.Headers[ReplayedHeader] = "true";
            if (version is { } v)
            {
                http.Response.Headers.ETag = ETag(v);
            }

            return Json(resource);
        }

        /// <summary>The flow and the permission, checked before a body is judged (API specification, section 2.4):
        /// 404 for a flow out of reach, 403 audited without <paramref name="permission"/>; null when the change may go
        /// on. The change checks both again under the gate.</summary>
        private IResult? Reach(HttpContext http, ApiPrincipal caller, string flowId, string permission, string action)
        {
            lock (PlatformDatabase.Gate(connection))
            {
                var flow = queries.Flow(flowId);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId))
                {
                    return NotFound(http);
                }

                return Identity.Permissions.Allows(caller.Roles, permission, flow.EnvironmentId, flow.FolderId)
                    ? null
                    : Denied(http, caller, action, permission, "flow", flow.Id, flow.Key, flow.EnvironmentId);
            }
        }

        /// <summary>Refuses a visible resource without the permission: 403, audited as <c>authorization.denied</c>
        /// (API specification, section 2.4, rules 4 and 5; api-security.md). The one-minute aggregation of repeated
        /// refusals is common middleware, not delivered yet. Called under the gate.</summary>
        private IResult Denied(
            HttpContext http, ApiPrincipal caller, string action, string permission, string? targetKind, string? targetId, string? targetLabel, string environmentId)
        {
            var shared = PlatformDatabase.CurrentTransaction(connection);
            var own = shared is null ? PlatformDatabase.BeginShared(connection) : null;
            try
            {
                // The common refusal action of the API security contract; the refused route action is in the detail.
                Audit(http, caller, "authorization.denied", targetKind, targetId, targetLabel, environmentId, "denied",
                    new JsonObject { ["code"] = "permission.denied", ["permission"] = permission, ["operation"] = action });
                own?.Commit();
            }
            finally
            {
                own?.Dispose();
            }

            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        private void Audit(
            HttpContext http, ApiPrincipal caller, string action, string? targetKind, string? targetId, string? targetLabel, string environmentId, string result,
            JsonObject detail) =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, targetKind, targetId, targetLabel, environmentId, "api", result,
                http.TraceIdentifier, detail.ToJsonString()));

        private static IResult Json(JsonObject body, int status = 200) =>
            Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, status);
    }
}
