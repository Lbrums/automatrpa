using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.StepTypes;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Catalog.Libraries;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Host.Setup;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Promotion;
using AutomatRpa.Core.Vault;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>The signed promotion packages between separate installations (RF-027, ADR-010; API specification,
/// section 4.8): the export of a flow version with its step types, the libraries they need by catalog hash and the
/// credentials by name only (<c>promotion.request</c>), signed with the installation's key; the import into
/// production (<c>promotion.import</c>), which verifies the package in the order of the ADR, refuses the whole
/// package with a stable code on any failure (CA-027.2), and otherwise only leaves the version available with a
/// pending promotion request: activation is still an approval (DEC-27). Every export and import attempt is
/// recorded in <c>promotion_packages</c> and the audit trail. The key and the pinned origins are shown read only;
/// they change only through the local CLI.</summary>
public static class PromotionPackageRoutes
{
    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1, CA-019.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["POST /flow-versions/{versionId}/package"] = Identity.Permissions.PromotionRequest,
        ["POST /promotion-packages"] = Identity.Permissions.PromotionImport,
        ["GET /promotion/key"] = Identity.Permissions.SettingsManage,
        ["GET /promotion/origins"] = Identity.Permissions.SettingsManage,
    };

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, PromotionRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapPost("/flow-versions/{versionId}/package", (HttpContext http, string versionId) => handlers.Export(http, versionId));
        api.MapPost("/promotion-packages", Task<IResult> (HttpContext http) => handlers.Import(http));
        api.MapGet("/promotion/key", (HttpContext http) => handlers.Key(http));
        api.MapGet("/promotion/origins", (HttpContext http) => handlers.Origins(http));
    }

    /// <summary>A refusal of the import, with the manifest's fields when the signature verified.</summary>
    private sealed record Refusal(string Code, string Message);

    private sealed class Handlers(PromotionRouteServices services)
    {
        private readonly SqliteConnection connection = services.Connection;
        private readonly AuditTrail audit = new(services.Connection, services.Clock);
        private readonly FlowQueries queries = new(services.Connection);
        private readonly Promotions promotions = new(services.Connection, services.Clock);
        private readonly PromotionTrust trust = new(services.Connection, services.Clock);
        private readonly PromotionSigningKeys keys = new(services.DataDirectory);
        private readonly LibraryCatalog catalog = new(services.Connection, services.DataDirectory, new AuditTrail(services.Connection, services.Clock), services.Clock);

        private StepTypeStore StepTypes => new(connection, services.DataDirectory, audit, services.Clock, catalog);

        /// <summary>GET /promotion/key (settings.manage): the active key's id and provider, read only.</summary>
        public IResult Key(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            lock (PlatformDatabase.Gate(connection))
            {
                if (!HoldsAnywhere(caller, Identity.Permissions.SettingsManage))
                {
                    return Denied(http, caller, "promotion.key.read", Identity.Permissions.SettingsManage, null);
                }

                if (trust.ActiveKey() is not { } key)
                {
                    return PublicApi.ProblemResult(http, 404, "resource.not_found", "This installation has no promotion key", "the local CLI creates it: automatrpa promotion key create");
                }

                return Json(new JsonObject
                {
                    ["keyId"] = key.KeyId,
                    ["provider"] = key.Provider,
                    ["createdAt"] = RunRoutes.Time(key.CreatedAt),
                    ["installationId"] = services.Installation()?.Id,
                });
            }
        }

        /// <summary>GET /promotion/origins (settings.manage): the pinned origins and their keys, read only.</summary>
        public IResult Origins(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            lock (PlatformDatabase.Gate(connection))
            {
                if (!HoldsAnywhere(caller, Identity.Permissions.SettingsManage))
                {
                    return Denied(http, caller, "promotion.origin.list", Identity.Permissions.SettingsManage, null);
                }

                return Json(new JsonObject
                {
                    ["items"] = new JsonArray([.. trust.Origins().Select(o => (JsonNode?)new JsonObject
                    {
                        ["name"] = o.Name,
                        ["installationId"] = o.InstallationId,
                        ["addedBy"] = o.AddedBy,
                        ["addedAt"] = RunRoutes.Time(o.AddedAt),
                        ["keys"] = new JsonArray([.. o.Keys.Select(k => (JsonNode?)new JsonObject { ["keyId"] = k.KeyId, ["active"] = k.Active })]),
                    })]),
                });
            }
        }

        /// <summary>POST /flow-versions/{id}/package (promotion.request): the signed package of a version.</summary>
        public IResult Export(HttpContext http, string versionId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (PlatformDatabase.Gate(connection))
            {
                if (versionId is not { Length: 36 } || !Guid.TryParseExact(versionId, "D", out _) || queries.Version(versionId) is not { } version
                    || queries.Flow(version.FlowId) is not { } flow || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId, flow.Id))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.PromotionRequest, flow.EnvironmentId, flow.FolderId, flowId: flow.Id))
                {
                    return Denied(http, caller, "promotion.export", Identity.Permissions.PromotionRequest, flow.EnvironmentId);
                }

                var installation = services.Installation()!;
                if (trust.ActiveKey() is not { } recorded)
                {
                    return PublicApi.ProblemResult(http, 409, "promotion.no_key", "This installation has no promotion key", "the local CLI creates it: automatrpa promotion key create");
                }

                using var key = keys.Open(recorded.Provider, recorded.KeyName);
                if (key is null || !key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(recorded.PublicKey))
                {
                    // CNG answers a key the account may not use as a missing one (ADR-010, messages).
                    return PublicApi.ProblemResult(http, 503, "promotion.key_unavailable", "The promotion key was not found, or the core has no access to it", null);
                }

                var files = new List<PackageFile>();
                var flowPath = $"flow/{flow.Key}/{version.Number.ToString(CultureInfo.InvariantCulture)}.flow.yaml";
                files.Add(new PackageFile(flowPath, Encoding.UTF8.GetBytes(version.Content!)));
                var stepTypes = new JsonArray();
                var libraries = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                var references = promotions.References(version.Id);
                var store = StepTypes;
                foreach (var reference in references.Where(r => r.Kind == "step_type"))
                {
                    var listing = store.Listing(flow.EnvironmentId, reference.Name, reference.Version);
                    if (listing is null)
                    {
                        return Invalid(http, $"the step type {reference.Name}@{reference.Version} is not in this environment");
                    }

                    var root = $"step-types/{reference.Name}/{reference.Version}";
                    files.Add(new PackageFile($"{root}/manifest.json", Encoding.UTF8.GetBytes(listing.ManifestJson)));
                    var listed = new JsonArray();
                    foreach (var file in listing.Files)
                    {
                        if (store.Open(flow.EnvironmentId, reference.Name, reference.Version, file.Path) is not { } opened)
                        {
                            return PublicApi.ProblemResult(http, 503, "storage.unavailable", "A file of a step type is missing from the store", null);
                        }

                        using (var content = opened.Content)
                        using (var buffer = new MemoryStream())
                        {
                            content.CopyTo(buffer);
                            files.Add(new PackageFile($"{root}/files/{file.Path}", buffer.ToArray()));
                        }

                        listed.Add(file.Path);
                    }

                    if (files.Select(f => PromotionPackage.PathProblem(f.Path)).FirstOrDefault(p => p is not null) is { } problem)
                    {
                        return Invalid(http, $"a file of {reference.Name}@{reference.Version} cannot travel in a package: {problem}");
                    }

                    foreach (var library in store.Libraries(flow.EnvironmentId, reference.Name, reference.Version) ?? [])
                    {
                        libraries[$"{library.Kind}:{library.Name}:{library.Version}"] = new JsonObject
                        {
                            ["kind"] = library.Kind,
                            ["name"] = library.Name,
                            ["version"] = library.Version,
                            ["sha256"] = library.Sha256,
                        };
                    }

                    stepTypes.Add(new JsonObject
                    {
                        ["name"] = reference.Name,
                        ["version"] = reference.Version,
                        ["contentHash"] = listing.ContentHash,
                        ["origin"] = store.Types(flow.EnvironmentId).FirstOrDefault(t => t.Name == reference.Name)?.Origin ?? "custom",
                        ["files"] = listed,
                    });
                }

                var packageId = Guid.CreateVersion7(services.Clock.GetUtcNow()).ToString();
                var manifest = new JsonObject
                {
                    ["formatVersion"] = 1,
                    ["packageId"] = packageId,
                    ["origin"] = new JsonObject { ["installationId"] = installation.Id, ["name"] = installation.Name },
                    ["exportedBy"] = caller.Username,
                    ["exportedAt"] = RunRoutes.Time(services.Clock.GetUtcNow().ToUnixTimeMilliseconds()),
                    ["flow"] = new JsonObject
                    {
                        ["key"] = flow.Key,
                        ["version"] = version.Number,
                        ["contentHash"] = version.ContentHash,
                        ["schemaVersion"] = queries.SchemaVersion(version.Id),
                        ["path"] = flowPath,
                    },
                    ["references"] = new JsonArray([.. references.Select(r => (JsonNode?)new JsonObject { ["kind"] = r.Kind, ["name"] = r.Name, ["version"] = r.Version })]),
                    ["stepTypes"] = stepTypes,
                    ["libraries"] = new JsonArray([.. libraries.Values.Select(l => (JsonNode?)l)]),
                    ["credentials"] = new JsonArray([.. references.Where(r => r.Kind == "credential").Select(r => (JsonNode?)r.Name)]),
                };

                byte[] zip;
                try
                {
                    (zip, _, _) = PromotionPackage.Write(manifest, files, key);
                }
                catch (ArgumentException problem)
                {
                    return Invalid(http, problem.Message);
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                trust.Log(packageId, "exported", null, recorded.KeyId, flow.Key, version.Number.ToString(CultureInfo.InvariantCulture), version.ContentHash,
                    Convert.ToHexStringLower(SHA256.HashData(zip)), "exported", null, caller.Username);
                Audit(http, caller, "promotion.export", "flow_version", version.Id, $"{flow.Key}@{version.Number.ToString(CultureInfo.InvariantCulture)}", flow.EnvironmentId,
                    "allowed", new JsonObject { ["packageId"] = packageId, ["keyId"] = recorded.KeyId, ["contentHash"] = version.ContentHash, ["bytes"] = zip.LongLength });
                transaction.Commit();
                return Results.File(zip, "application/zip", $"{flow.Key}-{version.Number.ToString(CultureInfo.InvariantCulture)}.automatrpa-promotion.zip");
            }
        }

        /// <summary>POST /promotion-packages (promotion.import): verifies and imports a package into the production
        /// environment; the version is left available with a pending promotion request.</summary>
        public async Task<IResult> Import(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            var installation = services.Installation();
            var target = http.Request.Query["environment"].ToString() is { Length: > 0 } name
                ? installation?.Environments.FirstOrDefault(e => e.Name == name)
                : installation?.Environments.FirstOrDefault(e => e.Kind == "production");
            if (target is null || target.Kind != "production")
            {
                return PublicApi.ProblemResult(http, 409, "promotion.no_target", "A package is imported into a production environment", null);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                if (!caller.Roles.Any(g => g.EnvironmentId == target.Id && Identity.Permissions.Allows([g], Identity.Permissions.PromotionImport, target.Id, g.FolderId)))
                {
                    return Denied(http, caller, "promotion.import", Identity.Permissions.PromotionImport, target.Id);
                }
            }

            var limits = PackageLimits.Default;
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            {
                size.MaxRequestBodySize = limits.MaxPackageBytes + 1;
            }

            var zip = await Read(http, limits.MaxPackageBytes).ConfigureAwait(false);
            if (zip is null)
            {
                return PublicApi.ProblemResult(http, 413, "request.too_large", "The package is too large", "a package has at most 100 MB");
            }

            var actor = new AuditActor("user", caller.UserId, caller.Username, "api");
            VerifiedPackage package;
            JsonObject flow;
            List<(JsonObject Entry, string Manifest, Dictionary<string, byte[]> Files)> stepTypes = [];
            lock (PlatformDatabase.Gate(connection))
            {
                var (verified, refusal) = PromotionPackage.Verify(zip, trust.Pinned, limits);
                if (refusal is not null)
                {
                    return Refuse(http, caller, target.Id, new Refusal(refusal.Code, refusal.Message), null, null, Convert.ToHexStringLower(SHA256.HashData(zip)));
                }

                package = verified!;
                if (Content(package, target.Id, stepTypes) is { } bad)
                {
                    return Refuse(http, caller, target.Id, bad, package, package.Manifest["flow"] as JsonObject, package.ZipSha256);
                }

                flow = (JsonObject)package.Manifest["flow"]!;
                var packageId = (string)package.Manifest["packageId"]!;
                if (trust.Imported(packageId) is not null || promotions.VersionHash(target.Id, (string)flow["key"]!, (int)flow["version"]!) == (string?)flow["contentHash"])
                {
                    using var again = PlatformDatabase.BeginShared(connection);
                    trust.Log(packageId, "imported", trust.OriginOf(package.KeyId)?.Id, package.KeyId, (string)flow["key"]!, ((int)flow["version"]!).ToString(CultureInfo.InvariantCulture),
                        (string)flow["contentHash"]!, package.ZipSha256, "already_imported", null, caller.Username);
                    Audit(http, caller, "promotion.import", "promotion_package", packageId, $"{(string)flow["key"]!}@{(int)flow["version"]!}", target.Id, "allowed",
                        new JsonObject { ["outcome"] = "already_imported", ["keyId"] = package.KeyId });
                    again.Commit();
                    var existing = queries.Flow(promotions.FlowOf(target.Id, (string)flow["key"]!)!)!;
                    var existingVersion = queries.Versions(existing.Id, null, 200).First(v => v.Number == (int)flow["version"]!);
                    return Json(ImportJson("already_imported", package, existing.Id, existingVersion.Id, promotions.PendingForImported(existingVersion.Id)?.Id));
                }
            }

            // The step types production lacks, each in its own transaction, before the version (as the internal promotion).
            var store = StepTypes;
            foreach (var (entry, manifest, files) in stepTypes)
            {
                try
                {
                    store.Publish(target.Id, manifest, files, (string?)entry["origin"] is "standard" ? "standard" : "custom", actor);
                }
                catch (Exception refused) when (refused is CatalogRefusedException or ArgumentException or InvalidOperationException)
                {
                    lock (PlatformDatabase.Gate(connection))
                    {
                        return Refuse(http, caller, target.Id, new Refusal("step-type-refused", refused.Message), package, flow, package.ZipSha256);
                    }
                }
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                var packageId = (string)package.Manifest["packageId"]!;
                var key = (string)flow["key"]!;
                var number = (int)flow["version"]!;
                var row = trust.Log(packageId, "imported", trust.OriginOf(package.KeyId)?.Id, package.KeyId, key, number.ToString(CultureInfo.InvariantCulture),
                    (string)flow["contentHash"]!, package.ZipSha256, "imported", null, caller.Username);
                var references = (package.Manifest["references"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(r => new FlowReference((string?)r["kind"] ?? string.Empty, (string?)r["name"] ?? string.Empty, (string?)r["version"] ?? string.Empty)).ToList();
                var folder = TargetFolder(target.Id, key);
                (string FlowId, string VersionId, bool Created) imported;
                try
                {
                    imported = promotions.ImportVersion(target.Id, folder, key, number, Encoding.UTF8.GetString(package.Files[(string)flow["path"]!]), (string)flow["contentHash"]!,
                        (string?)flow["schemaVersion"] ?? "automatrpa/flow/v1", row, references, caller.Username);
                }
                catch (InvalidOperationException conflict)
                {
                    transaction.Rollback();
                    return Refuse(http, caller, target.Id, new Refusal("version-conflict", conflict.Message), package, flow, package.ZipSha256);
                }

                var validation = new JsonObject
                {
                    ["ok"] = true,
                    ["packageId"] = packageId,
                    ["keyId"] = package.KeyId,
                    ["contentHash"] = (string)flow["contentHash"]!,
                    ["stepTypes"] = new JsonArray([.. stepTypes.Select(s => (JsonNode?)new JsonObject { ["name"] = (string?)s.Entry["name"], ["version"] = (string?)s.Entry["version"], ["copied"] = true })]),
                    ["credentials"] = package.Manifest["credentials"]?.DeepClone(),
                };
                var request = promotions.PendingForImported(imported.VersionId)
                    ?? promotions.RequestImported(imported.FlowId, imported.VersionId, target.Id, validation.ToJsonString(), caller.UserId, $"package {packageId}");
                Audit(http, caller, "promotion.import", "promotion_package", packageId, $"{key}@{number.ToString(CultureInfo.InvariantCulture)}", target.Id, "allowed", new JsonObject
                {
                    ["outcome"] = "imported",
                    ["keyId"] = package.KeyId,
                    ["origin"] = (string?)package.Manifest["origin"]?["installationId"],
                    ["contentHash"] = (string)flow["contentHash"]!,
                    ["targetVersionId"] = imported.VersionId,
                    ["promotionId"] = request.Id,
                });
                transaction.Commit();
                return Json(ImportJson("imported", package, imported.FlowId, imported.VersionId, request.Id), 201);
            }
        }

        /// <summary>The RF-027 checks of a verified package against <paramref name="targetId"/> (ADR-010, decision
        /// 5.4): the flow file has the declared hash, each step type has the declared content hash and no other
        /// content there under its version, each library is in the catalog with the same hash, each credential is
        /// registered and each subflow exists; null when all pass. Fills <paramref name="copies"/> with the step
        /// types to publish.</summary>
        private Refusal? Content(VerifiedPackage package, string targetId, List<(JsonObject Entry, string Manifest, Dictionary<string, byte[]> Files)> copies)
        {
            var manifest = package.Manifest;
            if (manifest["flow"] is not JsonObject flow || (string?)flow["key"] is not { Length: > 0 } key || flow["version"] is not JsonValue numberValue
                || !numberValue.TryGetValue<int>(out var number) || number < 1 || (string?)flow["path"] is not { } path || !package.Files.TryGetValue(path, out var flowBytes)
                || (string?)manifest["packageId"] is not { Length: 36 })
            {
                return new Refusal("malformed-json", "the manifest names no flow file, key, version or package id");
            }

            if ("sha256:" + Convert.ToHexStringLower(SHA256.HashData(flowBytes)) != (string?)flow["contentHash"])
            {
                return new Refusal("content-hash", "the flow's content does not have the hash the manifest declares");
            }

            var store = StepTypes;
            foreach (var entry in (manifest["stepTypes"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var name = (string?)entry["name"] ?? string.Empty;
                var version = (string?)entry["version"] ?? string.Empty;
                var root = $"step-types/{name}/{version}";
                if (!package.Files.TryGetValue($"{root}/manifest.json", out var manifestBytes))
                {
                    return new Refusal("malformed-json", $"the step type {name}@{version} has no manifest in the package");
                }

                var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var file in (entry["files"] as JsonArray ?? []).Select(f => (string?)f ?? string.Empty))
                {
                    if (!package.Files.TryGetValue($"{root}/files/{file}", out var bytes))
                    {
                        return new Refusal("malformed-json", $"a file of the step type {name}@{version} is not in the package");
                    }

                    files[file] = bytes;
                }

                var manifestJson = Encoding.UTF8.GetString(manifestBytes);
                var hash = StepTypeContent.Hash(manifestJson, files.Select(f => new StepTypeFile(f.Key, StepTypeContent.Sha256(f.Value), f.Value.LongLength)));
                if (hash != (string?)entry["contentHash"])
                {
                    return new Refusal("content-hash", $"the step type {name}@{version} does not have the content hash the manifest declares");
                }

                if (store.Listing(targetId, name, version) is { } there)
                {
                    if (there.ContentHash != hash)
                    {
                        return new Refusal("step-type-conflict", $"the step type {name}@{version} has another content in production");
                    }

                    continue;
                }

                copies.Add((entry, manifestJson, files));
            }

            var entries = catalog.Entries();
            foreach (var library in (manifest["libraries"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (!entries.Any(e => e.Kind == (string?)library["kind"] && e.Name == (string?)library["name"] && e.Version == (string?)library["version"] && e.Sha256 == (string?)library["sha256"]))
                {
                    return new Refusal("library-hash-mismatch", $"the catalog of production has no {(string?)library["name"]} {(string?)library["version"]} with the same hash");
                }
            }

            var secrets = new SecretService(connection, null, audit, new EnvironmentKinds(connection), services.Clock);
            foreach (var credential in (manifest["credentials"] as JsonArray ?? []).Select(c => (string?)c ?? string.Empty))
            {
                if (secrets.Metadata(targetId, credential) is null)
                {
                    return new Refusal("missing-credential", $"the credential {credential} is not registered in production");
                }
            }

            foreach (var reference in (manifest["references"] as JsonArray ?? []).OfType<JsonObject>().Where(r => (string?)r["kind"] == "subflow"))
            {
                if (!int.TryParse((string?)reference["version"], NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                    || promotions.VersionHash(targetId, (string?)reference["name"] ?? string.Empty, n) is null)
                {
                    return new Refusal("missing-subflow", $"the subflow {(string?)reference["name"]}@{(string?)reference["version"]} is not in production");
                }
            }

            if (promotions.VersionHash(targetId, key, number) is { } existing && existing != (string?)flow["contentHash"])
            {
                return new Refusal("version-conflict", $"{key}@{number.ToString(CultureInfo.InvariantCulture)} exists in production with another content");
            }

            return null;
        }

        /// <summary>Records and audits a refusal, and answers 422 <c>promotion.package_refused</c> with its code.</summary>
        private IResult Refuse(HttpContext http, ApiPrincipal caller, string targetId, Refusal refusal, VerifiedPackage? package, JsonObject? flow, string zipSha256)
        {
            using (var transaction = PlatformDatabase.BeginShared(connection))
            {
                var packageId = (string?)package?.Manifest["packageId"] ?? "unverified";
                trust.Log(packageId, "imported", package is null ? null : trust.OriginOf(package.KeyId)?.Id, package?.KeyId ?? "unverified", (string?)flow?["key"] ?? "unverified",
                    flow?["version"]?.ToString() ?? "unverified", (string?)flow?["contentHash"] ?? "unverified", zipSha256, "refused", refusal.Code, caller.Username);
                Audit(http, caller, "promotion.import", "promotion_package", package is null ? null : packageId, null, targetId, "denied",
                    new JsonObject { ["outcome"] = "refused", ["code"] = refusal.Code, ["zipSha256"] = zipSha256 });
                transaction.Commit();
            }

            return PublicApi.ProblemResult(http, 422, "promotion.package_refused", "The package was refused", refusal.Message,
                [new JsonObject { ["code"] = refusal.Code, ["message"] = refusal.Message }]);
        }

        private string TargetFolder(string targetId, string key)
        {
            if (promotions.FlowOf(targetId, key) is { } existing)
            {
                return queries.Flow(existing)!.FolderId;
            }

            return new Folders(connection).List(targetId).First(f => f.Name == DefaultFolders.Name).Id;
        }

        private static JsonObject ImportJson(string outcome, VerifiedPackage package, string flowId, string versionId, string? promotionId) => new()
        {
            ["outcome"] = outcome,
            ["packageId"] = (string?)package.Manifest["packageId"],
            ["keyId"] = package.KeyId,
            ["origin"] = package.Manifest["origin"]?.DeepClone(),
            ["flowKey"] = (string?)package.Manifest["flow"]?["key"],
            ["versionNumber"] = (int?)package.Manifest["flow"]?["version"],
            ["contentHash"] = (string?)package.Manifest["flow"]?["contentHash"],
            ["targetFlowId"] = flowId,
            ["targetVersionId"] = versionId,
            ["promotionId"] = promotionId,
        };

        private static bool HoldsAnywhere(ApiPrincipal caller, string permission) =>
            caller.Roles.Any(g => Identity.Permissions.Allows([g], permission, g.EnvironmentId, g.FolderId, flowId: g.FlowId));

        private static async Task<byte[]?> Read(HttpContext http, long limit)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await http.Request.Body.ReadAsync(chunk, http.RequestAborted).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > limit)
                {
                    return null;
                }
            }

            return buffer.ToArray();
        }

        private IResult Denied(HttpContext http, ApiPrincipal caller, string action, string permission, string? environmentId)
        {
            using (var transaction = PlatformDatabase.BeginShared(connection))
            {
                Audit(http, caller, "authorization.denied", null, null, null, environmentId, "denied",
                    new JsonObject { ["code"] = "permission.denied", ["permission"] = permission, ["operation"] = action });
                transaction.Commit();
            }

            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        private void Audit(HttpContext http, ApiPrincipal caller, string action, string? targetKind, string? targetId, string? label, string? environmentId, string result, JsonObject detail) =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, targetKind, targetId, label, environmentId, "api", result, http.TraceIdentifier,
                detail.ToJsonString()));

        private static IResult Invalid(HttpContext http, string detail) => PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

        private static IResult NotFound(HttpContext http) => PublicApi.ProblemResult(http, 404, "resource.not_found", "Not found", null);

        private static IResult Json(JsonObject body, int status = 200) => Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, status);
    }
}
