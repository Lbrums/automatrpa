using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Vault;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the secret routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes. Every use takes its
/// <c>PlatformDatabase.Gate</c>; the audit trail works on the same connection, so a change and its record commit
/// together (RF-020, CA-011.6).</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Vault">The open vault store, or null while the core has not opened it (ADR-012).</param>
/// <param name="Clock">The clock.</param>
public sealed record SecretRouteServices(SqliteConnection Connection, Func<Installation?> Installation, Func<VaultStore?> Vault, TimeProvider Clock);

/// <summary>The secret routes of the public API (RF-011; API specification, section 4.6): list the metadata of an
/// environment's secrets (<c>secrets.read</c>), create a secret, replace its value and the flows that may receive it
/// (<c>secrets.write</c>). No route returns a value, in a body, a header or a record (CA-011.1): a value is read from the request bytes by
/// position, handed to the vault and the bytes are zeroed, never turned into a string. Creation and replacement
/// are audited without the value, in the transaction of the change (CA-011.6). Outside every environment where the
/// caller holds a role, a secret answers 404; with a role but not the permission, 403 <c>permission.denied</c>,
/// audited as <c>authorization.denied</c>.</summary>
public static class SecretRoutes
{
    /// <summary>The largest request body of a secret route, value included.</summary>
    public const int MaxBody = 64 * 1024;

