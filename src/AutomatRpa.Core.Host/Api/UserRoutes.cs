using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Idempotency;
using AutomatRpa.Core.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the user and role grant routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes. Every use takes its
/// <c>PlatformDatabase.Gate</c>; the audit trail works on the same connection, so a change and its record commit
/// together (RF-020).</param>
/// <param name="Installation">Reads the installation and its environments (RF-026).</param>
/// <param name="Clock">The clock.</param>
public sealed record UserRouteServices(SqliteConnection Connection, Func<Installation?> Installation, TimeProvider Clock)
{
    /// <summary>The audit trail on <see cref="Connection"/>; by default <see cref="AuditTrail"/>.</summary>
    public IAuditTrail? Audit { get; init; }

    /// <summary>How long an <c>Idempotency-Key</c> is kept: at least 24 hours (API specification, section 2.6,
    /// provisional).</summary>
    public TimeSpan IdempotencyLifetime { get; init; } = TimeSpan.FromHours(24);

    /// <summary>The local logins, through which an administrator turns off a person's second factor (DEC-144);
    /// without it that route answers 404.</summary>
    public LocalAuthentication? Authentication { get; init; }
}

/// <summary>The routes of local users and role grants of the public API, the part M3 delivers (RF-019, DEC-37;
/// API specification, section 4.1; Delivery plan, M3): list, read and create local users; list, grant and
/// revoke roles per environment and folder; change, disable and erase a person (DEC-156). Directory (AD) users come from
/// their first login and grants to directory groups from DEC-137. Users belong to the installation and roles to an environment: an Administrator of any
/// environment creates users, and granting a role in an environment needs the Administrator role there (RF-019,
/// DEC-80). The routes read that as <c>users.manage</c> held on the whole environment, not through a folder grant
/// (provisional, documented in the API specification). Without it the routes answer 403 <c>permission.denied</c>, audited as
/// <c>authorization.denied</c>; a grant of an environment the caller does not manage answers 404. The last
/// environment-wide Administrator grant of an active person in an environment is never removed (409
/// <c>role_grant.last_administrator</c>, proposal), so no environment loses its administration. Passwords never
/// appear in a response, an audit record or an idempotency record (RF-011, RF-020).</summary>
public static class UserRoutes
{
    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1, CA-019.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /users"] = Identity.Permissions.UsersManage,
        ["POST /users"] = Identity.Permissions.UsersManage,
        ["GET /users/{userId}"] = Identity.Permissions.UsersManage,
        ["PATCH /users/{userId}"] = Identity.Permissions.UsersManage,
        ["DELETE /users/{userId}"] = Identity.Permissions.UsersManage,
        ["DELETE /users/{userId}/second-factor"] = Identity.Permissions.UsersManage,
        ["GET /role-grants"] = Identity.Permissions.UsersManage,
        ["POST /role-grants"] = Identity.Permissions.UsersManage,
        ["DELETE /role-grants/{grantId}"] = Identity.Permissions.UsersManage,
    };

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, UserRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var handlers = new Handlers(services);
        api.MapGet("/users", (HttpContext http) => handlers.ListUsers(http));
        api.MapPost("/users", Task<IResult> (HttpContext http) => handlers.CreateUser(http));
        api.MapGet("/users/{userId}", (HttpContext http, string userId) => handlers.GetUser(http, userId));
        api.MapPatch("/users/{userId}", Task<IResult> (HttpContext http, string userId) => handlers.UpdateUser(http, userId));
        api.MapDelete("/users/{userId}", (HttpContext http, string userId) => handlers.EraseUser(http, userId));
        api.MapDelete("/users/{userId}/second-factor", (HttpContext http, string userId) => handlers.ResetSecondFactor(http, userId));
        api.MapGet("/role-grants", (HttpContext http) => handlers.ListGrants(http));
        api.MapPost("/role-grants", Task<IResult> (HttpContext http) => handlers.CreateGrant(http));
        api.MapDelete("/role-grants/{grantId}", (HttpContext http, string grantId) => handlers.DeleteGrant(http, grantId));
        // The mode changes only through the local CLI (DEC-35, CA-026.4): any write to the installation answers 405.
        api.MapMethods("/installation", ["PUT", "PATCH", "POST", "DELETE"], (HttpContext http) => handlers.ModeLocalOnly(http));
    }

    private sealed class Handlers(UserRouteServices services)
    {
        private const int DefaultLimit = 50;
        private const int MaxLimit = 200;

        private readonly SqliteConnection connection = services.Connection;
        private readonly IAuditTrail audit = services.Audit ?? new AuditTrail(services.Connection, services.Clock);
        private readonly LocalUsers users = new(services.Connection, services.Audit ?? new AuditTrail(services.Connection, services.Clock), services.Clock);
        private readonly RoleGrants grants = new(services.Connection);
        private readonly Folders folders = new(services.Connection);
        private readonly IdempotencyKeys keys = new(services.Connection, services.Clock);

        public IResult ListUsers(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "user.list", null, null, null);
            }

            if (Limit(http) is not { } limit)
            {
                return Invalid(http, "limit is an integer from 1 to 200");
            }

            UserListPosition? after = null;
            if (http.Request.Query["cursor"].ToString() is { Length: > 0 } cursor)
            {
                if (DecodeCursor(cursor, "u") is not [var at, var id] || !long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var createdAt))
                {
                    return Invalid(http, "the cursor is not one this route gave");
                }

                after = new UserListPosition(createdAt, id);
            }

            IReadOnlyList<UserRecord> rows;
            lock (PlatformDatabase.Gate(connection))
            {
                rows = users.List(after, limit + 1);
            }

            var page = rows.Take(limit).ToList();
            var next = rows.Count > limit ? EncodeCursor("u", page[^1].CreatedAt.ToString(CultureInfo.InvariantCulture), page[^1].Id) : null;
            return Json(new JsonObject
            {
                ["items"] = new JsonArray([.. page.Select(u => (JsonNode?)UserJson(u))]),
                ["page"] = new JsonObject { ["limit"] = limit, ["nextCursor"] = next },
            });
        }

        public IResult GetUser(HttpContext http, string userId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "user.read", "user", IsId(userId) ? userId : null, null);
            }

            if (!IsId(userId))
            {
                return NotFound(http);
            }

            UserRecord? user;
            lock (PlatformDatabase.Gate(connection))
            {
                user = users.Find(userId);
            }

            if (user is null)
            {
                return NotFound(http);
            }

            http.Response.Headers.ETag = ETag(user.Version);
            return Json(UserJson(user));
        }

        /// <summary>Changes a person's display name, mail address or status (RF-019, RNF-016, DEC-156). The caller
        /// manages users in every environment where the person holds a role; nobody disables themselves, and the last
        /// Administrator of an environment is never disabled (409 <c>role_grant.last_administrator</c>).</summary>
        public async Task<IResult> UpdateUser(HttpContext http, string userId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "user.update", "user", IsId(userId) ? userId : null, null);
            }

            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            if (!IsId(userId))
            {
                return NotFound(http);
            }

            if (body.Any(p => p.Key is not ("displayName" or "email" or "status")))
            {
                return Invalid(http, "only displayName, email and status change");
            }

            if ((body.ContainsKey("displayName") && Text(body, "displayName") is null) || (body["email"] is not null && Text(body, "email") is null)
                || (body.ContainsKey("status") && Text(body, "status") is null))
            {
                return Invalid(http, "displayName and status are text, and email is text or null");
            }

            var status = Text(body, "status");
            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                if (users.Find(userId) is not { } before || LocalUsers.Erased(before))
                {
                    return NotFound(http);
                }

                if (Reach(caller, userId) is { } refused)
                {
                    transaction.Dispose();
                    return Denied(http, caller, "user.update", "user", userId, refused);
                }

                if (http.Request.Headers.IfMatch.ToString() is { Length: > 0 } match && match != ETag(before.Version))
                {
                    return PublicApi.ProblemResult(http, 412, "precondition.failed", "The user changed", null);
                }

                if (status == "disabled" && before.Status == "active" && Keeper(http, caller, userId) is { } kept)
                {
                    return kept;
                }

                UserRecord updated;
                try
                {
                    updated = users.Update(userId, Text(body, "displayName"), body.ContainsKey("displayName"), Text(body, "email"), body.ContainsKey("email"), status)!;
                }
                catch (ArgumentException invalid)
                {
                    return Invalid(http, invalid.Message);
                }

                // The audit names the fields that changed and the status, never the name or address they hold (RNF-016).
                Audit(http, caller, "user.update", "user", userId, updated.Username, null, "allowed", new JsonObject
                {
                    ["changed"] = new JsonArray([.. body.Select(p => p.Key).Order(StringComparer.Ordinal).Select(k => (JsonNode?)k)]),
                    ["status"] = new JsonObject { ["before"] = before.Status, ["after"] = updated.Status },
                });
                transaction.Commit();
                http.Response.Headers.ETag = ETag(updated.Version);
                return Json(UserJson(updated));
            }
        }

        /// <summary>Erases a person's personal data (LGPD, RNF-016, DEC-156), under the same rules as disabling: the
        /// row stays, disabled and anonymous, for the records that refer to it.</summary>
        public IResult EraseUser(HttpContext http, string userId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "user.erase", "user", IsId(userId) ? userId : null, null);
            }

            if (!IsId(userId))
            {
                return NotFound(http);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                if (users.Find(userId) is not { } before || LocalUsers.Erased(before))
                {
                    return NotFound(http);
                }

                if (Reach(caller, userId) is { } refused)
                {
                    transaction.Dispose();
                    return Denied(http, caller, "user.erase", "user", userId, refused);
                }

                if (before.Status == "active" && Keeper(http, caller, userId) is { } kept)
                {
                    return kept;
                }

                users.Erase(userId);
                // The record keeps the id only: the name it would carry is what is being erased.
                Audit(http, caller, "user.erase", "user", userId, LocalUsers.ErasedDisplayName, null, "allowed", new JsonObject { ["kind"] = before.Kind });
                transaction.Commit();
            }

            services.Authentication?.SecondFactors?.Remove(userId);
            return Results.NoContent();
        }

        /// <summary>The environment, if any, where the person holds a role and the caller does not manage users: the
        /// change touches every environment of the person (CA-019.2), so it needs all of them.</summary>
        private string? Reach(ApiPrincipal caller, string userId)
        {
            var managed = Managed(caller).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            return grants.Of(userId).Select(g => g.EnvironmentId).FirstOrDefault(e => !managed.Contains(e));
        }

        /// <summary>Refuses to take an active person out when it is the caller (409 <c>user.self</c>) or the last
        /// environment-wide Administrator of an environment (409 <c>role_grant.last_administrator</c>).</summary>
        private IResult? Keeper(HttpContext http, ApiPrincipal caller, string userId)
        {
            if (caller.UserId == userId)
            {
                return PublicApi.ProblemResult(http, 409, "user.self", "A person cannot disable or erase their own account", null);
            }

            foreach (var grant in grants.Of(userId).Where(g => g is { Role: "administrator", FolderId: null }).Select(g => g.EnvironmentId).Distinct())
            {
                if (grants.EnvironmentAdministrators(grant) <= 1)
                {
                    return PublicApi.ProblemResult(http, 409, "role_grant.last_administrator",
                        "The last Administrator of the environment cannot be disabled or erased", null);
                }
            }

            return null;
        }

        /// <summary>An administrator turns off the second factor of a person who lost it (RF-019, DEC-144); the
        /// person enables a new one at the next login.</summary>
        public IResult ResetSecondFactor(HttpContext http, string userId)
        {
            var caller = ApiCaller.Of(http)!;
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "user.second_factor_reset", "user", IsId(userId) ? userId : null, null);
            }

            if (!IsId(userId) || services.Authentication is not { } authentication)
            {
                return NotFound(http);
            }

            // The factor guards every environment of the person, so the caller manages users in each one where the
            // person holds a role: an administrator of development alone does not open production (CA-019.2).
            var managed = Managed(caller).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            if (grants.Of(userId).Any(g => !managed.Contains(g.EnvironmentId)))
            {
                return Denied(http, caller, "user.second_factor_reset", "user", userId, null);
            }

            return authentication.ResetSecondFactor(userId, new AuditActor(caller.Kind, caller.UserId, caller.Username, "api"))
                ? Results.NoContent()
                : NotFound(http);
        }

        public async Task<IResult> CreateUser(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            // Authorized before the content is judged: a caller without users.manage learns nothing of the policy.
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "user.create", null, null, null);
            }

            if (Text(body, "username") is not { } username || Text(body, "displayName") is not { } displayName || Text(body, "password") is not { } password)
            {
                return Invalid(http, "username, displayName and password are required");
            }

            if (!LocalUsers.ValidUsername(username))
            {
                return Invalid(http, "a user name has 2 to 64 letters, digits, '.', '_', '@' and '-', and starts with a letter or a digit");
            }

            if (LocalUsers.DisplayNameProblem(displayName) is { } nameProblem)
            {
                return Invalid(http, nameProblem);
            }

            // RF-015: the address notifications go to; optional, a plain address only.
            var email = Text(body, "email");
            if (body["email"] is not null && (email is null || !LocalUsers.ValidEmail(email)))
            {
                return Invalid(http, "email is a plain mail address such as name@example.test, or null");
            }

            if (PasswordHasher.Problem(password) is { } passwordProblem)
            {
                return PublicApi.ProblemResult(http, 422, "auth.password_policy", "The password does not follow the password policy", passwordProblem);
            }

            if (Key(http, out var key) is { } badKey)
            {
                return badKey;
            }

            // The idempotency record never holds the password, not even hashed: the request hash leaves it out, and a
            // replay is checked against the password hash of the user it created.
            var claim = key is null ? null : new IdempotencyClaim($"user:{caller.UserId}:users.create", key, RequestHash("createUser", null, WithoutPassword(body)),
                services.IdempotencyLifetime);
            var chars = password.ToCharArray();
            try
            {
                // PBKDF2 (600 000 iterations) never runs under the platform database's gate or write transaction: the
                // first pass only reads, the hash is computed outside, and the second pass writes.
                string? hash = null;
                while (true)
                {
                    string? earlier;
                    UserRecord? replayed = null;
                    string? storedHash = null;
                    lock (PlatformDatabase.Gate(connection))
                    {
                        using var transaction = hash is null ? null : PlatformDatabase.BeginShared(connection);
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
                            replayed = users.Find(earlier);
                            storedHash = users.LocalPasswordHash(earlier);
                        }
                        else if (users.Exists(username))
                        {
                            return PublicApi.ProblemResult(http, 409, "resource.name_taken", "A user with this name exists", null);
                        }
                        else if (transaction is not null)
                        {
                            var created = users.CreateLocal(username, displayName, hash!, email);
                            if (claim is not null)
                            {
                                keys.Record(claim, "user", created.Id, transaction);
                            }

                            Audit(http, caller, "user.create", "user", created.Id, created.Username, null, "allowed", new JsonObject { ["kind"] = created.Kind });
                            transaction.Commit();
                            http.Response.Headers.Location = $"{PublicApi.Prefix}/users/{created.Id}";
                            http.Response.Headers.ETag = ETag(created.Version);
                            return Json(UserJson(created), 201);
                        }
                    }

                    if (earlier is not null)
                    {
                        if (replayed is null)
                        {
                            return NotFound(http);
                        }

                        return PasswordHasher.Verify(storedHash, chars) ? Replay(http, UserJson(replayed), replayed.Version) : Reused(http);
                    }

                    hash = PasswordHasher.Hash(chars);
                }
            }
            finally
            {
                Array.Clear(chars);
            }
        }

        public IResult ListGrants(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            var query = http.Request.Query;
            var managed = Managed(caller);
            if (managed.Count == 0)
            {
                return Denied(http, caller, "role_grant.list", null, null, null);
            }

            List<string> scope = [.. managed.Select(e => e.Id)];
            if (query["environment"].ToString() is { Length: > 0 } name)
            {
                if (services.Installation()?.Environments.FirstOrDefault(e => e.Name == name) is not { } environment)
                {
                    return EnvironmentProblem(http);
                }

                if (!managed.Contains(environment))
                {
                    return Denied(http, caller, "role_grant.list", null, null, environment.Id);
                }

                scope = [environment.Id];
            }

            if (Limit(http) is not { } limit)
            {
                return Invalid(http, "limit is an integer from 1 to 200");
            }

            RoleGrantListPosition? after = null;
            if (query["cursor"].ToString() is { Length: > 0 } cursor)
            {
                if (DecodeCursor(cursor, "g") is not [var at, var id] || !long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var grantedAt))
                {
                    return Invalid(http, "the cursor is not one this route gave");
                }

                after = new RoleGrantListPosition(grantedAt, id);
            }

            var userId = query["userId"].ToString() is { Length: > 0 } user ? user : null;
            if (userId is not null && !IsId(userId))
            {
                return Invalid(http, "userId is a user id");
            }

            IReadOnlyList<RoleGrantRecord> rows;
            lock (PlatformDatabase.Gate(connection))
            {
                rows = grants.List(scope, userId, after, limit + 1);
            }

            var page = rows.Take(limit).ToList();
            var next = rows.Count > limit ? EncodeCursor("g", page[^1].GrantedAt.ToString(CultureInfo.InvariantCulture), page[^1].Id) : null;
            return Json(new JsonObject
            {
                ["items"] = new JsonArray([.. page.Select(g => (JsonNode?)GrantJson(g))]),
                ["page"] = new JsonObject { ["limit"] = limit, ["nextCursor"] = next },
            });
        }

        public async Task<IResult> CreateGrant(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            if (await Body(http).ConfigureAwait(false) is not { } body)
            {
                return Malformed(http);
            }

            // As for user creation: a caller without users.manage anywhere is refused, and audited, before the content is
            // judged, so it learns nothing of the roles, folders or environment names.
            if (Managed(caller).Count == 0)
            {
                return Denied(http, caller, "role_grant.create", null, null, null);
            }

            var groupSid = Text(body, "groupSid");
            var person = Text(body, "userId");
            if ((person is null) == (groupSid is null) || Text(body, "role") is not { } role)
            {
                return Invalid(http, "role and exactly one of userId and groupSid are required");
            }

            var userId = person ?? string.Empty;
            if (groupSid is null ? !IsId(userId) : !DirectorySid(groupSid))
            {
                return Invalid(http, groupSid is null ? "userId is a user id" : "groupSid is the SID of a directory group (S-1-...)");
            }

            if (!LocalUsers.Roles.Contains(role, StringComparer.Ordinal))
            {
                return Invalid(http, "role is one of " + string.Join(", ", LocalUsers.Roles));
            }

            string? folderId = null;
            if (body["folderId"] is not null)
            {
                if (Text(body, "folderId") is not { } given || !IsId(given))
                {
                    return Invalid(http, "folderId is a folder id or null");
                }

                folderId = given;
            }

            if (Environment(Text(body, "environment")) is not { } environment)
            {
                return EnvironmentProblem(http);
            }

            if (Key(http, out var key) is { } badKey)
            {
                return badKey;
            }

            lock (PlatformDatabase.Gate(connection))
            {
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.UsersManage, environment.Id))
                {
                    return Denied(http, caller, "role_grant.create", groupSid is null ? "user" : "directory_group", groupSid ?? userId, environment.Id);
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                var claim = key is null ? null : new IdempotencyClaim($"user:{caller.UserId}:role-grants.create", key, RequestHash("createRoleGrant", null, body),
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
                    return grants.Find(earlier) is { } replayed ? Replay(http, GrantJson(replayed), null) : NotFound(http);
                }

                if (folderId is not null && folders.Find(folderId)?.EnvironmentId != environment.Id)
                {
                    return NotFound(http);
                }

                // A grant to a directory group: its members hold the role from their next login (DEC-36, CA-019.8).
                if (groupSid is not null)
                {
                    if (grants.GroupExists(groupSid, role, environment.Id, folderId))
                    {
                        return PublicApi.ProblemResult(http, 409, "role_grant.exists", "The group already holds this role here", null);
                    }

                    var forGroup = grants.CreateForGroup(groupSid, role, environment.Id, folderId, caller.UserId, services.Clock.GetUtcNow());
                    if (claim is not null)
                    {
                        keys.Record(claim, "role_grant", forGroup.Id, transaction);
                    }

                    Audit(http, caller, "role_grant.create", "role_grant", forGroup.Id, $"{groupSid}:{role}", environment.Id, "allowed", GrantDetail(forGroup));
                    transaction.Commit();
                    http.Response.Headers.Location = $"{PublicApi.Prefix}/role-grants/{forGroup.Id}";
                    return Json(GrantJson(forGroup), 201);
                }

                if (users.Find(userId) is not { } user)
                {
                    return NotFound(http);
                }

                if (grants.Exists(user.Id, role, environment.Id, folderId))
                {
                    return PublicApi.ProblemResult(http, 409, "role_grant.exists", "The person already holds this role here", null);
                }

                var created = grants.Create(user.Id, role, environment.Id, folderId, caller.UserId, services.Clock.GetUtcNow());
                if (claim is not null)
                {
                    keys.Record(claim, "role_grant", created.Id, transaction);
                }

                Audit(http, caller, "role_grant.create", "role_grant", created.Id, $"{user.Username}:{role}", environment.Id, "allowed", GrantDetail(created));
                transaction.Commit();
                http.Response.Headers.Location = $"{PublicApi.Prefix}/role-grants/{created.Id}";
                return Json(GrantJson(created), 201);
            }
        }

        public IResult DeleteGrant(HttpContext http, string grantId)
        {
            var caller = ApiCaller.Of(http)!;
            var managed = Managed(caller);
            if (managed.Count == 0)
            {
                return Denied(http, caller, "role_grant.delete", "role_grant", IsId(grantId) ? grantId : null, null);
            }

            if (!IsId(grantId))
            {
                return NotFound(http);
            }

            lock (PlatformDatabase.Gate(connection))
            {
                // Read, check and delete in one write transaction: a concurrent removal is a 404, never a second success.
                using var transaction = PlatformDatabase.BeginShared(connection);
                var grant = grants.Find(grantId);
                if (grant is null || !managed.Any(e => e.Id == grant.EnvironmentId))
                {
                    return NotFound(http);
                }

                var user = grant.UserId is { } owner ? users.Find(owner) : null;
                if (grant is { Role: "administrator", FolderId: null } && user is { Status: "active" } && grants.EnvironmentAdministrators(grant.EnvironmentId) <= 1)
                {
                    return PublicApi.ProblemResult(http, 409, "role_grant.last_administrator",
                        "The last Administrator of the environment cannot lose the role", null);
                }

                if (!grants.Delete(grant.Id))
                {
                    return NotFound(http);
                }

                Audit(http, caller, "role_grant.delete", "role_grant", grant.Id, $"{user?.Username ?? grant.UserId ?? grant.GroupSid}:{grant.Role}", grant.EnvironmentId, "allowed",
                    GrantDetail(grant));
                transaction.Commit();
                return Results.NoContent();
            }
        }

        /// <summary>Whether <paramref name="text"/> is an id of the API: a UUID in its 36-character form (API
        /// specification, section 2.1). Anything else is refused before it reaches a query or the audit trail.</summary>
        private static bool DirectorySid(string text) =>
            text is { Length: > 6 and <= 184 } && text.StartsWith("S-1-", StringComparison.Ordinal) && text[4..].All(c => char.IsAsciiDigit(c) || c == '-')
            && !text.EndsWith('-') && !text.Contains("--", StringComparison.Ordinal);

        private static bool IsId(string? text) => text is { Length: 36 } && Guid.TryParseExact(text, "D", out _);

        /// <summary>The environments where the caller holds <c>users.manage</c> on the whole environment.</summary>
        private List<InstallationEnvironment> Managed(ApiPrincipal caller) =>
            [.. (services.Installation()?.Environments ?? []).Where(e => Identity.Permissions.Allows(caller.Roles, Identity.Permissions.UsersManage, e.Id))];

        /// <summary>The environment a creation works on (API specification, section 2.2): named by the caller,
        /// required in mixed mode and implied otherwise.</summary>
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

        private JsonObject GrantDetail(RoleGrantRecord grant) => new()
        {
            ["userId"] = grant.UserId,
            ["groupSid"] = grant.GroupSid,
            ["role"] = grant.Role,
            ["environment"] = EnvironmentName(grant.EnvironmentId),
            ["folderId"] = grant.FolderId,
        };

        private static JsonObject UserJson(UserRecord user) => new()
        {
            ["id"] = user.Id,
            ["username"] = user.Username,
            ["displayName"] = user.DisplayName,
            ["email"] = user.Email,
            ["kind"] = user.Kind,
            ["status"] = user.Status,
            ["createdAt"] = RunRoutes.Time(user.CreatedAt),
            ["lastLoginAt"] = user.LastLoginAt is { } login ? RunRoutes.Time(login) : null,
            ["version"] = user.Version,
        };

        private JsonObject GrantJson(RoleGrantRecord grant) => new()
        {
            ["id"] = grant.Id,
            ["userId"] = grant.UserId,
            ["groupSid"] = grant.GroupSid,
            ["role"] = grant.Role,
            ["environment"] = EnvironmentName(grant.EnvironmentId),
            ["folderId"] = grant.FolderId,
            ["grantedBy"] = grant.GrantedBy,
            ["grantedAt"] = RunRoutes.Time(grant.GrantedAt),
        };

        private static JsonObject WithoutPassword(JsonObject body)
        {
            var copy = new JsonObject();
            foreach (var (name, value) in body)
            {
                if (name != "password")
                {
                    copy[name] = value?.DeepClone();
                }
            }

            return copy;
        }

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
            key = http.Request.Headers[FlowRoutes.IdempotencyHeader].ToString() is { Length: > 0 } given ? given : null;
            return key is { Length: < 8 or > 128 } ? Invalid(http, "Idempotency-Key has 8 to 128 characters") : null;
        }

        private static string RequestHash(string operation, string? resource, JsonObject body)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes($"{operation}\n{resource}\n"));
            hash.AppendData(Encoding.UTF8.GetBytes(body.ToJsonString()));
            return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
        }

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

        private static IResult EnvironmentProblem(HttpContext http) =>
            Invalid(http, "environment names an environment of the installation; it is required in mixed mode");

        private static IResult Invalid(HttpContext http, string detail) =>
            PublicApi.ProblemResult(http, 422, "validation.failed", "The request is invalid", detail);

        private static IResult Malformed(HttpContext http) =>
            PublicApi.ProblemResult(http, 400, "request.malformed", "The body is not a JSON object", null);

        private static IResult NotFound(HttpContext http) => PublicApi.ProblemResult(http, 404, "resource.not_found", "Not found", null);

        private static IResult Reused(HttpContext http) =>
            PublicApi.ProblemResult(http, 422, "idempotency_key_reused", "The Idempotency-Key was used with another request", null);

        private static IResult Replay(HttpContext http, JsonObject resource, long? version)
        {
            http.Response.Headers[FlowRoutes.ReplayedHeader] = "true";
            if (version is { } v)
            {
                http.Response.Headers.ETag = ETag(v);
            }

            return Json(resource);
        }

        /// <summary>A write to the installation: refused and audited (CA-026.4).</summary>
        public IResult ModeLocalOnly(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            lock (PlatformDatabase.Gate(connection))
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                Audit(http, caller, "authorization.denied", "installation", services.Installation()?.Id, null, null, "denied",
                    new JsonObject { ["code"] = "mode.local_only", ["operation"] = $"{http.Request.Method} {http.Request.Path}" });
                tx.Commit();
            }

            return PublicApi.ProblemResult(http, 405, "mode.local_only", "The installation's mode changes only through the local CLI of the server",
                "An administrator of the server runs 'automatrpa mode set' (RF-026)");
        }

        /// <summary>Refuses the caller without <c>users.manage</c>: 403, audited as <c>authorization.denied</c> with
        /// the refused route action in the detail (API specification, section 2.4, rules 4 and 5; api-security.md).</summary>
        private IResult Denied(HttpContext http, ApiPrincipal caller, string action, string? targetKind, string? targetId, string? environmentId)
        {
            lock (PlatformDatabase.Gate(connection))
            {
                var shared = PlatformDatabase.CurrentTransaction(connection);
                var own = shared is null ? PlatformDatabase.BeginShared(connection) : null;
                try
                {
                    Audit(http, caller, "authorization.denied", targetKind, targetId, null, environmentId, "denied",
                        new JsonObject { ["code"] = "permission.denied", ["permission"] = Identity.Permissions.UsersManage, ["operation"] = action });
                    own?.Commit();
                }
                finally
                {
                    own?.Dispose();
                }
            }

            return PublicApi.ProblemResult(http, 403, "permission.denied", "The caller does not have the permission", null);
        }

        private void Audit(
            HttpContext http, ApiPrincipal caller, string action, string? targetKind, string? targetId, string? targetLabel, string? environmentId, string result,
            JsonObject detail) =>
            audit.Append(new AuditEntry("user", caller.UserId, caller.Username, action, targetKind, targetId, targetLabel, environmentId, "api", result,
                http.TraceIdentifier, detail.ToJsonString()));

        private static IResult Json(JsonObject body, int status = 200) =>
            Results.Content(body.ToJsonString(), "application/json; charset=utf-8", Encoding.UTF8, status);
    }
}
