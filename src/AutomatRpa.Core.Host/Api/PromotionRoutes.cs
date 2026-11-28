using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Catalog.Libraries;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Orchestration.Idempotency;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Vault;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the promotion routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes. Every use takes its
/// <c>PlatformDatabase.Gate</c>; the audit trail works on the same connection, so a decision and its record commit
/// together (RF-020).</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="DataDirectory">The data folder, where the files of the step types are kept.</param>
/// <param name="Clock">The clock.</param>
public sealed record PromotionRouteServices(SqliteConnection Connection, Func<Installation?> Installation, string DataDirectory, TimeProvider Clock)
{
    /// <summary>How long an <c>Idempotency-Key</c> is kept (API specification, section 2.6, provisional).</summary>
    public TimeSpan IdempotencyLifetime { get; init; } = TimeSpan.FromHours(24);
}

/// <summary>The internal promotion of mixed mode (RF-027; API specification, section 4.8): a Developer asks to take
/// a tested development version to production (<c>promotion.request</c>), an Approver of production approves or
/// rejects it (<c>promotion.approve</c>, CA-027.1) and the requester may withdraw it. Before the request and again
/// before the approval, the version is checked against production: every library its step types need in the
/// catalog, every credential it names registered there, every subflow it calls there with the same content, and
/// no other content under its step types' versions; a failed check answers 409 <c>promotion.validation_failed</c>
/// with the list (CA-027.3). The approval copies the step types production lacks and the version itself, with the
/// same content, hash and number (CA-027.4, DEC-139), and makes it active. Self-approval is allowed and audited
/// unless the local CLI turned it off (DEC-27, DEC-53).</summary>
public static class PromotionRoutes
{
    private const int MaxNote = 500;
    private const int MaxBody = 64 * 1024;
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1,
    /// CA-019.1). Withdrawing is the requester's, who holds <c>promotion.request</c>.</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /promotions"] = Identity.Permissions.DefinitionRead,
        ["POST /promotions"] = Identity.Permissions.PromotionRequest,
        ["GET /promotions/{promotionId}"] = Identity.Permissions.DefinitionRead,
        ["POST /promotions/{promotionId}/approve"] = Identity.Permissions.PromotionApprove,
        ["POST /promotions/{promotionId}/reject"] = Identity.Permissions.PromotionApprove,
        ["POST /promotions/{promotionId}/withdraw"] = Identity.Permissions.PromotionRequest,
    };

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, PromotionRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/promotions", (HttpContext http) => handlers.List(http));
        api.MapPost("/promotions", Task<IResult> (HttpContext http) => handlers.Create(http));
        api.MapGet("/promotions/{promotionId}", (HttpContext http, string promotionId) => handlers.Get(http, promotionId));
        api.MapPost("/promotions/{promotionId}/approve", Task<IResult> (HttpContext http, string promotionId) => handlers.Approve(http, promotionId));
        api.MapPost("/promotions/{promotionId}/reject", Task<IResult> (HttpContext http, string promotionId) => handlers.Close(http, promotionId, "rejected"));
        api.MapPost("/promotions/{promotionId}/withdraw", Task<IResult> (HttpContext http, string promotionId) => handlers.Close(http, promotionId, "withdrawn"));
    }

    /// <summary>A step type version the target environment lacks, copied at the approval.</summary>
    private sealed record StepTypeCopy(string Name, string Version);

    /// <summary>The outcome of the RF-027 checks: what was checked, what failed, and the step types to copy.</summary>
    private sealed record Validation(JsonObject Checked, JsonArray Errors, IReadOnlyList<StepTypeCopy> Copies);

    /// <summary>The source of a request: the tested version and its flow.</summary>
    /// <summary>The version a request promotes: the tested one of the source environment, or, for a request of an
    /// imported package (<paramref name="Imported"/>), the version already in the target.</summary>
    private sealed record Source(FlowRecord Flow, FlowVersionRecord Version, bool Imported = false);

    private sealed class Handlers(PromotionRouteServices services)
    {
        private readonly SqliteConnection connection = services.Connection;
        private readonly AuditTrail audit = new(services.Connection, services.Clock);
        private readonly FlowQueries queries = new(services.Connection);
        private readonly Promotions promotions = new(services.Connection, services.Clock);
        private readonly Folders folders = new(services.Connection);
        private readonly IdempotencyKeys keys = new(services.Connection, services.Clock);
        private readonly LibraryCatalog catalog = new(services.Connection, services.DataDirectory, new AuditTrail(services.Connection, services.Clock), services.Clock);

        private LibraryCatalog Catalog => catalog;

        private StepTypeStore StepTypes => new(connection, services.DataDirectory, audit, services.Clock, catalog);

        /// <summary>GET /promotions (definition.read): the requests that go to an environment, newest first, of the
        /// flows the caller may read in the source or the target environment; 403 for a caller that reads no
        /// definition anywhere.</summary>
        public IResult List(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            var query = http.Request.Query;
            var installation = services.Installation();
            var target = query["environment"].ToString() is { Length: > 0 } name
                ? installation?.Environments.FirstOrDefault(e => e.Name == name)
                : installation?.Environments.FirstOrDefault(e => e.Kind == "production");
            if (target is null)
            {
                return Invalid(http, "environment names an environment of the installation");
            }

            var status = query["status"].ToString() is { Length: > 0 } given ? given : null;
            if (status is not (null or "pending" or "approved" or "rejected" or "withdrawn"))
            {
                return Invalid(http, "status is pending, approved, rejected or withdrawn");
            }

            var limit = DefaultLimit;
            if (query["limit"].ToString() is { Length: > 0 } text
                && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > MaxLimit))
            {
                return Invalid(http, $"limit is from 1 to {MaxLimit.ToString(CultureInfo.InvariantCulture)}");
            }

            lock (PlatformDatabase.Gate(connection))
            {
                // A caller who reads no definition anywhere is refused; any other sees what it may read.
                if (!caller.Roles.Any(g => Identity.Permissions.Allows([g], Identity.Permissions.DefinitionRead, g.EnvironmentId, g.FolderId, flowId: g.FlowId)))
                {
                    return Denied(http, caller, "promotion.list", Identity.Permissions.DefinitionRead, null, target.Id);
                }

                var items = promotions.List(target.Id, status, MaxLimit * 5).Where(r => Readable(caller, r)).Take(limit);
                return Json(new JsonObject { ["items"] = new JsonArray([.. items.Select(r => (JsonNode?)RequestJson(r))]) });
            }
        }

        /// <summary>GET /promotions/{id} (definition.read).</summary>
        public IResult Get(HttpContext http, string promotionId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (PlatformDatabase.Gate(connection))
            {
                if (!IsId(promotionId) || promotions.Get(promotionId) is not { } request || !Visible(caller, request))
                {
                    return NotFound(http);
                }

                if (!Readable(caller, request))
                {
                    return Denied(http, caller, "promotion.read", Identity.Permissions.DefinitionRead, request, request.TargetEnvironmentId);
                }

                http.Response.Headers.ETag = ETag(request.Version);
                return Json(RequestJson(request));
            }
        }

        /// <summary>POST /promotions (promotion.request): asks to promote a version of a development flow, by
        /// default its active one, to the production environment of a mixed installation. A second request of a
        /// version still pending answers the first (200).</summary>
        public async Task<IResult> Create(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } request)
            {
                return Malformed(http);
            }

            if (Text(request.Body, "flowId") is not { } flowId || !IsId(flowId))
            {
                return Invalid(http, "flowId is the id of a development flow");
            }

            var versionId = Text(request.Body, "versionId");
            var note = Text(request.Body, "note");
            if (note is { Length: > MaxNote } || (versionId is not null && !IsId(versionId)))
            {
                return Invalid(http, $"versionId is the id of a version of the flow; note has at most {MaxNote.ToString(CultureInfo.InvariantCulture)} characters");
            }

            var key = http.Request.Headers[FlowRoutes.IdempotencyHeader].ToString() is { Length: > 0 } given ? given : null;
            if (key is { Length: < 8 or > 128 })
            {
                return Invalid(http, "Idempotency-Key has 8 to 128 characters");
            }

            lock (PlatformDatabase.Gate(connection))
            {
                var flow = queries.Flow(flowId);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId, flow.Id))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.PromotionRequest, flow.EnvironmentId, flow.FolderId, flowId: flow.Id))
                {
                    return Denied(http, caller, "promotion.request", Identity.Permissions.PromotionRequest, null, flow.EnvironmentId);
                }

                var installation = services.Installation();
                var source = installation?.Environments.FirstOrDefault(e => e.Id == flow.EnvironmentId);
                var target = installation?.Environments.FirstOrDefault(e => e.Kind == "production");
                if (source?.Kind != "development")
                {
                    return Invalid(http, "flowId is the id of a development flow");
                }

                if (target is null)
                {
                    return PublicApi.ProblemResult(http, 409, "promotion.no_target", "This installation has no production environment",
                        "promote to a separate installation with a signed package (ADR-010)");
                }

                var version = versionId is null ? flow.ActiveVersion : queries.Version(versionId);
                if (version is null || version.FlowId != flow.Id)
                {
                    return Invalid(http, "versionId is the id of a version of the flow, or the flow has an active version");
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                var claim = key is null ? null : new IdempotencyClaim($"user:{caller.UserId}:promotions.create", key, RequestHash(request.Raw), services.IdempotencyLifetime);
                string? earlier;
                try
                {
                    earlier = claim is null ? null : keys.Claimed(claim, transaction);
                }
                catch (IdempotencyKeyReusedException)
                {
                    return PublicApi.ProblemResult(http, 422, "idempotency_key_reused", "The Idempotency-Key was used with another request", null);
                }

                if (earlier is not null || promotions.PendingFor(version.Id, target.Id) is { } pending && (earlier = pending.Id) is not null)
                {
                    var replayed = promotions.Get(earlier)!;
                    if (claim is not null)
                    {
                        http.Response.Headers[FlowRoutes.ReplayedHeader] = "true";
                    }

                    transaction.Commit();
                    http.Response.Headers.ETag = ETag(replayed.Version);
                    return Json(RequestJson(replayed));
                }

                var validation = Validate(version.Id, flow, source.Id, target.Id);
                if (validation.Errors.Count > 0)
                {
                    return ValidationFailed(http, validation);
                }

                var created = promotions.Request(flow.Id, version.Id, source.Id, target.Id, validation.Checked.ToJsonString(), caller.UserId, note);
                if (claim is not null)
                {
                    keys.Record(claim, "promotion_request", created.Id, transaction);
                }

                Audit(http, caller, "promotion.request", created, flow.EnvironmentId, "allowed", new JsonObject
                {
                    ["flowKey"] = flow.Key,
                    ["sourceVersionId"] = version.Id,
                    ["versionNumber"] = version.Number,
                    ["contentHash"] = version.ContentHash,
                    ["targetEnvironment"] = target.Name,
                });
                transaction.Commit();
                http.Response.Headers.Location = $"{PublicApi.Prefix}/promotions/{created.Id}";
                http.Response.Headers.ETag = ETag(created.Version);
                return Json(RequestJson(created), 201);
            }
        }

        /// <summary>POST /promotions/{id}/approve (promotion.approve in the target environment): checks the
        /// version again, copies the step types the target lacks, then copies the version and makes it active, in
        /// one transaction with the decision and its record. Self-approval is refused with 403
        /// <c>promotion.self_approval_disabled</c> when the local CLI turned it off; otherwise it is recorded.</summary>
        public async Task<IResult> Approve(HttpContext http, string promotionId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Reach(http, caller, promotionId, Identity.Permissions.PromotionApprove, "promotion.approve", out var found) is { } unreachable)
            {
                return unreachable;
            }

            if (await Note(http).ConfigureAwait(false) is not { } note)
            {
                return Invalid(http, $"the body is a JSON object with an optional note of at most {MaxNote.ToString(CultureInfo.InvariantCulture)} characters");
            }

            if (Expected(http, out var expected) is { } stale)
            {
                return stale;
            }

            Validation validation;
            Source source;
            Folder targetFolder;
            bool selfApproved;
            lock (PlatformDatabase.Gate(connection))
            {
                var request = promotions.Get(found!.Id)!;
                if (request.Status != "pending")
                {
                    return NotPending(http);
                }

                if (expected is { } wanted && wanted != request.Version)
                {
                    return Stale(http);
                }

                selfApproved = request.RequestedBy == caller.UserId;
                if (selfApproved && !SelfApprovalAllowed())
                {
                    Audit(http, caller, "authorization.denied", request, request.TargetEnvironmentId, "denied", new JsonObject
                    {
                        ["code"] = "promotion.self_approval_disabled",
                        ["operation"] = "promotion.approve",
                    }, own: true);
                    return PublicApi.ProblemResult(http, 403, "promotion.self_approval_disabled", "Self-approval is turned off in this installation", null);
                }

                if (SourceOf(request) is not { } origin)
                {
                    return NotFound(http);
                }

                source = origin;
                targetFolder = TargetFolder(source.Flow, request.TargetEnvironmentId);
                // An imported version is checked again where it already is: its step types, credentials and subflows
                // in the target (ADR-010, decision 5.4; DEC-27).
                validation = Validate(source.Version.Id, source.Flow, source.Imported ? request.TargetEnvironmentId : request.SourceEnvironmentId!, request.TargetEnvironmentId);
                if (validation.Errors.Count > 0)
                {
                    return ValidationFailed(http, validation);
                }
            }

            // The step types the target lacks, each published in its own transaction before the copy of the version:
            // one left behind by a later refusal is only available, never active (RF-027).
            var actor = new AuditActor("user", caller.UserId, caller.Username, "api");
            foreach (var copy in validation.Copies)
            {
                if (CopyStepType(copy, source.Flow.EnvironmentId, found!.TargetEnvironmentId, actor) is { } refused)
                {
                    return ValidationFailed(http, validation with { Errors = [Error("promotion.missing_library", refused, $"{copy.Name}@{copy.Version}")] });
                }
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                PromotionRequestRecord? approved;
                try
                {
                    approved = promotions.Approve(found!.Id, targetFolder.Id, caller.UserId, selfApproved, validation.Checked.ToJsonString(), note.Text, expected);
                }
                catch (InvalidOperationException conflict)
                {
                    return ValidationFailed(http, validation with { Errors = [Error("promotion.version_conflict", conflict.Message, $"{source.Flow.Key}@{source.Version.Number}")] });
                }

                if (approved is null)
                {
                    return promotions.Get(found.Id) is { Status: not "pending" } ? NotPending(http) : Stale(http);
                }

                Audit(http, caller, "promotion.approve", approved, approved.TargetEnvironmentId, "allowed", new JsonObject
                {
                    ["flowKey"] = source.Flow.Key,
                    ["sourceVersionId"] = approved.SourceVersionId,
                    ["imported"] = source.Imported,
                    ["targetFlowId"] = approved.FlowId,
                    ["targetVersionId"] = approved.TargetVersionId,
                    ["versionNumber"] = source.Version.Number,
                    ["contentHash"] = source.Version.ContentHash,
                    ["selfApproved"] = selfApproved,
                    ["stepTypesCopied"] = new JsonArray([.. validation.Copies.Select(c => (JsonNode?)$"{c.Name}@{c.Version}")]),
                });
                transaction.Commit();
                http.Response.Headers.ETag = ETag(approved.Version);
                return Json(RequestJson(approved));
            }
        }

        /// <summary>POST /promotions/{id}/reject (promotion.approve) and /withdraw (the requester only).</summary>
        public async Task<IResult> Close(HttpContext http, string promotionId, string status)
        {
            var caller = ApiCaller.Of(http)!;
            var withdraw = status == "withdrawn";
            var action = withdraw ? "promotion.withdraw" : "promotion.reject";
            if (Reach(http, caller, promotionId, withdraw ? null : Identity.Permissions.PromotionApprove, action, out var found) is { } unreachable)
            {
                return unreachable;
            }

            if (await Note(http).ConfigureAwait(false) is not { } note)
            {
                return Invalid(http, $"the body is a JSON object with an optional note of at most {MaxNote.ToString(CultureInfo.InvariantCulture)} characters");
            }

            if (Expected(http, out var expected) is { } stale)
            {
                return stale;
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                if (!promotions.Close(found!.Id, status, caller.UserId, note.Text, expected))
                {
                    return promotions.Get(found.Id) is { Status: not "pending" } ? NotPending(http) : Stale(http);
                }

                var closed = promotions.Get(found.Id)!;
                Audit(http, caller, action, closed, closed.TargetEnvironmentId, "allowed", new JsonObject { ["note"] = note.Text });
                transaction.Commit();
                http.Response.Headers.ETag = ETag(closed.Version);
                return Json(RequestJson(closed));
            }
        }

        /// <summary>The request and the permission, checked before a body is judged (API specification, section
        /// 2.4): 404 for a request out of reach, 403 audited without <paramref name="permission"/> in the target
        /// environment, or, with no permission, for anyone but the requester.</summary>
        private IResult? Reach(HttpContext http, ApiPrincipal caller, string promotionId, string? permission, string action, out PromotionRequestRecord? found)
        {
            found = null;
            lock (PlatformDatabase.Gate(connection))
            {
                if (!IsId(promotionId) || promotions.Get(promotionId) is not { } request || !Visible(caller, request))
                {
                    return NotFound(http);
                }

                found = request;
                var allowed = permission is null
                    ? request.RequestedBy == caller.UserId
                    : Identity.Permissions.Allows(caller.Roles, permission, request.TargetEnvironmentId, TargetFolderOf(request));
                return allowed ? null : Denied(http, caller, action, permission ?? "promotion.requester", request, request.TargetEnvironmentId);
            }
        }

        /// <summary>The RF-027 checks of <paramref name="versionId"/> against <paramref name="targetId"/>.</summary>
        private Validation Validate(string versionId, FlowRecord flow, string sourceId, string targetId)
        {
            var errors = new JsonArray();
            var checkedStepTypes = new JsonArray();
            var checkedCredentials = new JsonArray();
            var checkedSubflows = new JsonArray();
            var copies = new List<StepTypeCopy>();
            var secrets = new SecretService(connection, null, audit, new EnvironmentKinds(connection), services.Clock);
            foreach (var reference in promotions.References(versionId))
            {
                switch (reference.Kind)
                {
                    case "step_type":
                        var label = $"{reference.Name}@{reference.Version}";
                        var tested = StepTypes.Listing(sourceId, reference.Name, reference.Version);
                        var there = StepTypes.Listing(targetId, reference.Name, reference.Version);
                        if (tested is null)
                        {
                            errors.Add(Error("promotion.missing_step_type", $"the step type {label} is not in the source environment", label));
                            break;
                        }

                        if (there is not null && there.ContentHash != tested.ContentHash)
                        {
                            errors.Add(Error("promotion.step_type_conflict", $"the step type {label} has another content in the target environment", label));
                            break;
                        }

                        if (there is null)
                        {
                            foreach (var missing in Catalog.Check(JsonNode.Parse(tested.ManifestJson)!.AsObject()).Missing)
                            {
                                errors.Add(Error("promotion.missing_library", $"the catalog lacks {missing}, needed by {label}", missing));
                            }

                            copies.Add(new StepTypeCopy(reference.Name, reference.Version));
                        }

                        checkedStepTypes.Add(new JsonObject { ["name"] = reference.Name, ["version"] = reference.Version, ["contentHash"] = tested.ContentHash, ["copied"] = there is null });
                        break;
                    case "credential":
                        if (secrets.Metadata(targetId, reference.Name) is null)
                        {
                            errors.Add(Error("promotion.missing_credential", $"the credential {reference.Name} is not registered in the target environment", reference.Name));
                        }

                        checkedCredentials.Add(reference.Name);
                        break;
                    case "subflow":
                        var number = int.TryParse(reference.Version, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
                        var hash = promotions.VersionHash(sourceId, reference.Name, number);
                        if (hash is null || promotions.VersionHash(targetId, reference.Name, number) != hash)
                        {
                            errors.Add(Error("promotion.missing_subflow", $"the subflow {reference.Name}@{reference.Version} is not in the target environment with the tested content",
                                $"{reference.Name}@{reference.Version}"));
                        }

                        checkedSubflows.Add($"{reference.Name}@{reference.Version}");
                        break;
                    default:
                        break;
                }
            }

            // The number of the tested version must be free in the target flow, or hold the same content (DEC-139).
            var version = queries.Version(versionId)!;
            if (promotions.FlowOf(targetId, flow.Key) is not null && promotions.VersionHash(targetId, flow.Key, version.Number) is { } existing && existing != version.ContentHash)
            {
                errors.Add(Error("promotion.version_conflict", $"{flow.Key}@{version.Number.ToString(CultureInfo.InvariantCulture)} has another content in the target environment",
                    $"{flow.Key}@{version.Number.ToString(CultureInfo.InvariantCulture)}"));
            }

            var result = new JsonObject
            {
                ["ok"] = errors.Count == 0,
                ["contentHash"] = version.ContentHash,
                ["stepTypes"] = checkedStepTypes,
                ["credentials"] = checkedCredentials,
                ["subflows"] = checkedSubflows,
            };
            return new Validation(result, errors, copies);
        }

        /// <summary>Publishes the tested step type version in the target environment, with the same manifest and
        /// files; the reason of a refusal, or null.</summary>
        private string? CopyStepType(StepTypeCopy copy, string sourceId, string targetId, AuditActor actor)
        {
            var stepTypes = StepTypes;
            var listing = stepTypes.Listing(sourceId, copy.Name, copy.Version);
            if (listing is null)
            {
                return $"the step type {copy.Name}@{copy.Version} is not in the source environment";
            }

            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var file in listing.Files)
            {
                if (stepTypes.Open(sourceId, copy.Name, copy.Version, file.Path) is not { } opened)
                {
                    return $"a file of {copy.Name}@{copy.Version} is missing from the store";
                }

                using var content = opened.Content;
                using var buffer = new MemoryStream();
                content.CopyTo(buffer);
                files[file.Path] = buffer.ToArray();
            }

            var origin = stepTypes.Types(sourceId).FirstOrDefault(t => t.Name == copy.Name)?.Origin ?? "custom";
            try
            {
                stepTypes.Publish(targetId, listing.ManifestJson, files, origin, actor);
                return null;
            }
            catch (CatalogRefusedException refused)
            {
                return refused.Message;
            }
        }

        private Source? SourceOf(PromotionRequestRecord request)
        {
            var imported = request.SourceVersionId is null;
            return (request.SourceVersionId ?? request.TargetVersionId) is { } versionId && queries.Version(versionId) is { } version
                && queries.Flow(version.FlowId) is { } flow ? new Source(flow, version, imported) : null;
        }

        /// <summary>The folder of the target flow: its own once it exists, else the folder of the same name, else the
        /// environment's default folder.</summary>
        private Folder TargetFolder(FlowRecord source, string targetId)
        {
            var list = folders.List(targetId);
            if (promotions.FlowOf(targetId, source.Key) is { } existing && queries.Flow(existing) is { } flow)
            {
                return list.First(f => f.Id == flow.FolderId);
            }

            var name = folders.Find(source.FolderId)?.Name;
            return list.FirstOrDefault(f => f.Name == name) ?? list.First(f => f.Name == DefaultFolders.Name);
        }

        private string? TargetFolderOf(PromotionRequestRecord request) =>
            SourceOf(request) is { } source ? TargetFolder(source.Flow, request.TargetEnvironmentId).Id : null;

        /// <summary>Whether the caller sees anything of the request: its source flow, or the target environment.</summary>
        private bool Visible(ApiPrincipal caller, PromotionRequestRecord request) =>
            Identity.Permissions.Sees(caller.Roles, request.TargetEnvironmentId, TargetFolderOf(request))
            || (SourceOf(request) is { Imported: false } source && Identity.Permissions.Sees(caller.Roles, source.Flow.EnvironmentId, source.Flow.FolderId, source.Flow.Id));

        private bool Readable(ApiPrincipal caller, PromotionRequestRecord request) =>
            Identity.Permissions.Allows(caller.Roles, Identity.Permissions.DefinitionRead, request.TargetEnvironmentId, TargetFolderOf(request))
            || (SourceOf(request) is { Imported: false } source
                && Identity.Permissions.Allows(caller.Roles, Identity.Permissions.DefinitionRead, source.Flow.EnvironmentId, source.Flow.FolderId, flowId: source.Flow.Id));

        private bool SelfApprovalAllowed() => services.Installation() is not { } installation || new ConfigValues(connection, services.Clock).SelfApprovalAllowed(installation.Id);

        private JsonObject RequestJson(PromotionRequestRecord request)
        {
            var source = SourceOf(request);
            var environments = services.Installation()?.Environments ?? [];
            return new JsonObject
            {
                ["id"] = request.Id,
                ["flowKey"] = source?.Flow.Key,
                ["sourceFlowId"] = source is { Imported: false } ? source.Flow.Id : null,
                ["sourceVersionId"] = request.SourceVersionId,
                ["versionNumber"] = source?.Version.Number,
                ["contentHash"] = source?.Version.ContentHash,
                ["sourceEnvironment"] = environments.FirstOrDefault(e => e.Id == request.SourceEnvironmentId)?.Name,
                ["targetEnvironment"] = environments.FirstOrDefault(e => e.Id == request.TargetEnvironmentId)?.Name,
                ["targetFlowId"] = request.Status == "approved" ? request.FlowId : null,
                ["targetVersionId"] = request.TargetVersionId,
                ["status"] = request.Status,
                ["validation"] = request.ValidationJson is { } json ? JsonNode.Parse(json) : null,
                ["requestedBy"] = request.RequestedBy,
                ["requestedAt"] = RunRoutes.Time(request.RequestedAt),
                ["decidedBy"] = request.DecidedBy,
                ["decidedAt"] = request.DecidedAt is { } at ? RunRoutes.Time(at) : null,
                ["selfApproved"] = request.SelfApproved,
                ["selfApprovalAllowed"] = SelfApprovalAllowed(),
                ["note"] = request.Note,
                ["version"] = request.Version,
            };
        }

        private IResult Denied(HttpContext http, ApiPrincipal caller, string action, string permission, PromotionRequestRecord? request, string environmentId)
        {
            Audit(http, caller, "authorization.denied", request, environmentId, "denied",
                new JsonObject { ["code"] = "permission.denied", ["permission"] = permission, ["operation"] = action }, own: true);
            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        /// <summary>Appends a record; with <paramref name="own"/>, in a transaction of its own unless one is open.</summary>
        private void Audit(HttpContext http, ApiPrincipal caller, string action, PromotionRequestRecord? request, string environmentId, string result, JsonObject detail,
            bool own = false)
        {
            var opened = own && PlatformDatabase.CurrentTransaction(connection) is null ? PlatformDatabase.BeginShared(connection) : null;
            try
            {
                audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, request is null ? null : "promotion_request", request?.Id,
                    request is null ? null : SourceOf(request) is { } source ? $"{source.Flow.Key}@{source.Version.Number.ToString(CultureInfo.InvariantCulture)}" : null,
                    environmentId, "api", result, http.TraceIdentifier, detail.ToJsonString()));
                opened?.Commit();
            }
            finally
            {
                opened?.Dispose();
            }
        }

        private static IResult ValidationFailed(HttpContext http, Validation validation) =>
            PublicApi.ProblemResult(http, 409, "promotion.validation_failed", "The version does not pass the checks of the target environment",
                $"{validation.Errors.Count.ToString(CultureInfo.InvariantCulture)} problem(s)", validation.Errors);

        private static JsonObject Error(string code, string message, string path) => new() { ["code"] = code, ["message"] = message, ["path"] = path };

        private static IResult NotPending(HttpContext http) =>
            PublicApi.ProblemResult(http, 409, "promotion.not_pending", "The request was already decided or withdrawn", null);

        private static IResult Stale(HttpContext http) => PublicApi.ProblemResult(http, 412, "concurrency.stale", "The request changed since it was read", null);

        /// <summary>The optional <c>If-Match</c>; a malformed one answers 412.</summary>
        private static IResult? Expected(HttpContext http, out long? expected)
        {
            expected = null;
            var given = http.Request.Headers.IfMatch.ToString();
            if (given.Length == 0 || given == "*")
            {
                return null;
            }

            if (!long.TryParse(given.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
            {
                return Stale(http);
            }

            expected = version;
            return null;
        }

        /// <summary>The optional note of a decision; null when the body is not empty nor a JSON object, or the note
        /// is too long.</summary>
        private static async Task<NoteField?> Note(HttpContext http)
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted).ConfigureAwait(false);
            if (buffer.Length == 0)
            {
                return new NoteField(null);
            }

            if (buffer.Length > MaxBody)
            {
                return null;
            }

            try
            {
                return JsonNode.Parse(buffer.ToArray()) is JsonObject body && Text(body, "note") is var note && note is not { Length: > MaxNote }
                    ? new NoteField(note)
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static async Task<(JsonObject Body, byte[] Raw)?> Body(HttpContext http)
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted).ConfigureAwait(false);
            if (buffer.Length > MaxBody)
            {
                return null;
            }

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

        private static string RequestHash(byte[] body) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData([.. "createPromotion\n"u8, .. body]));

        private static string? Text(JsonObject body, string name) => body[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        private static bool IsId(string? text) => text is { Length: 36 } && Guid.TryParseExact(text, "D", out _);

        private static string ETag(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

        private static IResult Invalid(HttpContext http, string detail) => PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

        private static IResult Malformed(HttpContext http) => PublicApi.ProblemResult(http, 400, "request.malformed", "The body is not a JSON object", null);

        private static IResult NotFound(HttpContext http) => PublicApi.ProblemResult(http, 404, "resource.not_found", "Not found", null);

        private static IResult Json(JsonObject body, int status = 200) => Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, status);
    }

    private sealed record NoteField(string? Text);
}
