using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

/// <summary>What the configuration and settings routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes; every use takes its gate, and the audit
/// trail works on it, so a change and its record commit together (RF-020).</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Clock">The clock.</param>
public sealed record ConfigRouteServices(SqliteConnection Connection, Func<Installation?> Installation, TimeProvider Clock);

/// <summary>The configuration values of an environment and its retention settings (RF-010, CA-010.6, DEC-79; API
/// specification, section 4.2). Reading the values needs <c>config.read</c>; writing them and the settings needs
/// <c>settings.manage</c>, held by the Administrator, on the whole environment. Every change is audited in its
/// transaction, with the name and the versions and never the value (RF-020). The environment is named by the
/// caller, as in the flow routes (section 2.2). <c>GET /settings</c> and <c>PUT /settings/{key}</c> deliver only the
/// three retention keys in M4.</summary>
public static partial class ConfigRoutes
{
    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /configs"] = Identity.Permissions.ConfigRead,
        ["PUT /configs/{name}"] = Identity.Permissions.SettingsManage,
        ["DELETE /configs/{name}"] = Identity.Permissions.SettingsManage,
        ["GET /settings"] = Identity.Permissions.SettingsManage,
        ["PUT /settings/{key}"] = Identity.Permissions.SettingsManage,
        ["GET /settings/notifications/mail"] = Identity.Permissions.SettingsManage,
        ["PUT /settings/notifications/mail"] = Identity.Permissions.SettingsManage,
        ["DELETE /settings/notifications/mail"] = Identity.Permissions.SettingsManage,
    };

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, ConfigRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/configs", (HttpContext http) => handlers.List(http));
        api.MapPut("/configs/{name}", Task<IResult> (HttpContext http, string name) => handlers.Put(http, name));
        api.MapDelete("/configs/{name}", (HttpContext http, string name) => handlers.Delete(http, name));
        api.MapGet("/settings", (HttpContext http) => handlers.ListSettings(http));
        api.MapPut("/settings/{key}", Task<IResult> (HttpContext http, string key) => handlers.PutSetting(http, key));
        api.MapGet("/settings/notifications/mail", (HttpContext http) => handlers.GetMail(http));
        api.MapPut("/settings/notifications/mail", Task<IResult> (HttpContext http) => handlers.PutMail(http));
        api.MapDelete("/settings/notifications/mail", (HttpContext http) => handlers.DeleteMail(http));
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    private sealed class Handlers(ConfigRouteServices services)
    {
        private readonly SqliteConnection connection = services.Connection;
        private readonly AuditTrail audit = new(services.Connection, services.Clock);
        private readonly ConfigValues values = new(services.Connection, services.Clock);

        private readonly MailSettingsStore mail = new(services.Connection, () => services.Installation()?.Id, services.Clock);

        private Lock Gate => PlatformDatabase.Gate(connection);

        // RF-015, DEC-126: the mail server of the notifications is of the whole installation, so it needs
        // settings.manage on every environment; it holds no password, only the name of a vault secret.
        public IResult GetMail(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (InstallationDenied(http, caller, "settings.read") is { } denied)
                {
                    return denied;
                }

                return mail.Current() is { } current ? Json(MailJson(current)) : NotFound(http);
            }
        }

        public async Task<IResult> PutMail(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            if (services.Installation() is not { } installation)
            {
                return NotFound(http);
            }

            if (ParseMail(body, installation) is not { } settings)
            {
                return Invalid(http,
                    "the body is {host, port, tls: starttls | implicit, sender, runLinkBase, credential?: {environment, secret}} with a DNS host, a plain sender address and an https runLinkBase");
            }

            if (MailSettingsStore.Problem(settings) is { } problem)
            {
                return Invalid(http, problem);
            }

            lock (Gate)
            {
                if (InstallationDenied(http, caller, "settings.update") is { } denied)
                {
                    return denied;
                }

                using var tx = PlatformDatabase.BeginShared(connection);
                var had = mail.Current() is not null;
                mail.Write(settings, caller.Username);
                Audit(http, caller, "settings.update", MailSettingsStore.Key, installation.Environments[0].Id, new JsonObject
                {
                    ["key"] = MailSettingsStore.Key,
                    ["created"] = !had,
                    ["host"] = settings.Host,
                    ["port"] = settings.Port,
                    ["tls"] = settings.Tls == Abstractions.Notifications.MailTlsMode.Implicit ? "implicit" : "starttls",
                    ["credential"] = settings.CredentialSecret,
                });
                tx.Commit();
                return Json(MailJson(settings));
            }
        }

        public IResult DeleteMail(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (services.Installation() is not { } installation)
            {
                return NotFound(http);
            }

            lock (Gate)
            {
                if (InstallationDenied(http, caller, "settings.update") is { } denied)
                {
                    return denied;
                }

                using var tx = PlatformDatabase.BeginShared(connection);
                if (mail.Current() is null)
                {
                    return NotFound(http);
                }

                mail.Write(null, caller.Username);
                Audit(http, caller, "settings.delete", MailSettingsStore.Key, installation.Environments[0].Id, new JsonObject { ["key"] = MailSettingsStore.Key });
                tx.Commit();
                return Results.NoContent();
            }
        }

        private IResult? InstallationDenied(HttpContext http, ApiPrincipal caller, string action)
        {
            var environments = services.Installation()?.Environments ?? [];
            var missing = environments.FirstOrDefault(e => !Identity.Permissions.Allows(caller.Roles, Identity.Permissions.SettingsManage, e.Id));
            if (environments.Count == 0)
            {
                return NotFound(http);
            }

            return missing is null ? null : Denied(http, caller, action, Identity.Permissions.SettingsManage, missing.Id);
        }

        private static Abstractions.Notifications.MailSettings? ParseMail(JsonObject body, Installation installation)
        {
            static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
            var tls = Text(body["tls"]) switch
            {
                "implicit" => Abstractions.Notifications.MailTlsMode.Implicit,
                "starttls" => Abstractions.Notifications.MailTlsMode.StartTls,
                _ => (Abstractions.Notifications.MailTlsMode?)null,
            };
            if (tls is null || Text(body["host"]) is not { } host || Text(body["sender"]) is not { } sender || Text(body["runLinkBase"]) is not { } link
                || body["port"] is not JsonValue port || !port.TryGetValue<int>(out var number))
            {
                return null;
            }

            string? environmentId = null, secret = null;
            if (body["credential"] is { } credential)
            {
                if (credential is not JsonObject c || Text(c["environment"]) is not { } name || Text(c["secret"]) is not { } named
                    || installation.Environments.FirstOrDefault(e => e.Name == name) is not { } environment)
                {
                    return null;
                }

                (environmentId, secret) = (environment.Id, named);
            }

            return new Abstractions.Notifications.MailSettings(host, number, tls.Value, sender, link, environmentId, secret);
        }

        private JsonObject MailJson(Abstractions.Notifications.MailSettings settings)
        {
            var json = MailSettingsStore.Json(settings);
            json["credential"] = settings.CredentialSecret is null ? null : new JsonObject
            {
                ["environment"] = services.Installation()?.Environments.FirstOrDefault(e => e.Id == settings.CredentialEnvironmentId)?.Name,
                ["secret"] = settings.CredentialSecret,
            };
            return json;
        }

        public IResult List(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
            }

            lock (Gate)
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.ConfigRead, environment.Id))
                {
                    return Denied(http, caller, "config.read", Identity.Permissions.ConfigRead, environment.Id);
                }

                return Json(new JsonObject { ["items"] = new JsonArray([.. values.List(environment.Id).Select(v => (JsonNode)ValueJson(environment, v))]) });
            }
        }

        public async Task<IResult> Put(HttpContext http, string name)
        {
            var caller = ApiCaller.Of(http)!;
            if (!Identifier().IsMatch(name))
            {
                return NotFound(http);
            }

            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
            }

            if (!body.TryGetPropertyValue("value", out var value) || value is null || Encoding.UTF8.GetByteCount(value.ToJsonString()) > ConfigValues.MaxValueBytes
                || (body["description"] is { } d && (d is not JsonValue dv || !dv.TryGetValue<string>(out var text) || text.Length > 500)))
            {
                return Invalid(http, $"value is a JSON value of at most {ConfigValues.MaxValueBytes} bytes, description a text of at most 500 characters");
            }

            if (!IfMatch(http, out var expected))
            {
                return Stale(http);
            }

            lock (Gate)
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.SettingsManage, environment.Id))
                {
                    return Denied(http, caller, "config.update", Identity.Permissions.SettingsManage, environment.Id);
                }

                using var tx = PlatformDatabase.BeginShared(connection);
                var before = values.Get(environment.Id, name)?.Version ?? 0;
                if (values.Put(environment.Id, name, value.DeepClone(), (string?)body["description"], caller.Username, expected) is not { } after)
                {
                    return Stale(http);
                }

                // CA-010.6: the change is audited with its versions, never the value.
                Audit(http, caller, "config.update", name, environment.Id, new JsonObject { ["name"] = name, ["before"] = before, ["after"] = after.Version });
                tx.Commit();
                http.Response.Headers.ETag = ETag(after.Version);
                return Json(ValueJson(environment, after));
            }
        }

        public IResult Delete(HttpContext http, string name)
        {
            var caller = ApiCaller.Of(http)!;
            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
            }

            lock (Gate)
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.SettingsManage, environment.Id))
                {
                    return Denied(http, caller, "config.delete", Identity.Permissions.SettingsManage, environment.Id);
                }

                using var tx = PlatformDatabase.BeginShared(connection);
                if (!Identifier().IsMatch(name) || values.Get(environment.Id, name) is not { } current)
                {
                    return NotFound(http);
                }

                values.Delete(environment.Id, name);
                Audit(http, caller, "config.delete", name, environment.Id, new JsonObject { ["name"] = name, ["before"] = current.Version });
                tx.Commit();
                return Results.NoContent();
            }
        }

        public IResult ListSettings(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
            }

            lock (Gate)
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.SettingsManage, environment.Id))
                {
                    return Denied(http, caller, "settings.read", Identity.Permissions.SettingsManage, environment.Id);
                }

                return Json(new JsonObject { ["items"] = new JsonArray([.. Settings(environment.Id).Select(s => (JsonNode)s)]) });
            }
        }

        public async Task<IResult> PutSetting(HttpContext http, string key)
        {
            var caller = ApiCaller.Of(http)!;
            if (!ConfigValues.RetentionKeys.Contains(key))
            {
                return NotFound(http);
            }

            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            if (Environment(http) is not { } environment)
            {
                return Invalid(http, "environment names an environment of the installation; it is required in mixed mode");
            }

            if (body["value"] is not JsonValue v || !v.TryGetValue<int>(out var days) || days is < 1 or > 36500)
            {
                return Invalid(http, "value is a whole number of days from 1 to 36500");
            }

            lock (Gate)
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.SettingsManage, environment.Id))
                {
                    return Denied(http, caller, "settings.update", Identity.Permissions.SettingsManage, environment.Id);
                }

                using var tx = PlatformDatabase.BeginShared(connection);
                var before = Settings(environment.Id).First(s => (string?)s["key"] == key)["value"]!.DeepClone();
                values.SetRetention(environment.Id, key, days, caller.Username);
                Audit(http, caller, "settings.update", key, environment.Id, new JsonObject { ["key"] = key, ["before"] = before, ["after"] = days });
                tx.Commit();
                return Json(Settings(environment.Id).First(s => (string?)s["key"] == key));
            }
        }

        /// <summary>The retention keys of an environment with their value in days, the default when not set.</summary>
        private List<JsonObject> Settings(string environmentId)
        {
            var retention = values.Retention(environmentId);
            return
            [
                new JsonObject { ["key"] = ConfigValues.RetentionKeys[0], ["value"] = (int)retention.Data.TotalDays },
                new JsonObject { ["key"] = ConfigValues.RetentionKeys[1], ["value"] = (int)retention.Detail.TotalDays },
                new JsonObject { ["key"] = ConfigValues.RetentionKeys[2], ["value"] = (int)retention.Summary.TotalDays },
            ];
        }

        private static JsonObject ValueJson(InstallationEnvironment environment, ConfigValue value) => new()
        {
            ["name"] = value.Name,
            ["environment"] = environment.Name,
            ["value"] = JsonNode.Parse(value.ValueJson),
            ["description"] = value.Description,
            ["updatedBy"] = value.UpdatedBy,
            ["updatedAt"] = RunRoutes.Time(value.UpdatedAt),
            ["version"] = value.Version,
        };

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

        private IResult Denied(HttpContext http, ApiPrincipal caller, string action, string permission, string environmentId)
        {
            var shared = PlatformDatabase.CurrentTransaction(connection);
            var own = shared is null ? PlatformDatabase.BeginShared(connection) : null;
            try
            {
                Audit(http, caller, "authorization.denied", null, environmentId,
                    new JsonObject { ["code"] = "permission.denied", ["permission"] = permission, ["operation"] = action }, "denied");
                own?.Commit();
            }
            finally
            {
                own?.Dispose();
            }

            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        private void Audit(HttpContext http, ApiPrincipal caller, string action, string? target, string environmentId, JsonObject detail, string result = "allowed") =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, target is null ? null : "config", target, target, environmentId, "api", result,
                http.TraceIdentifier, detail.ToJsonString()));

        private static async Task<JsonObject?> Body(HttpContext http)
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted).ConfigureAwait(false);
            try
            {
                return JsonNode.Parse(buffer.ToArray()) as JsonObject;
            }
            catch (JsonException)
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