    private const int MaxName = 128;
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1, CA-019.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /secrets"] = Identity.Permissions.SecretsRead,
        ["POST /secrets"] = Identity.Permissions.SecretsWrite,
        ["PUT /secrets/{secretId}/value"] = Identity.Permissions.SecretsWrite,
        ["PUT /secrets/{secretId}/flows"] = Identity.Permissions.SecretsWrite,
    };

    /// <summary>The most flows a secret's list holds.</summary>
    public const int MaxFlows = 1000;

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, SecretRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/secrets", (HttpContext http) => handlers.List(http));
        api.MapPost("/secrets", Task<IResult> (HttpContext http) => handlers.Create(http));
        api.MapPut("/secrets/{secretId}/value", Task<IResult> (HttpContext http, string secretId) => handlers.Replace(http, secretId));
        api.MapPut("/secrets/{secretId}/flows", Task<IResult> (HttpContext http, string secretId) => handlers.SetFlows(http, secretId));
    }

    private sealed class Handlers(SecretRouteServices services)
    {
        private readonly SqliteConnection connection = services.Connection;
        private readonly AuditTrail audit = new(services.Connection, services.Clock);

        private SecretService Secrets => new(connection, services.Vault(), audit, new EnvironmentKinds(connection), services.Clock);

        public IResult List(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            var query = http.Request.Query;
            if (Environment(query["environment"].ToString() is { Length: > 0 } name ? name : null) is not { } environment)
            {
                return EnvironmentProblem(http);
            }

            var limit = DefaultLimit;
            if (query["limit"].ToString() is { Length: > 0 } given
                && (!int.TryParse(given, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > MaxLimit))
            {
                return Invalid(http, $"limit is from 1 to {MaxLimit.ToString(CultureInfo.InvariantCulture)}");
            }

            var cursor = query["cursor"].ToString() is { Length: > 0 } after ? after : null;
            lock (PlatformDatabase.Gate(connection))
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.SecretsRead, environment.Id))
                {
                    return Denied(http, caller, Identity.Permissions.SecretsRead, "secret.list", null, environment.Id);
                }

                var all = Secrets.List(environment.Id).Where(s => cursor is null || string.CompareOrdinal(s.Metadata.Name, cursor) > 0).ToList();
                var page = all.Take(limit).ToList();
                return Json(new JsonObject
                {
                    ["items"] = new JsonArray([.. page.Select(s => (JsonNode?)SecretJson(s))]),
                    ["page"] = new JsonObject { ["limit"] = limit, ["nextCursor"] = all.Count > limit ? page[^1].Metadata.Name : null },
                });
            }
        }

        public async Task<IResult> Create(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            var body = await Read(http).ConfigureAwait(false);
            try
            {
                if (body is null)
                {
                    return PublicApi.ProblemResult(http, 413, "request.too_large", "The body is too large",
                        $"a secret request has at most {MaxBody.ToString(CultureInfo.InvariantCulture)} bytes");
                }

                if (Fields(body) is not { } fields)
                {
                    return Malformed(http);
                }

                if (Environment(fields.Environment) is not { } environment)
                {
                    return EnvironmentProblem(http);
                }

                lock (PlatformDatabase.Gate(connection))
                {
                    if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.SecretsWrite, environment.Id))
                    {
                        return Denied(http, caller, Identity.Permissions.SecretsWrite, "secret.create", null, environment.Id);
                    }

                    if (fields.Name is not { Length: > 0 and <= MaxName } name || fields.Type is not { } type || fields.Value is not { } value)
                    {
                        return Invalid(http, $"name (up to {MaxName.ToString(CultureInfo.InvariantCulture)} characters), type and value are required");
                    }

                    var secrets = Secrets;
                    string id;
                    try
                    {
                        id = secrets.Create(environment.Id, name, type, body.AsSpan(value.Start, value.Length), allFlows: false, Actor(caller), fields.Description);
                    }
                    catch (ArgumentException problem)
                    {
                        // The messages name fields and rules, never a value (CredentialShape).
                        return Invalid(http, problem.Message);
                    }
                    catch (InvalidOperationException) when (services.Vault() is null)
                    {
                        return PublicApi.ProblemResult(http, 503, "vault.unavailable", "The vault is not open", null);
                    }
                    catch (InvalidOperationException) when (secrets.Metadata(environment.Id, name) is not null)
                    {
                        return PublicApi.ProblemResult(http, 409, "resource.name_taken", "A secret with this name exists in the environment", null);
                    }

                    var created = secrets.Get(id)!;
                    http.Response.Headers.Location = $"{PublicApi.Prefix}/secrets/{id}";
                    http.Response.Headers.ETag = ETag(created.Metadata.Revision);
                    return Json(SecretJson(created), 201);
                }
            }
            finally
            {
                if (body is not null)
                {
                    CryptographicOperations.ZeroMemory(body);
                }
            }
        }

        public async Task<IResult> Replace(HttpContext http, string secretId)
        {
            var caller = ApiCaller.Of(http)!;
            if (!IsId(secretId))
            {
                return NotFound(http);
            }

            var body = await Read(http).ConfigureAwait(false);
            try
            {
                if (body is null)
                {
                    return PublicApi.ProblemResult(http, 413, "request.too_large", "The body is too large",
                        $"a secret request has at most {MaxBody.ToString(CultureInfo.InvariantCulture)} bytes");
                }

                lock (PlatformDatabase.Gate(connection))
                {
                    var secrets = Secrets;
                    if (secrets.Get(secretId) is not { } current || !caller.Roles.Any(g => g.EnvironmentId == current.Metadata.EnvironmentId))
                    {
                        return NotFound(http);
                    }

                    var secret = current.Metadata;
                    if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.SecretsWrite, secret.EnvironmentId))
                    {
                        return Denied(http, caller, Identity.Permissions.SecretsWrite, "secret.replace", secret, secret.EnvironmentId);
                    }

                    var given = http.Request.Headers.IfMatch.ToString();
                    if (given.Length == 0)
                    {
                        return PublicApi.ProblemResult(http, 428, "concurrency.required", "If-Match is required", null);
                    }

                    if (given != ETag(secret.Revision) && given != "*")
                    {
                        return PublicApi.ProblemResult(http, 412, "concurrency.stale", "The secret changed since it was read", null);
                    }

                    try
                    {
                        secrets.Replace(secret.EnvironmentId, secret.Name, body, Actor(caller));
                    }
                    catch (ArgumentException problem)
                    {
                        return Invalid(http, problem.Message);
                    }
                    catch (InvalidOperationException) when (services.Vault() is null)
                    {
                        return PublicApi.ProblemResult(http, 503, "vault.unavailable", "The vault is not open", null);
                    }

                    var replaced = secrets.Get(secretId)!;
                    http.Response.Headers.ETag = ETag(replaced.Metadata.Revision);
                    return Json(SecretJson(replaced));
                }
            }
            finally
            {
                if (body is not null)
                {
                    CryptographicOperations.ZeroMemory(body);
                }
            }
        }

        /// <summary>Replaces the flows that may receive the secret (CA-011.3; API specification, section 4.6): the
        /// whole list, each id a flow of the secret's environment, with no wildcard (DEC-138). A flow outside the list
        /// gets no value and its step fails as a permanent error.</summary>
        public async Task<IResult> SetFlows(HttpContext http, string secretId)
        {
            var caller = ApiCaller.Of(http)!;
            if (!IsId(secretId))
            {
                return NotFound(http);
            }

            JsonNode? body;
            try
            {
                body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Malformed(http);
            }

            if (body is not JsonObject fields)
            {
                return Malformed(http);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                var secrets = Secrets;
                if (secrets.Get(secretId) is not { } current || !caller.Roles.Any(g => g.EnvironmentId == current.Metadata.EnvironmentId))
                {
                    return NotFound(http);
                }

                var secret = current.Metadata;
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.SecretsWrite, secret.EnvironmentId))
                {
                    return Denied(http, caller, Identity.Permissions.SecretsWrite, "secret.flows", secret, secret.EnvironmentId);
                }

                if (fields["flows"] is not JsonArray given || given.Count > MaxFlows)
                {
                    return Invalid(http, $"flows is a list of up to {MaxFlows.ToString(CultureInfo.InvariantCulture)} flow ids");
                }

                var queries = new AutomatRpa.Core.Orchestration.Flows.FlowQueries(connection);
                var flows = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < given.Count; i++)
                {
                    if (given[i] is not JsonValue item || !item.TryGetValue<string>(out var flowId) || !IsId(flowId)
                        || queries.Flow(flowId) is not { } flow || flow.EnvironmentId != secret.EnvironmentId)
                    {
                        return Invalid(http, $"flows[{i.ToString(CultureInfo.InvariantCulture)}] is not a flow of the secret's environment");
                    }

                    flows.Add(flowId);
                }

                var stored = secrets.SetFlows(secret.EnvironmentId, secret.Name, flows, Actor(caller));
                return Json(new JsonObject
                {
                    ["secretId"] = secret.Id,
                    ["flows"] = new JsonArray([.. stored.Select(f => (JsonNode?)f)]),
                });
            }
        }

        /// <summary>The fields of a creation, read from the bytes: the value is kept as its position in
        /// <paramref name="body"/>, never as text. Null when the body is not one JSON object of strings and a value.</summary>
        private static CreateFields? Fields(byte[] body)
        {
            string? environment = null, name = null, type = null, description = null;
            (int Start, int Length)? value = null;
            try
            {
                var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = 8 });
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                {
                    return null;
                }

                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var field = reader.GetString();
                    if (!reader.Read())
                    {
                        return null;
                    }

                    if (field == "value")
                    {
                        var start = (int)reader.TokenStartIndex;
                        reader.Skip();
                        value = (start, (int)reader.BytesConsumed - start);
                        continue;
                    }

                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        reader.Skip();
                        continue;
                    }

                    var text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                    switch (field)
                    {
                        case "environment":
                            environment = text;
                            break;
                        case "name":
                            name = text;
                            break;
                        case "type":
                            type = text;
                            break;
                        case "description":
                            description = text;
                            break;
                        default:
                            // Unknown fields are ignored, as in the other creations.
                            break;
                    }
                }

                return reader.TokenType == JsonTokenType.EndObject && !reader.Read() ? new CreateFields(environment, name, type, description, value) : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>The body, or null when it is longer than <see cref="MaxBody"/> (read no further). The caller zeroes it.</summary>
        private static async Task<byte[]?> Read(HttpContext http)
        {
            var buffer = new byte[MaxBody + 1];
            var length = 0;
            int read;
            while ((read = await http.Request.Body.ReadAsync(buffer.AsMemory(length), http.RequestAborted).ConfigureAwait(false)) > 0)
            {
                length += read;
                if (length > MaxBody)
                {
                    CryptographicOperations.ZeroMemory(buffer);
                    return null;
                }
            }

            var body = buffer[..length];
            CryptographicOperations.ZeroMemory(buffer);
            return body;
        }

        private JsonObject SecretJson(SecretDetails secret) => new()
        {
            ["id"] = secret.Metadata.Id,
            ["environment"] = services.Installation()?.Environments.FirstOrDefault(e => e.Id == secret.Metadata.EnvironmentId)?.Name,
            ["name"] = secret.Metadata.Name,
            ["type"] = secret.Metadata.Kind,
            ["description"] = secret.Description,
            ["revision"] = secret.Metadata.Revision,
            ["allFlowsAllowed"] = secret.Metadata.AllFlowsAllowed,
            ["createdAt"] = RunRoutes.Time(secret.CreatedAt),
            ["replacedAt"] = secret.ReplacedAt is { } at ? RunRoutes.Time(at) : null,
        };

        private static AuditActor Actor(ApiPrincipal caller) => new("user", caller.UserId, caller.Username, "api");

        /// <summary>The environment named by the caller (API specification, section 2.2): required in mixed mode
        /// and implied otherwise.</summary>
        private InstallationEnvironment? Environment(string? name)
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

        /// <summary>Refuses without the permission: 403, audited as <c>authorization.denied</c> in a transaction of
        /// its own. Called under the gate, outside any transaction: the secret service begins its own.</summary>
        private IResult Denied(HttpContext http, ApiPrincipal caller, string permission, string operation, SecretMetadata? secret, string environmentId)
        {
            using var transaction = PlatformDatabase.BeginShared(connection);
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, "authorization.denied", secret is null ? null : "secret", secret?.Id, secret?.Name,
                environmentId, "api", "denied", http.TraceIdentifier,
                new JsonObject { ["code"] = "permission.denied", ["permission"] = permission, ["operation"] = operation }.ToJsonString()));
            transaction.Commit();
            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        private static bool IsId(string? text) => text is { Length: 36 } && Guid.TryParseExact(text, "D", out _);

        private static string ETag(long revision) => $"\"{revision.ToString(CultureInfo.InvariantCulture)}\"";

        private static IResult EnvironmentProblem(HttpContext http) =>
            Invalid(http, "environment names an environment of the installation; it is required in mixed mode");

        private static IResult Invalid(HttpContext http, string detail) =>
            PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

        private static IResult Malformed(HttpContext http) =>
            PublicApi.ProblemResult(http, 400, "request.malformed", "The body is not a JSON object", null);

        private static IResult NotFound(HttpContext http) => PublicApi.ProblemResult(http, 404, "resource.not_found", "Not found", null);

        private static IResult Json(JsonObject body, int status = 200) =>
            Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, status);
    }

    private sealed record CreateFields(string? Environment, string? Name, string? Type, string? Description, (int Start, int Length)? Value);
}
