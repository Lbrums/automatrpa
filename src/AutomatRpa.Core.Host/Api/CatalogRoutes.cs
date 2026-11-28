using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.StepTypes;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Catalog.Libraries;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow.Schemas;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the catalog and step type routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes; every use takes its gate, and the audit
/// trail works on it, so a change and its record commit together (RF-020).</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="DataDirectory">The data folder, where the content-addressed store keeps the files.</param>
/// <param name="Clock">The clock.</param>
public sealed record CatalogRouteServices(SqliteConnection Connection, Func<Installation?> Installation, string DataDirectory, TimeProvider Clock);

/// <summary>The homologated catalog, read only (RF-024; API specification, section 4.3), and the step types with
/// their versions and files (RF-004, RF-025). The catalog has no write route: <c>POST</c>, <c>PUT</c>,
/// <c>PATCH</c> and <c>DELETE</c> under <c>/catalog</c> answer 405 <c>catalog.local_only</c> and are audited
/// (CA-024.1); it changes only through the local administration channel. Publishing a step type version needs
/// <c>ide.use</c>, which exists only in development environments (CA-005.4), takes a ZIP with <c>manifest.json</c>
/// at its root and the step's files, and is refused when the catalog lacks a dependency or the interpreter, with
/// the list of what is missing (CA-024.2).</summary>
public static class CatalogRoutes
{
    /// <summary>The permission each operation needs, as <c>x-permission</c> in the OpenAPI document (CA-017.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /catalog/entries"] = Identity.Permissions.CatalogRead,
        ["GET /catalog/entries/{entryId}"] = Identity.Permissions.CatalogRead,
        ["GET /catalog/export"] = Identity.Permissions.CatalogRead,
        ["GET /step-types"] = Identity.Permissions.DefinitionRead,
        ["POST /step-types"] = Identity.Permissions.IdeUse,
        ["POST /step-types/validate"] = Identity.Permissions.IdeUse,
        ["GET /step-types/{stepTypeId}"] = Identity.Permissions.DefinitionRead,
        ["GET /step-types/{stepTypeId}/versions"] = Identity.Permissions.DefinitionRead,
        ["POST /step-types/{stepTypeId}/versions"] = Identity.Permissions.IdeUse,
        ["GET /step-type-versions/{versionId}"] = Identity.Permissions.DefinitionRead,
        ["GET /step-type-versions/{versionId}/files"] = Identity.Permissions.DefinitionRead,
        ["GET /step-type-versions/{versionId}/files/{*path}"] = Identity.Permissions.DefinitionRead,
    };

    /// <summary>Largest ZIP of a step type version, in bytes.</summary>
    public const long MaxPackageBytes = 128L * 1024 * 1024;

    /// <summary>Largest manifest, in bytes.</summary>
    public const int MaxManifestBytes = 256 * 1024;

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, CatalogRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/catalog/entries", (HttpContext http) => handlers.Entries(http));
        api.MapGet("/catalog/entries/{entryId}", (HttpContext http, string entryId) => handlers.Entry(http, entryId));
        api.MapGet("/catalog/export", (HttpContext http) => handlers.Export(http));
        api.MapMethods("/catalog/{**rest}", ["POST", "PUT", "PATCH", "DELETE"], (HttpContext http) => handlers.LocalOnly(http));
        api.MapMethods("/catalog", ["POST", "PUT", "PATCH", "DELETE"], (HttpContext http) => handlers.LocalOnly(http));
        api.MapGet("/step-types", (HttpContext http) => handlers.Types(http));
        api.MapPost("/step-types", Task<IResult> (HttpContext http) => handlers.Publish(http, null));
        api.MapPost("/step-types/validate", Task<IResult> (HttpContext http) => handlers.Validate(http));
        api.MapGet("/step-types/{stepTypeId}", (HttpContext http, string stepTypeId) => handlers.Type(http, stepTypeId));
        api.MapGet("/step-types/{stepTypeId}/versions", (HttpContext http, string stepTypeId) => handlers.Versions(http, stepTypeId));
        api.MapPost("/step-types/{stepTypeId}/versions", Task<IResult> (HttpContext http, string stepTypeId) => handlers.Publish(http, stepTypeId));
        api.MapGet("/step-type-versions/{versionId}", (HttpContext http, string versionId) => handlers.Version(http, versionId));
        api.MapGet("/step-type-versions/{versionId}/files", (HttpContext http, string versionId) => handlers.Files(http, versionId));
        api.MapGet("/step-type-versions/{versionId}/files/{*path}", (HttpContext http, string versionId, string path) => handlers.File(http, versionId, path));
    }

    private sealed class Handlers
    {
        private readonly CatalogRouteServices services;
        private readonly SqliteConnection connection;
        private readonly AuditTrail audit;
        private readonly LibraryCatalog catalog;
        private readonly StepTypeStore stepTypes;
        private readonly IStructuralValidator manifests = SchemaCatalog.Default.Validator(SchemaCatalog.StepTypeV1);

        public Handlers(CatalogRouteServices services)
        {
            this.services = services;
            connection = services.Connection;
            audit = new AuditTrail(services.Connection, services.Clock);
            catalog = new LibraryCatalog(services.Connection, services.DataDirectory, audit, services.Clock);
            stepTypes = new StepTypeStore(services.Connection, services.DataDirectory, audit, services.Clock, catalog);
        }

        private Lock Gate => PlatformDatabase.Gate(connection);

        // ---- catalog, read only

        public IResult Entries(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (!CanReadCatalog(caller))
                {
                    return Denied(http, caller, "catalog.list", Identity.Permissions.CatalogRead, null);
                }

                var kind = http.Request.Query["kind"].ToString();
                if (kind.Length > 0 && !LibraryCatalog.Kinds.Contains(kind))
                {
                    return Invalid(http, "kind is library, python or browser");
                }

                return Json(new JsonObject { ["items"] = new JsonArray([.. catalog.Entries().Where(e => kind.Length == 0 || e.Kind == kind).Select(e => (JsonNode)EntryJson(e))]) });
            }
        }

        public IResult Entry(HttpContext http, string entryId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (!CanReadCatalog(caller))
                {
                    return Denied(http, caller, "catalog.read", Identity.Permissions.CatalogRead, null);
                }

                return catalog.Entries().FirstOrDefault(e => e.Id == entryId) is { } entry ? Json(EntryJson(entry)) : NotFound(http);
            }
        }

        public IResult Export(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (!CanReadCatalog(caller))
                {
                    return Denied(http, caller, "catalog.export", Identity.Permissions.CatalogRead, null);
                }

                return Results.Text(catalog.Export(), "text/plain; charset=utf-8", Encoding.UTF8);
            }
        }

        /// <summary>Every write under /catalog: refused and audited (CA-024.1).</summary>
        public IResult LocalOnly(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                Append(http, caller, "authorization.denied", null, null, null, new JsonObject
                {
                    ["code"] = "catalog.local_only",
                    ["operation"] = $"{http.Request.Method} {http.Request.Path}",
                }, "denied");
                tx.Commit();
            }

            return PublicApi.ProblemResult(http, 405, "catalog.local_only", "The catalog changes only through the local CLI of the server",
                "Homologating, updating or removing libraries is done with the core's local CLI by an administrator of the server (RF-024)");
        }

        // ---- step types

        public IResult Types(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
            }

            lock (Gate)
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.DefinitionRead, environment.Id))
                {
                    return Denied(http, caller, "step_type.list", Identity.Permissions.DefinitionRead, environment.Id);
                }

                return Json(new JsonObject { ["items"] = new JsonArray([.. stepTypes.Types(environment.Id).Select(t => (JsonNode)TypeJson(t))]) });
            }
        }

        public IResult Type(HttpContext http, string stepTypeId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                // Out of reach is a 404, not a 403 (section 2.4, rule 4).
                if (stepTypes.Type(stepTypeId) is not { } type || !Identity.Permissions.Allows(caller.Roles, Identity.Permissions.DefinitionRead, type.EnvironmentId))
                {
                    return NotFound(http);
                }

                return Json(TypeJson(type));
            }
        }

        public IResult Versions(HttpContext http, string stepTypeId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (stepTypes.Type(stepTypeId) is not { } type || !Identity.Permissions.Allows(caller.Roles, Identity.Permissions.DefinitionRead, type.EnvironmentId))
                {
                    return NotFound(http);
                }

                return Json(new JsonObject { ["items"] = TypeJson(type)["versions"]!.DeepClone() });
            }
        }

        public IResult Version(HttpContext http, string versionId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                return ReadableVersion(caller, versionId) is { } version ? Json(VersionJson(version)) : NotFound(http);
            }
        }

        public IResult Files(HttpContext http, string versionId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                return ReadableVersion(caller, versionId) is { } version
                    ? Json(new JsonObject { ["items"] = FilesJson(version) })
                    : NotFound(http);
            }
        }

        public IResult File(HttpContext http, string versionId, string path)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (ReadableVersion(caller, versionId) is not { } version || stepTypes.Open(version.EnvironmentId, version.Name, version.Version, path) is not { } opened)
                {
                    return NotFound(http);
                }

                // The bytes are the step's, never rendered by the browser: a download as plain bytes (T-09).
                http.Response.Headers.ContentDisposition = "attachment";
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                return Results.Stream(opened.Content, "application/octet-stream", enableRangeProcessing: false);
            }
        }

        public async Task<IResult> Validate(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
            }

            var raw = await Bounded(http, MaxManifestBytes).ConfigureAwait(false);
            if (raw is null || Parse(raw) is not { } manifest)
            {
                return PublicApi.ProblemResult(http, 400, "request.malformed", "The body is not a JSON object", null);
            }

            lock (Gate)
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.IdeUse, environment.Id))
                {
                    return Denied(http, caller, "step_type.validate", Identity.Permissions.IdeUse, environment.Id);
                }

                var errors = SchemaErrors(manifest);
                var missing = errors.Count == 0 ? catalog.Check(manifest).Missing : [];
                return Json(new JsonObject
                {
                    ["valid"] = errors.Count == 0 && missing.Count == 0,
                    ["errors"] = errors,
                    ["missing"] = new JsonArray([.. missing.Select(m => (JsonNode)m)]),
                });
            }
        }

        public async Task<IResult> Publish(HttpContext http, string? stepTypeId)
        {
            var caller = ApiCaller.Of(http)!;
            InstallationEnvironment? environment;
            StepTypeInfo? type = null;
            if (stepTypeId is null)
            {
                environment = Environment(http);
                if (environment is null)
                {
                    return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
                }
            }
            else
            {
                lock (Gate)
                {
                    type = stepTypes.Type(stepTypeId);
                }

                if (type is null || !Identity.Permissions.Allows(caller.Roles, Identity.Permissions.DefinitionRead, type.EnvironmentId))
                {
                    return NotFound(http);
                }

                environment = services.Installation()?.Environments.FirstOrDefault(e => e.Id == type.EnvironmentId);
                if (environment is null)
                {
                    return NotFound(http);
                }
            }

            if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.IdeUse, environment.Id))
            {
                lock (Gate)
                {
                    return Denied(http, caller, "step_type.publish", Identity.Permissions.IdeUse, environment.Id);
                }
            }

            if (!(http.Request.ContentType ?? string.Empty).StartsWith("application/zip", StringComparison.OrdinalIgnoreCase))
            {
                return PublicApi.ProblemResult(http, 415, "request.malformed", "The body is a ZIP file (application/zip)", null);
            }

            var package = await ReadPackage(http).ConfigureAwait(false);
            if (package.Problem is { } problem)
            {
                return Invalid(http, problem);
            }

            var manifest = package.Manifest!;
            var errors = SchemaErrors(manifest);
            if (errors.Count > 0)
            {
                return PublicApi.ProblemResult(http, 422, "step_type.invalid", "The manifest is not a valid step-type/v1 manifest", null, errors);
            }

            if (type is not null && (string?)manifest["name"] != type.Name)
            {
                return Invalid(http, $"the manifest names {(string?)manifest["name"]}, not {type.Name}");
            }

            lock (Gate)
            {
                if (stepTypeId is null && stepTypes.Types(environment.Id).Any(t => t.Name == (string?)manifest["name"]))
                {
                    return PublicApi.ProblemResult(http, 409, "resource.name_taken", "A step type of that name exists", "publish a new version under /step-types/{id}/versions");
                }

                try
                {
                    var actor = new AuditActor("user", caller.UserId, caller.Username, "api");
                    var (versionId, _) = stepTypes.Publish(environment.Id, package.ManifestText!, package.Files!, "custom", actor);
                    var version = stepTypes.Version(versionId)!;
                    var body = VersionJson(version);
                    return Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, 201);
                }
                catch (CatalogRefusedException missing)
                {
                    var list = new JsonArray([.. missing.Missing.Select(m => (JsonNode)new JsonObject { ["code"] = "catalog.dependency_missing", ["path"] = "/dependencies", ["message"] = m })]);
                    return PublicApi.ProblemResult(http, 422, "catalog.dependency_missing", "The catalog lacks what the step type depends on",
                        string.Join(", ", missing.Missing), list);
                }
                catch (InvalidOperationException exists)
                {
                    return PublicApi.ProblemResult(http, 409, "step_type.version_exists", "That version exists with another content", exists.Message);
                }
                catch (ArgumentException bad)
                {
                    return Invalid(http, Sentence(bad));
                }
            }
        }

        // ---- helpers

        private bool CanReadCatalog(ApiPrincipal caller) =>
            services.Installation()?.Environments.Any(e => Identity.Permissions.Allows(caller.Roles, Identity.Permissions.CatalogRead, e.Id)) ?? false;

        private StepTypeVersionInfo? ReadableVersion(ApiPrincipal caller, string versionId) =>
            stepTypes.Version(versionId) is { } version && Identity.Permissions.Allows(caller.Roles, Identity.Permissions.DefinitionRead, version.EnvironmentId) ? version : null;

        private JsonArray SchemaErrors(JsonObject manifest) =>
            [.. manifests.Validate(manifest).Select(f => (JsonNode)new JsonObject
            {
                ["code"] = "schema." + f.Keyword,
                ["path"] = f.InstancePointer,
                ["message"] = f.Rule,
            })];

        private sealed record Package(string? Problem, JsonObject? Manifest = null, string? ManifestText = null, Dictionary<string, byte[]>? Files = null);

        private static async Task<Package> ReadPackage(HttpContext http)
        {
            var temporary = Path.GetTempFileName();
            try
            {
                await using (var to = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted).ConfigureAwait(false)) > 0)
                    {
                        if (to.Length + read > MaxPackageBytes)
                        {
                            return new Package($"the ZIP is larger than {MaxPackageBytes} bytes");
                        }

                        await to.WriteAsync(buffer.AsMemory(0, read), http.RequestAborted).ConfigureAwait(false);
                    }
                }

                ZipArchive archive;
                try
                {
                    archive = ZipFile.OpenRead(temporary);
                }
                catch (InvalidDataException)
                {
                    return new Package("the body is not a ZIP file");
                }

                using (archive)
                {
                    if (archive.Entries.Count > StepTypeStore.MaxFiles + 1)
                    {
                        return new Package($"a step type has at most {StepTypeStore.MaxFiles} files");
                    }

                    var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                    long total = 0;
                    string? manifestText = null;
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.FullName.EndsWith('/'))
                        {
                            continue;
                        }

                        if (entry.Length > StepTypeStore.MaxFileBytes || (total += entry.Length) > 4 * MaxPackageBytes)
                        {
                            return new Package($"'{entry.FullName}' is too large");
                        }

                        byte[] bytes;
                        try
                        {
                            using var stream = entry.Open();
                            using var memory = new MemoryStream();
                            await stream.CopyToAsync(memory, http.RequestAborted).ConfigureAwait(false);
                            if (memory.Length > StepTypeStore.MaxFileBytes)
                            {
                                return new Package($"'{entry.FullName}' is too large");
                            }

                            bytes = memory.ToArray();
                        }
                        catch (InvalidDataException)
                        {
                            return new Package($"'{entry.FullName}' cannot be read from the ZIP");
                        }

                        if (entry.FullName == "manifest.json")
                        {
                            try
                            {
                                manifestText = new UTF8Encoding(false, true).GetString(bytes);
                            }
                            catch (DecoderFallbackException)
                            {
                                return new Package("manifest.json is not UTF-8");
                            }

                            continue;
                        }

                        if (StepTypeContent.PathProblem(entry.FullName) is { } problem)
                        {
                            return new Package($"'{entry.FullName}': {problem}");
                        }

                        if (!files.TryAdd(entry.FullName, bytes))
                        {
                            return new Package($"'{entry.FullName}' appears twice");
                        }
                    }

                    if (manifestText is null || Parse(manifestText) is not { } manifest)
                    {
                        return new Package("the ZIP has no manifest.json object at its root");
                    }

                    return new Package(null, manifest, manifestText, files);
                }
            }
            finally
            {
                System.IO.File.Delete(temporary);
            }
        }

        private static JsonObject? Parse(string text)
        {
            try
            {
                return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 64 }) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static async Task<string?> Bounded(HttpContext http, int max)
        {
            using var memory = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (memory.Length + read > max)
                {
                    return null;
                }

                memory.Write(buffer, 0, read);
            }

            try
            {
                return new UTF8Encoding(false, true).GetString(memory.ToArray());
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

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

        private static JsonObject EntryJson(CatalogEntry entry) => new()
        {
            ["id"] = entry.Id,
            ["kind"] = entry.Kind,
            ["name"] = entry.Name,
            ["version"] = entry.Version,
            ["sha256"] = entry.Sha256,
            ["license"] = entry.License,
            ["sourceKind"] = entry.SourceKind,
            ["source"] = entry.Source,
            ["approvedBy"] = entry.ApprovedBy,
            ["approvedAt"] = entry.ApprovedAt.ToString("O", CultureInfo.InvariantCulture),
            ["dependsOn"] = new JsonArray([.. entry.DependsOn.Select(d => (JsonNode)d)]),
            ["vulnerabilities"] = new JsonArray([.. entry.Vulnerabilities.Select(v => (JsonNode)new JsonObject
            {
                ["advisoryId"] = v.AdvisoryId,
                ["severity"] = v.Severity,
                ["summary"] = v.Summary,
                ["source"] = v.Source,
                ["foundAt"] = v.FoundAt.ToString("O", CultureInfo.InvariantCulture),
            })]),
        };

        private JsonObject TypeJson(StepTypeInfo type) => new()
        {
            ["id"] = type.Id,
            ["environment"] = services.Installation()?.Environments.FirstOrDefault(e => e.Id == type.EnvironmentId)?.Name ?? type.EnvironmentId,
            ["name"] = type.Name,
            ["origin"] = type.Origin,
            ["description"] = type.Description,
            ["createdAt"] = type.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            ["versions"] = new JsonArray([.. type.Versions.Select(v => (JsonNode)new JsonObject
            {
                ["id"] = v.Id,
                ["version"] = v.Version,
                ["contentHash"] = v.ContentHash,
                ["createdBy"] = v.CreatedBy,
                ["createdAt"] = v.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            })]),
        };

        private static JsonObject VersionJson(StepTypeVersionInfo version) => new()
        {
            ["id"] = version.Id,
            ["stepTypeId"] = version.StepTypeId,
            ["name"] = version.Name,
            ["version"] = version.Version,
            ["contentHash"] = version.ContentHash,
            ["manifest"] = JsonNode.Parse(version.Manifest),
            ["createdBy"] = version.CreatedBy,
            ["createdAt"] = version.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            ["files"] = FilesJson(version),
        };

        private static JsonArray FilesJson(StepTypeVersionInfo version) =>
            [.. version.Files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["sha256"] = f.Sha256, ["sizeBytes"] = f.SizeBytes })];

        private IResult Denied(HttpContext http, ApiPrincipal caller, string action, string permission, string? environmentId)
        {
            var shared = PlatformDatabase.CurrentTransaction(connection);
            var own = shared is null ? PlatformDatabase.BeginShared(connection) : null;
            try
            {
                Append(http, caller, "authorization.denied", null, null, environmentId,
                    new JsonObject { ["code"] = "permission.denied", ["permission"] = permission, ["operation"] = action }, "denied");
                own?.Commit();
            }
            finally
            {
                own?.Dispose();
            }

            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        private void Append(HttpContext http, ApiPrincipal caller, string action, string? targetKind, string? targetId, string? environmentId, JsonObject detail, string result = "allowed") =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, targetKind, targetId, null, environmentId, "api", result,
                http.TraceIdentifier, detail.ToJsonString()));

        private static string Sentence(ArgumentException error)
        {
            var cut = error.Message.IndexOf(" (Parameter '", StringComparison.Ordinal);
            return cut > 0 ? error.Message[..cut] : error.Message;
        }

        private static IResult Invalid(HttpContext http, string detail) =>
            PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

        private static IResult NotFound(HttpContext http) => PublicApi.ProblemResult(http, 404, "resource.not_found", "Not found", null);

        private static IResult Json(JsonObject body, int status = 200) =>
            Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, status);
    }
}
