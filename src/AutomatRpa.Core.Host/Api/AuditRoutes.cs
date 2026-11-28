using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the audit routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes; every use takes its gate.</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Clock">The clock.</param>
public sealed record AuditRouteServices(SqliteConnection Connection, Func<Installation?> Installation, TimeProvider Clock);

/// <summary>The audit trail for the Auditor (RF-020, DEC-135; API specification, section 4.9): <c>GET
/// /audit/events</c>, newest first by pages, and <c>GET /audit/events/export</c>, every matching record oldest
/// first as NDJSON with the chain's hashes. Both need <c>audit.read</c>: the records of an environment need it
/// there, the records of the installation (logins, local commands, the mode) need it in every environment. An
/// export is itself audited, with its filter. There is no route that changes or removes a record (CA-020.2).</summary>
public static class AuditRoutes
{
    /// <summary>The permission each operation needs, as <c>x-permission</c> in the OpenAPI document (CA-017.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /audit/events"] = Identity.Permissions.AuditRead,
        ["GET /audit/events/export"] = Identity.Permissions.AuditRead,
    };

    private static readonly string[] ResultValues = ["allowed", "denied", "failed"];

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, AuditRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/audit/events", (HttpContext http) => handlers.List(http));
        api.MapGet("/audit/events/export", (HttpContext http) => handlers.Export(http));
    }

    private sealed class Handlers(AuditRouteServices services)
    {
        private readonly SqliteConnection connection = services.Connection;
        private readonly AuditTrail audit = new(services.Connection, services.Clock);
        private readonly AuditQueries queries = new(services.Connection);

        public IResult List(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Scope(caller) is not { } scope)
            {
                return Denied(http, caller, "audit.list");
            }

            if (Filter(http, scope, out var filter) is { } invalid)
            {
                return invalid;
            }

            var limitText = http.Request.Query["limit"].ToString();
            var limit = 50;
            if (limitText.Length > 0 && (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 200))
            {
                return Invalid(http, "limit is an integer from 1 to 200");
            }

            long? before = null;
            if (http.Request.Query["cursor"].ToString() is { Length: > 0 } cursor)
            {
                if (Cursor(cursor) is not { } position)
                {
                    return Invalid(http, "the cursor is not one this route gave");
                }

                before = position;
            }

            var rows = queries.List(filter!, before, limit + 1);
            var items = new JsonArray();
            foreach (var row in rows.Take(limit))
            {
                items.Add(Describe(row, scope.Names));
            }

            var next = rows.Count > limit
                ? Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"a:{rows[limit - 1].Id}")))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_')
                : null;
            var body = new JsonObject { ["items"] = items, ["page"] = new JsonObject { ["limit"] = limit, ["nextCursor"] = next } };

            return Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8);
        }

        public IResult Export(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Scope(caller) is not { } scope)
            {
                return Denied(http, caller, "audit.export");
            }

            if (Filter(http, scope, out var filter) is { } invalid)
            {
                return invalid;
            }

            var query = new JsonObject();
            foreach (var (key, value) in http.Request.Query.Where(q => q.Key is "environment" or "action" or "actor" or "result" or "targetKind" or "targetId" or "from" or "to"))
            {
                query[key] = value.ToString().Length > 200 ? value.ToString()[..200] : value.ToString();
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                Append(http, caller, "audit.export", "allowed", new JsonObject { ["filter"] = query });
                tx.Commit();
            }

            http.Response.Headers.ContentDisposition = "attachment; filename=\"audit-events.ndjson\"";
            return Results.Stream(async stream =>
            {
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024);
                foreach (var row in queries.Export(filter!))
                {
                    await writer.WriteAsync(Describe(row, scope.Names).ToJsonString()).ConfigureAwait(false);
                    await writer.WriteAsync('\n').ConfigureAwait(false);
                }
            }, "application/x-ndjson; charset=utf-8");
        }

        /// <summary>The environments where the caller reads the trail, and whether it reads the installation's
        /// records too; null when it reads none.</summary>
        private AuditScope? Scope(ApiPrincipal caller)
        {
            var environments = services.Installation()?.Environments ?? [];
            var readable = environments.Where(e => Identity.Permissions.Allows(caller.Roles, Identity.Permissions.AuditRead, e.Id)).ToList();
            return readable.Count == 0 ? null
                : new AuditScope([.. readable.Select(e => e.Id)], readable.Count == environments.Count, environments.ToDictionary(e => e.Id, e => e.Name, StringComparer.Ordinal));
        }

        private static IResult? Filter(HttpContext http, AuditScope scope, out AuditFilter? filter)
        {
            filter = null;
            var query = http.Request.Query;
            string? Text(string name, int max)
            {
                var value = query[name].ToString();
                return value.Length is 0 ? null : value.Length > max ? throw new ArgumentException($"{name} has at most {max} characters") : value;
            }

            try
            {
                string? environment = null;
                var installationOnly = false;
                if (Text("environment", 64) is { } name)
                {
                    if (name == "none")
                    {
                        installationOnly = true;
                    }
                    else
                    {
                        environment = scope.Names.FirstOrDefault(n => n.Value == name).Key;
                        if (environment is null || !scope.Environments.Contains(environment))
                        {
                            return Invalid(http, "environment names an environment where the caller reads the trail, or none for the installation's records");
                        }
                    }
                }

                var result = Text("result", 10);
                if (result is not null && !ResultValues.Contains(result, StringComparer.Ordinal))
                {
                    return Invalid(http, "result is allowed, denied or failed");
                }

                long? from = null;
                long? to = null;
                if (Text("from", 40) is { } fromText)
                {
                    from = Instant(fromText) ?? throw new ArgumentException("from is an RFC 3339 date and time with its offset");
                }

                if (Text("to", 40) is { } toText)
                {
                    to = Instant(toText) ?? throw new ArgumentException("to is an RFC 3339 date and time with its offset");
                }

                if (installationOnly && !scope.Installation)
                {
                    return Invalid(http, "the installation's records need audit.read in every environment");
                }

                filter = new AuditFilter(installationOnly ? [] : scope.Environments, scope.Installation && environment is null, environment, Text("action", 100),
                    Text("actor", 200), result, Text("targetKind", 50), Text("targetId", 100), from, to);
                return null;
            }
            catch (ArgumentException invalid)
            {
                return Invalid(http, invalid.Message);
            }
        }

        private static long? Instant(string text) =>
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) && (text.EndsWith('Z') || text.Contains('+') || text.LastIndexOf('-') > 9)
                ? parsed.ToUnixTimeMilliseconds()
                : null;

        private static long? Cursor(string cursor)
        {
            try
            {
                var padded = cursor.Replace('-', '+').Replace('_', '/');
                padded += new string('=', (4 - (padded.Length % 4)) % 4);
                var text = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
                return text.StartsWith("a:", StringComparison.Ordinal) && long.TryParse(text[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
                    ? id
                    : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static JsonObject Describe(AuditRecord row, IReadOnlyDictionary<string, string> names) => new()
        {
            ["id"] = row.Id,
            ["at"] = DateTimeOffset.FromUnixTimeMilliseconds(row.At).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["actor"] = new JsonObject { ["kind"] = row.ActorKind, ["id"] = row.ActorId, ["label"] = row.ActorLabel },
            ["action"] = row.Action,
            ["target"] = row.TargetKind is null && row.TargetId is null ? null
                : new JsonObject { ["kind"] = row.TargetKind, ["id"] = row.TargetId, ["label"] = row.TargetLabel },
            ["environment"] = row.EnvironmentId is null ? null : names.TryGetValue(row.EnvironmentId, out var name) ? name : row.EnvironmentId,
            ["source"] = row.Source,
            ["sourceAddress"] = row.SourceAddress,
            ["result"] = row.Result,
            ["correlationId"] = row.CorrelationId,
            ["detail"] = JsonNode.Parse(row.DetailJson),
            ["previousHash"] = row.PreviousHash,
            ["hash"] = row.Hash,
        };

        private IResult Denied(HttpContext http, ApiPrincipal caller, string operation)
        {
            lock (PlatformDatabase.Gate(connection))
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                Append(http, caller, "authorization.denied", "denied",
                    new JsonObject { ["code"] = "permission.denied", ["permission"] = Identity.Permissions.AuditRead, ["operation"] = operation });
                tx.Commit();
            }

            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", "audit.read is required");
        }

        private void Append(HttpContext http, ApiPrincipal caller, string action, string result, JsonObject detail) =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, "audit_trail", null, null, null, "api", result, http.TraceIdentifier,
                detail.ToJsonString()));

        private static IResult Invalid(HttpContext http, string detail) =>
            PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);
    }

    private sealed record AuditScope(IReadOnlyCollection<string> Environments, bool Installation, IReadOnlyDictionary<string, string> Names);
}
