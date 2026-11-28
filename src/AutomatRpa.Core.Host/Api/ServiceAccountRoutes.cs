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

/// <summary>What the service account routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes; every use takes its gate.</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Clock">The clock.</param>
public sealed record ServiceAccountRouteServices(SqliteConnection Connection, Func<Installation?> Installation, TimeProvider Clock);

/// <summary>Service accounts and their tokens (RF-017, RF-019, CA-017.4, CA-019.4, CA-019.5, DEC-136; API
/// specification, section 4.1): <c>users.manage</c> in an environment lets a caller see and create accounts;
/// a token's scope may name only environments where the caller holds it on the whole environment, and changing,
/// disabling or removing an account, or revoking a token, needs it in every environment its tokens reach. The value
/// of a token appears once, in the answer that creates it; no list, record or log carries it.</summary>
public static class ServiceAccountRoutes
{
    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /service-accounts"] = Identity.Permissions.UsersManage,
        ["POST /service-accounts"] = Identity.Permissions.UsersManage,
        ["GET /service-accounts/{accountId}"] = Identity.Permissions.UsersManage,
        ["PATCH /service-accounts/{accountId}"] = Identity.Permissions.UsersManage,
        ["DELETE /service-accounts/{accountId}"] = Identity.Permissions.UsersManage,
        ["GET /service-accounts/{accountId}/tokens"] = Identity.Permissions.UsersManage,
        ["POST /service-accounts/{accountId}/tokens"] = Identity.Permissions.UsersManage,
        ["DELETE /service-accounts/{accountId}/tokens/{tokenId}"] = Identity.Permissions.UsersManage,
    };

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, ServiceAccountRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/service-accounts", (HttpContext http) => handlers.List(http));
        api.MapPost("/service-accounts", Task<IResult> (HttpContext http) => handlers.Create(http));
        api.MapGet("/service-accounts/{accountId}", (HttpContext http, string accountId) => handlers.Get(http, accountId));
        api.MapPatch("/service-accounts/{accountId}", Task<IResult> (HttpContext http, string accountId) => handlers.Update(http, accountId));
        api.MapDelete("/service-accounts/{accountId}", (HttpContext http, string accountId) => handlers.Delete(http, accountId));
        api.MapGet("/service-accounts/{accountId}/tokens", (HttpContext http, string accountId) => handlers.Tokens(http, accountId));
        api.MapPost("/service-accounts/{accountId}/tokens", Task<IResult> (HttpContext http, string accountId) => handlers.Issue(http, accountId));
        api.MapDelete("/service-accounts/{accountId}/tokens/{tokenId}", (HttpContext http, string accountId, string tokenId) => handlers.Revoke(http, accountId, tokenId));
    }

    private sealed class Handlers(ServiceAccountRouteServices services)
    {
        private readonly SqliteConnection connection = services.Connection;
        private readonly AuditTrail audit = new(services.Connection, services.Clock);
        private readonly ServiceAccounts accounts = new(services.Connection, new AuditTrail(services.Connection, services.Clock), services.Clock);

        public IResult List(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "service_account.list", null);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                return Json(new JsonObject { ["items"] = new JsonArray([.. accounts.List().Select(a => (JsonNode)AccountJson(a))]) });
            }
        }

        public async Task<IResult> Create(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "service_account.create", null);
            }

            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                try
                {
                    var created = accounts.Create(Text(body, "name") ?? string.Empty, Text(body, "description"), Actor(caller));
                    tx.Commit();
                    http.Response.Headers.ETag = ETag(created.Version);
                    return Json(AccountJson(created), 201);
                }
                catch (ArgumentException invalid)
                {
                    return Invalid(http, invalid.Message);
                }
                catch (InvalidOperationException)
                {
                    return PublicApi.ProblemResult(http, 409, "service_account.exists", "A service account with this name exists", null);
                }
            }
        }

        public IResult Get(HttpContext http, string accountId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "service_account.read", Bounded(accountId));
            }

            lock (PlatformDatabase.Gate(connection))
            {
                if (accounts.Find(accountId) is not { } account)
                {
                    return NotFound(http);
                }

                http.Response.Headers.ETag = ETag(account.Version);
                return Json(AccountJson(account));
            }
        }

        public async Task<IResult> Update(HttpContext http, string accountId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "service_account.update", Bounded(accountId));
            }

            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                if (accounts.Find(accountId) is not { } account)
                {
                    return NotFound(http);
                }

                if (!ManagesReach(caller, accountId))
                {
                    tx.Dispose();
                    return Denied(http, caller, "service_account.update", accountId);
                }

                if (http.Request.Headers.IfMatch.ToString() is { Length: > 0 } match && match != ETag(account.Version))
                {
                    return PublicApi.ProblemResult(http, 412, "precondition.failed", "The service account changed", null);
                }

                try
                {
                    var updated = accounts.Update(accountId, Text(body, "description"), body.ContainsKey("description"), Text(body, "status"), Actor(caller))!;
                    tx.Commit();
                    http.Response.Headers.ETag = ETag(updated.Version);
                    return Json(AccountJson(updated));
                }
                catch (ArgumentException invalid)
                {
                    return Invalid(http, invalid.Message);
                }
            }
        }

        public IResult Delete(HttpContext http, string accountId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "service_account.delete", Bounded(accountId));
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                if (accounts.Find(accountId) is null)
                {
                    return NotFound(http);
                }

                if (!ManagesReach(caller, accountId))
                {
                    tx.Dispose();
                    return Denied(http, caller, "service_account.delete", accountId);
                }

                accounts.Delete(accountId, Actor(caller));
                tx.Commit();
                return Results.NoContent();
            }
        }

        public IResult Tokens(HttpContext http, string accountId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "service_account.token_list", Bounded(accountId));
            }

            lock (PlatformDatabase.Gate(connection))
            {
                if (accounts.Find(accountId) is null)
                {
                    return NotFound(http);
                }

                var names = Names();
                return Json(new JsonObject { ["items"] = new JsonArray([.. accounts.Tokens(accountId).Select(t => (JsonNode)TokenJson(t, names))]) });
            }
        }

        public async Task<IResult> Issue(HttpContext http, string accountId)
        {
            var caller = ApiCaller.Of(http)!;
            var managed = Managed(caller);
            if (managed.Count == 0)
            {
                return Denied(http, caller, "service_account.token_create", Bounded(accountId));
            }

            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            if (Text(body, "expiresAt") is not { } expiresText
                || !DateTimeOffset.TryParse(expiresText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiresAt)
                || !(expiresText.EndsWith('Z') || expiresText.Contains('+') || expiresText.LastIndexOf('-') > 9))
            {
                return Invalid(http, "expiresAt is an RFC 3339 date and time with its offset");
            }

            if (body["scopes"] is not JsonArray list || list.Count == 0)
            {
                return Invalid(http, "scopes lists at least one permission with its environment");
            }

            var scopes = new List<TokenScope>();
            foreach (var entry in list)
            {
                if (entry is not JsonObject scope || Text(scope, "permission") is not { } permission || Text(scope, "environment") is not { } environmentName)
                {
                    return Invalid(http, "each scope has a permission and an environment");
                }

                if (managed.FirstOrDefault(e => e.Name == environmentName) is not { } environment)
                {
                    return Invalid(http, "each scope names an environment where the caller manages users");
                }

                scopes.Add(new TokenScope(permission, environment.Id, Text(scope, "flowId"), Text(scope, "folderId")));
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                try
                {
                    if (accounts.IssueToken(accountId, Text(body, "name") ?? string.Empty, expiresAt, scopes, Actor(caller)) is not { } issued)
                    {
                        return NotFound(http);
                    }

                    tx.Commit();
                    var json = TokenJson(issued.Token, Names());
                    json["value"] = issued.Value;
                    return Json(json, 201);
                }
                catch (ArgumentException invalid)
                {
                    return Invalid(http, invalid.Message);
                }
            }
        }

        public IResult Revoke(HttpContext http, string accountId, string tokenId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "auth.token.revoke", Bounded(tokenId));
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                if (accounts.Find(accountId) is null || accounts.Tokens(accountId).FirstOrDefault(t => t.Id == tokenId) is not { } token)
                {
                    return NotFound(http);
                }

                if (!token.Scopes.All(s => Allows(caller, s.EnvironmentId)))
                {
                    tx.Dispose();
                    return Denied(http, caller, "auth.token.revoke", tokenId);
                }

                if (token.RevokedAt is null)
                {
                    accounts.RevokeToken(tokenId, Actor(caller));
                    tx.Commit();
                }

                return Results.NoContent();
            }
        }

        private List<InstallationEnvironment> Managed(ApiPrincipal caller) =>
            [.. (services.Installation()?.Environments ?? []).Where(e => Allows(caller, e.Id))];

        private static bool Allows(ApiPrincipal caller, string environmentId) =>
            Identity.Permissions.Allows(caller.Roles, Identity.Permissions.UsersManage, environmentId);

        /// <summary>Whether the caller manages every environment the account's active tokens reach. The caller holds
        /// the gate.</summary>
        private bool ManagesReach(ApiPrincipal caller, string accountId) =>
            accounts.Tokens(accountId).Where(t => t.RevokedAt is null).SelectMany(t => t.Scopes).All(s => Allows(caller, s.EnvironmentId));

        private Dictionary<string, string> Names() =>
            (services.Installation()?.Environments ?? []).ToDictionary(e => e.Id, e => e.Name, StringComparer.Ordinal);

        private static JsonObject AccountJson(ServiceAccountRecord account) => new()
        {
            ["id"] = account.Id,
            ["name"] = account.Name,
            ["description"] = account.Description,
            ["status"] = account.Status,
            ["createdBy"] = account.CreatedBy,
            ["createdAt"] = Time(account.CreatedAt),
            ["version"] = account.Version,
        };

        private static JsonObject TokenJson(ServiceTokenRecord token, Dictionary<string, string> names) => new()
        {
            ["id"] = token.Id,
            ["name"] = token.Name,
            ["prefix"] = token.Prefix,
            ["createdBy"] = token.CreatedBy,
            ["createdAt"] = Time(token.CreatedAt),
            ["expiresAt"] = Time(token.ExpiresAt),
            ["revokedAt"] = token.RevokedAt is { } revoked ? Time(revoked) : null,
            ["lastUsedAt"] = token.LastUsedAt is { } used ? Time(used) : null,
            ["scopes"] = new JsonArray([.. token.Scopes.Select(s => (JsonNode)new JsonObject
            {
                ["permission"] = s.Permission,
                ["environment"] = names.TryGetValue(s.EnvironmentId, out var name) ? name : s.EnvironmentId,
                ["flowId"] = s.FlowId,
                ["folderId"] = s.FolderId,
            })]),
        };

        private static string Time(long at) =>
            DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        private static AuditActor Actor(ApiPrincipal caller) => new("user", caller.UserId, caller.Username, "api");

        private IResult Denied(HttpContext http, ApiPrincipal caller, string operation, string? targetId)
        {
            lock (PlatformDatabase.Gate(connection))
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                audit.Append(new AuditEntry("user", caller.UserId, caller.Username, "authorization.denied", "service_account", targetId, null, null, "api", "denied",
                    http.TraceIdentifier,
                    new JsonObject { ["code"] = "permission.denied", ["permission"] = Identity.Permissions.UsersManage, ["operation"] = operation }.ToJsonString()));
                tx.Commit();
            }

            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", "users.manage is required");
        }

        /// <summary>An id from the path as an audit target: only when it has the shape of one.</summary>
        private static string? Bounded(string id) => id is { Length: <= 64 } ? id : null;

        private static async Task<JsonObject?> Body(HttpContext http)
        {
            try
            {
                return await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted).ConfigureAwait(false) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? Text(JsonObject body, string name) =>
            body[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        private static string ETag(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

        private static IResult Invalid(HttpContext http, string detail) =>
            PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

        private static IResult Malformed(HttpContext http) =>
            PublicApi.ProblemResult(http, 400, "request.malformed", "The body is not a JSON object", null);

        private static IResult NotFound(HttpContext http) => PublicApi.ProblemResult(http, 404, "resource.not_found", "Not found", null);

        private static IResult Json(JsonObject body, int status = 200) =>
            Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, status);
    }
}
