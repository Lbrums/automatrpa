using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Orchestration.State;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow.Types;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the persistent state routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes. Every use takes its
/// <c>PlatformDatabase.Gate</c>; the audit trail works on the same connection, so a correction and its record
/// commit together (RF-020, CA-028.6).</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Clock">The clock.</param>
public sealed record StateRouteServices(SqliteConnection Connection, Func<Installation?> Installation, TimeProvider Clock)
{
    /// <summary>The audit trail on <see cref="Connection"/>; by default <see cref="AuditTrail"/>.</summary>
    public IAuditTrail? Audit { get; init; }
}

/// <summary>The administration routes of the persistent variables of flows (RF-028; API specification, section
/// 4.7): list, read, correct and clear a variable, and declare a global one (provisional, DEC-121). Every route
/// needs <c>state.manage</c> on the whole of the variable's environment: a variable of an environment where the
/// caller holds no role answers 404, a missing permission 403 <c>permission.denied</c>, audited as
/// <c>authorization.denied</c>. Values are returned: state never holds secrets (RF-028). A correction needs
/// <c>If-Match</c> with the value revision and is audited in its own transaction, with the variable but never its
/// value (CA-028.6). Persistent tables (P1) come later.</summary>
public static class StateRoutes
{
    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1, CA-019.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /state/variables"] = Identity.Permissions.StateManage,
        ["POST /state/variables"] = Identity.Permissions.StateManage,
        ["GET /state/variables/{variableId}"] = Identity.Permissions.StateManage,
        ["PUT /state/variables/{variableId}"] = Identity.Permissions.StateManage,
        ["DELETE /state/variables/{variableId}"] = Identity.Permissions.StateManage,
    };

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, StateRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/state/variables", (HttpContext http) => handlers.List(http));
        api.MapPost("/state/variables", Task<IResult> (HttpContext http) => handlers.Declare(http));
        api.MapGet("/state/variables/{variableId}", (HttpContext http, string variableId) => handlers.Get(http, variableId));
        api.MapPut("/state/variables/{variableId}", Task<IResult> (HttpContext http, string variableId) => handlers.Correct(http, variableId));
        api.MapDelete("/state/variables/{variableId}", (HttpContext http, string variableId) => handlers.Clear(http, variableId));
    }

    private sealed class Handlers(StateRouteServices services)
    {
        private const int MaxWriters = 200;

        private readonly SqliteConnection connection = services.Connection;
        private readonly IAuditTrail audit = services.Audit ?? new AuditTrail(services.Connection, services.Clock);
        private readonly FlowState state = new(services.Clock);
        private readonly FlowQueries flows = new(services.Connection);

        public IResult List(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            var query = http.Request.Query;
            if (Environment(query["environment"].ToString() is { Length: > 0 } name ? name : null) is not { } environment)
            {
                return EnvironmentProblem(http);
            }

            string? flowId = null;
            if (query["flowId"].ToString() is { Length: > 0 } given)
            {
                if (!IsId(given))
                {
                    return Invalid(http, "flowId is a flow id");
                }

                flowId = given;
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                if (!Allowed(caller, environment.Id))
                {
                    return Denied(http, transaction, caller, "state.variable.list", null, null, null, environment.Id);
                }

                var rows = FlowState.List(transaction, environment.Id, flowId);
                transaction.Commit();
                return Json(new JsonObject { ["items"] = new JsonArray([.. rows.Select(v => (JsonNode?)VariableJson(v))]) });
            }
        }

        public IResult Get(HttpContext http, string variableId)
        {
            var caller = ApiCaller.Of(http)!;
            if (!IsId(variableId))
            {
                return NotFound(http);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                if (FlowState.Get(transaction, variableId) is not { } variable || !Sees(caller, variable.EnvironmentId))
                {
                    return NotFound(http);
                }

                if (!Allowed(caller, variable.EnvironmentId))
                {
                    return Denied(http, transaction, caller, "state.variable.read", "state_variable", variable.Id, variable.Name, variable.EnvironmentId);
                }

                transaction.Commit();
                http.Response.Headers.ETag = ETag(variable.Revision);
                return Json(VariableJson(variable));
            }
        }

        public async Task<IResult> Declare(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            // Authorized before the content is judged, as the other creations: a caller without state.manage anywhere
            // learns nothing of the names or types.
            if (!Managed(caller))
            {
                return DeniedAlone(http, caller, "state.variable.declare", null);
            }

            if (Environment(Text(body, "environment")) is not { } environment)
            {
                return EnvironmentProblem(http);
            }

            if (Text(body, "scope") is not "global")
            {
                return Invalid(http, "scope is global: flow variables are declared by their flow");
            }

            if (Text(body, "name") is not { } name || !ValidName(name))
            {
                return Invalid(http, "name is an identifier: a lowercase letter, then lowercase letters, digits and '_', up to 64 characters");
            }

            if (FlowType.Parse(Text(body, "type")) is not { } type)
            {
                return Invalid(http, "type is a type of the flow format, such as string, decimal or list<int>");
            }

            if (Writers(body) is not { } writers)
            {
                return Invalid(http, $"writers is a list of up to {MaxWriters.ToString(CultureInfo.InvariantCulture)} flow ids");
            }

            var value = body["value"];
            if (ValueProblem(http, type, value) is { } bad)
            {
                return bad;
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                if (!Allowed(caller, environment.Id))
                {
                    return Denied(http, transaction, caller, "state.variable.declare", null, null, name, environment.Id);
                }

                if (UnknownWriter(http, writers, environment.Id) is { } unknown)
                {
                    return unknown;
                }

                if (state.DeclareGlobal(transaction, environment.Id, name, type, value, writers, By(caller)) is not { } created)
                {
                    return PublicApi.ProblemResult(http, 409, "resource.name_taken", "A global variable with this name exists in the environment", null);
                }

                Audit(http, caller, "state.variable.declare", created, new JsonObject
                {
                    ["name"] = created.Name,
                    ["scope"] = created.Scope,
                    ["type"] = created.Type,
                    ["writers"] = Ids(created.Writers),
                    ["revision"] = created.Revision,
                });
                transaction.Commit();
                http.Response.Headers.Location = $"{PublicApi.Prefix}/state/variables/{created.Id}";
                http.Response.Headers.ETag = ETag(created.Revision);
                return Json(VariableJson(created), 201);
            }
        }

        public async Task<IResult> Correct(HttpContext http, string variableId)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            if (!IsId(variableId))
            {
                return NotFound(http);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                if (FlowState.Get(transaction, variableId) is not { } variable || !Sees(caller, variable.EnvironmentId))
                {
                    return NotFound(http);
                }

                if (!Allowed(caller, variable.EnvironmentId))
                {
                    return Denied(http, transaction, caller, "state.variable.correct", "state_variable", variable.Id, variable.Name, variable.EnvironmentId);
                }

                if (Precondition(http, variable, required: true) is { } failed)
                {
                    return failed;
                }

                if (!body.ContainsKey("value"))
                {
                    return Invalid(http, "value is required; null is the value of a variable never written");
                }

                IReadOnlyCollection<string>? writers = null;
                if (body.ContainsKey("writers"))
                {
                    if (variable.Scope != "global")
                    {
                        return Invalid(http, "writers apply only to a global variable");
                    }

                    if (Writers(body) is not { } given)
                    {
                        return Invalid(http, $"writers is a list of up to {MaxWriters.ToString(CultureInfo.InvariantCulture)} flow ids");
                    }

                    if (UnknownWriter(http, given, variable.EnvironmentId) is { } unknown)
                    {
                        return unknown;
                    }

                    writers = given;
                }

                var value = body["value"];
                if (ValueProblem(http, FlowType.Parse(variable.Type) ?? FlowType.ObjectType, value) is { } bad)
                {
                    return bad;
                }

                var corrected = state.Correct(transaction, variable, value, writers, By(caller));
                // CA-028.6: the correction and its record commit together; the detail never holds the value (RF-020).
                var detail = new JsonObject
                {
                    ["name"] = variable.Name,
                    ["scope"] = variable.Scope,
                    ["flowId"] = variable.FlowId,
                    ["oldRevision"] = variable.Revision,
                    ["newRevision"] = corrected.Revision,
                };
                if (writers is not null)
                {
                    detail["oldWriters"] = Ids(variable.Writers);
                    detail["newWriters"] = Ids(corrected.Writers);
                }

                Audit(http, caller, "state.variable.correct", corrected, detail);
                transaction.Commit();
                http.Response.Headers.ETag = ETag(corrected.Revision);
                return Json(VariableJson(corrected));
            }
        }

        public IResult Clear(HttpContext http, string variableId)
        {
            var caller = ApiCaller.Of(http)!;
            if (!IsId(variableId))
            {
                return NotFound(http);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                if (FlowState.Get(transaction, variableId) is not { } variable || !Sees(caller, variable.EnvironmentId))
                {
                    return NotFound(http);
                }

                if (!Allowed(caller, variable.EnvironmentId))
                {
                    return Denied(http, transaction, caller, "state.variable.clear", "state_variable", variable.Id, variable.Name, variable.EnvironmentId);
                }

                // If-Match is optional here: when given, a stale one is refused as for a correction.
                if (Precondition(http, variable, required: false) is { } failed)
                {
                    return failed;
                }

                FlowState.Delete(transaction, variable.Id);
                Audit(http, caller, "state.variable.clear", variable, new JsonObject
                {
                    ["name"] = variable.Name,
                    ["scope"] = variable.Scope,
                    ["flowId"] = variable.FlowId,
                    ["revision"] = variable.Revision,
                });
                transaction.Commit();
                return Results.NoContent();
            }
        }

        /// <summary>Whether <paramref name="text"/> is an id of the API: a UUID in its 36-character form (API
        /// specification, section 2.1). Anything else is refused before it reaches a query or the audit trail.</summary>
        private static bool IsId(string? text) => text is { Length: 36 } && Guid.TryParseExact(text, "D", out _);

        /// <summary>A name of the flow format (ADR-005, <c>$defs/identifier</c>).</summary>
        private static bool ValidName(string name) =>
            name.Length is >= 1 and <= 64 && name[0] is >= 'a' and <= 'z' && name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

        /// <summary>Whether the caller sees anything of the environment: any role there. Outside it, a variable answers 404.</summary>
        private static bool Sees(ApiPrincipal caller, string environmentId) => caller.Roles.Any(g => g.EnvironmentId == environmentId);

        /// <summary>Whether the caller holds <c>state.manage</c> on the whole environment.</summary>
        private static bool Allowed(ApiPrincipal caller, string environmentId) =>
            Identity.Permissions.Allows(caller.Roles, Identity.Permissions.StateManage, environmentId);

        private bool Managed(ApiPrincipal caller) => (services.Installation()?.Environments ?? []).Any(e => Allowed(caller, e.Id));

        private static string By(ApiPrincipal caller) => "user:" + caller.UserId;

        /// <summary>The <c>If-Match</c> check (API specification, section 2.6): the ETag is the value revision.</summary>
        private static IResult? Precondition(HttpContext http, StateVariable variable, bool required)
        {
            var given = http.Request.Headers.IfMatch.ToString();
            if (given.Length == 0)
            {
                return required ? PublicApi.ProblemResult(http, 428, "precondition.required", "If-Match is required", null) : null;
            }

            return given == ETag(variable.Revision) || given == "*"
                ? null
                : PublicApi.ProblemResult(http, 412, "precondition.failed", "The variable changed since it was read", null);
        }

        /// <summary>Refuses a value that is not of the variable's type (422 <c>state.value_wrong_type</c>) or larger
        /// than <see cref="FlowState.MaxValueBytes"/> (422 <c>state.value_too_large</c>).</summary>
        private static IResult? ValueProblem(HttpContext http, FlowType type, JsonNode? value)
        {
            if (!FlowState.Fits(type, value))
            {
                return PublicApi.ProblemResult(http, 422, "state.value_wrong_type", "The value is not of the variable's type", $"the type is {type}");
            }

            return Encoding.UTF8.GetByteCount(value?.ToJsonString() ?? "null") > FlowState.MaxValueBytes
                ? PublicApi.ProblemResult(http, 422, "state.value_too_large", "The value is too large",
                    $"a value has at most {FlowState.MaxValueBytes.ToString(CultureInfo.InvariantCulture)} bytes in its encoding")
                : null;
        }

        /// <summary>The <c>writers</c> of a body: absent is none; otherwise a list of flow ids.</summary>
        private static List<string>? Writers(JsonObject body)
        {
            if (!body.TryGetPropertyValue("writers", out var node) || node is null)
            {
                return [];
            }

            if (node is not JsonArray list || list.Count > MaxWriters)
            {
                return null;
            }

            var writers = new List<string>();
            foreach (var item in list)
            {
                if (item is not JsonValue value || !value.TryGetValue<string>(out var id) || !IsId(id))
                {
                    return null;
                }

                writers.Add(id);
            }

            return [.. writers.Distinct(StringComparer.Ordinal)];
        }

        /// <summary>A refusal when a writer is not a flow of the environment (CA-028.4, CA-028.5): 422 <c>state.writer_unknown</c>.</summary>
        private IResult? UnknownWriter(HttpContext http, IEnumerable<string> writers, string environmentId)
        {
            foreach (var id in writers)
            {
                if (flows.Flow(id)?.EnvironmentId != environmentId)
                {
                    return PublicApi.ProblemResult(http, 422, "state.writer_unknown", "A writer is not a flow of the environment", $"flow {id}");
                }
            }

            return null;
        }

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

        private string EnvironmentName(string environmentId) =>
            services.Installation()?.Environments.FirstOrDefault(e => e.Id == environmentId)?.Name ?? environmentId;

        private JsonObject VariableJson(StateVariable variable)
        {
            JsonNode? value;
            try
            {
                value = JsonNode.Parse(variable.ValueJson);
            }
            catch (JsonException)
            {
                value = null;
            }

            return new JsonObject
            {
                ["id"] = variable.Id,
                ["environment"] = EnvironmentName(variable.EnvironmentId),
                ["scope"] = variable.Scope,
                ["flowId"] = variable.FlowId,
                ["name"] = variable.Name,
                ["type"] = variable.Type,
                ["value"] = value,
                ["writers"] = Ids(variable.Writers),
                ["revision"] = variable.Revision,
                ["updatedBy"] = variable.UpdatedBy,
                ["updatedAt"] = RunRoutes.Time(variable.UpdatedAt),
            };
        }

        private static JsonArray Ids(IEnumerable<string> ids) => new([.. ids.Select(id => (JsonNode?)id)]);

        private static async Task<JsonObject?> Body(HttpContext http)
        {
            try
            {
                return await JsonNode.ParseAsync(http.Request.Body, documentOptions: new JsonDocumentOptions { MaxDepth = 64 }, cancellationToken: http.RequestAborted)
                    .ConfigureAwait(false) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? Text(JsonObject body, string name) =>
            body[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        private static string ETag(long revision) => $"\"{revision.ToString(CultureInfo.InvariantCulture)}\"";

        private static IResult EnvironmentProblem(HttpContext http) =>
            Invalid(http, "environment names an environment of the installation; it is required in mixed mode");

        private static IResult Invalid(HttpContext http, string detail) =>
            PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

        private static IResult Malformed(HttpContext http) =>
            PublicApi.ProblemResult(http, 400, "request.malformed", "The body is not a JSON object", null);

        private static IResult NotFound(HttpContext http) => PublicApi.ProblemResult(http, 404, "resource.not_found", "Not found", null);

        /// <summary>Refuses a visible variable or environment without <c>state.manage</c>: 403, audited as
        /// <c>authorization.denied</c> in <paramref name="transaction"/>, which it commits (API specification, section
        /// 2.4, rules 4 and 5; api-security.md). Called under the gate.</summary>
        private IResult Denied(
            HttpContext http, SqliteTransaction transaction, ApiPrincipal caller, string operation, string? targetKind, string? targetId, string? targetLabel,
            string? environmentId)
        {
            DeniedRecord(http, caller, operation, targetKind, targetId, targetLabel, environmentId);
            transaction.Commit();
            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        /// <summary>As <see cref="Denied"/>, before any environment is known, in a transaction of its own.</summary>
        private IResult DeniedAlone(HttpContext http, ApiPrincipal caller, string operation, string? environmentId)
        {
            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                return Denied(http, transaction, caller, operation, null, null, null, environmentId);
            }
        }

        private void DeniedRecord(
            HttpContext http, ApiPrincipal caller, string operation, string? targetKind, string? targetId, string? targetLabel, string? environmentId) =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, "authorization.denied", targetKind, targetId, targetLabel, environmentId, "api",
                "denied", http.TraceIdentifier,
                new JsonObject
                {
                    ["code"] = "permission.denied",
                    ["permission"] = Identity.Permissions.StateManage,
                    ["operation"] = operation,
                }.ToJsonString()));

        private void Audit(HttpContext http, ApiPrincipal caller, string action, StateVariable variable, JsonObject detail) =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, "state_variable", variable.Id, variable.Name, variable.EnvironmentId, "api",
                "allowed", http.TraceIdentifier, detail.ToJsonString()));

        private static IResult Json(JsonObject body, int status = 200) =>
            Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, status);
    }
}
