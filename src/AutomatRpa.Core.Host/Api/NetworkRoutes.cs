using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>The services of the allowed network destinations routes.</summary>
public sealed record NetworkRouteServices(SqliteConnection Connection, Func<Installation?> Installation, TimeProvider Clock);

/// <summary>The allowed network destinations of an environment (RF-029, DEC-141; API specification, section 4.9,
/// <c>network.manage</c>): read and replaced whole, with the list's digest as its version (<c>ETag</c>,
/// <c>If-Match</c>), and every change audited with what was added and removed (CA-029.3). The list reaches the
/// agents in the session welcome and in each dispatch; an agent starts no attempt until its slot rule was applied
/// for the same digest by its local CLI (DEC-96, fail closed).</summary>
public static class NetworkRoutes
{
    private const int MaxBody = 256 * 1024;

    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1, CA-019.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /network-allowlist"] = Identity.Permissions.NetworkManage,
        ["PUT /network-allowlist"] = Identity.Permissions.NetworkManage,
    };

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, NetworkRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/network-allowlist", (HttpContext http) => handlers.Get(http));
        api.MapPut("/network-allowlist", Task<IResult> (HttpContext http) => handlers.Put(http));
    }

    private sealed class Handlers(NetworkRouteServices services)
    {
        private readonly SqliteConnection connection = services.Connection;
        private readonly AuditTrail audit = new(services.Connection, services.Clock);
        private readonly NetworkAllowlists lists = new(services.Connection, services.Clock);

        /// <summary>GET /network-allowlist[?environment=name].</summary>
        public IResult Get(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of this installation (required in mixed mode)");
            }

            lock (PlatformDatabase.Gate(connection))
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.NetworkManage, environment.Id, null))
                {
                    return Denied(http, caller, "network.allowlist.read", environment.Id);
                }

                var list = lists.Allowed(environment.Id);
                http.Response.Headers.ETag = ETag(list.Digest);
                return Json(ListJson(environment, list));
            }
        }

        /// <summary>PUT /network-allowlist[?environment=name]: {items: [{host, port, description?}]} replaces the whole list.</summary>
        public async Task<IResult> Put(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return PublicApi.ProblemResult(http, 400, "request.malformed", "The body is not a JSON object", null);
            }

            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of this installation (required in mixed mode)");
            }

            lock (PlatformDatabase.Gate(connection))
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.NetworkManage, environment.Id, null))
                {
                    return Denied(http, caller, "network.allowlist.replace", environment.Id);
                }
            }

            if (Items(body) is not { } items)
            {
                return Invalid(http,
                    "items is an array of {host, port, description?}: host a DNS name or an IP address (no wildcard, range or flow), port from 1 to 65535, description of at most 200 characters");
            }

            if (NetworkAllowlists.Problem(items) is { } problem)
            {
                return Invalid(http, problem);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                var given = http.Request.Headers.IfMatch.ToString();
                if (given.Length > 0 && given != "*" && given != ETag(lists.Allowed(environment.Id).Digest))
                {
                    return PublicApi.ProblemResult(http, 412, "concurrency.stale", "The list changed since it was read", null);
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                var (before, after) = lists.Replace(environment.Id, items, caller.Username);
                var old = before.Destinations.Select(Key).ToHashSet(StringComparer.Ordinal);
                var now = after.Destinations.Select(Key).ToHashSet(StringComparer.Ordinal);
                Audit(http, caller, "network.allowlist.replace", environment.Id, "allowed", new JsonObject
                {
                    ["environment"] = environment.Name,
                    ["digestBefore"] = before.Digest,
                    ["digest"] = after.Digest,
                    ["added"] = new JsonArray([.. now.Except(old).Order(StringComparer.Ordinal).Select(k => (JsonNode?)k)]),
                    ["removed"] = new JsonArray([.. old.Except(now).Order(StringComparer.Ordinal).Select(k => (JsonNode?)k)]),
                    ["count"] = after.Destinations.Count,
                });
                transaction.Commit();
                http.Response.Headers.ETag = ETag(after.Digest);
                return Json(ListJson(environment, after));
            }
        }

        /// <summary>The destinations of the body, normalized; null when one is not a destination or names a flow.</summary>
        private static List<AllowedDestination>? Items(JsonObject body)
        {
            if (body["items"] is not JsonArray array || body.Any(p => p.Key is not "items"))
            {
                return null;
            }

            var items = new List<AllowedDestination>();
            foreach (var node in array)
            {
                if (node is not JsonObject item || item.Any(p => p.Key is not ("host" or "port" or "description"))
                    || item["host"] is not JsonValue hostValue || !hostValue.TryGetValue<string>(out var host) || NetworkAllowlistDigest.Normalize(host) is not { } normalized
                    || item["port"] is not JsonValue portValue || !portValue.TryGetValue<int>(out var port))
                {
                    return null;
                }

                string? description = null;
                if (item["description"] is { } text && (text is not JsonValue v || !v.TryGetValue(out description)))
                {
                    return null;
                }

                items.Add(new AllowedDestination(normalized, port, description));
            }

            return items;
        }

        /// <summary>The environment of the query, implied when the installation has only one (API specification,
        /// parameter <c>environment</c>).</summary>
        private InstallationEnvironment? Environment(HttpContext http)
        {
            if (services.Installation() is not { } installation)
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

        private static JsonObject ListJson(InstallationEnvironment environment, NetworkAllowlistSnapshot list) => new()
        {
            ["environment"] = environment.Name,
            ["digest"] = list.Digest,
            ["items"] = new JsonArray([.. list.Destinations.Select(d => (JsonNode?)new JsonObject { ["host"] = d.Host, ["port"] = d.Port, ["description"] = d.Description })]),
        };

        private static string Key(AllowedDestination destination) => $"{destination.Host}:{destination.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

        private static string ETag(string digest) => $"\"{digest}\"";

        private IResult Denied(HttpContext http, ApiPrincipal caller, string action, string environmentId)
        {
            using (var transaction = PlatformDatabase.BeginShared(connection))
            {
                Audit(http, caller, "authorization.denied", environmentId, "denied",
                    new JsonObject { ["code"] = "permission.denied", ["permission"] = Identity.Permissions.NetworkManage, ["operation"] = action });
                transaction.Commit();
            }

            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        private void Audit(HttpContext http, ApiPrincipal caller, string action, string environmentId, string result, JsonObject detail) =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, "network_allowlist", environmentId, null, environmentId, "api", result,
                http.TraceIdentifier, detail.ToJsonString()));

        private static async Task<JsonObject?> Body(HttpContext http)
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted).ConfigureAwait(false);
            if (buffer.Length > MaxBody)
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

        private static IResult Invalid(HttpContext http, string detail) => PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

        private static IResult Json(JsonObject body) => Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, 200);
    }
}
