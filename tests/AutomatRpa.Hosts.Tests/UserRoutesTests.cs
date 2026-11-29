extern alias CliHost;
extern alias CoreHost;

using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutomatRpa.Abstractions;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host;
using CoreHost::AutomatRpa.Core.Host.Admin;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The local user and role grant routes of the public API on the core's own host, the part M3 delivers
/// (RF-019, DEC-37, DEC-80; API specification, section 4.1): the permission matrix of these routes per role
/// (CA-019.1, part), grants per environment in mixed mode (CA-019.2), a grant that takes effect at the next request,
/// the password policy (DEC-100), idempotent creation (CA-017.2), the audit records of every change and refusal
/// (RF-020) and that no password ever leaves the core or enters its records (RF-011).</summary>
public sealed partial class UserRoutesTests : IAsyncDisposable
{
    private const string Password = "fake-User-pass-0001";
    private const string NewPassword = "fake-New-pass-0002";

    // A creation from a caller without users.manage anywhere is refused by the API before the route (DEC-138), which
    // records the operation as its method and path; the routes record their own action.
    private static readonly string[] DeniedOperations = ["user.list", "user.read", "POST /users", "role_grant.list", "POST /role-grants", "role_grant.delete"];

    private readonly string directory = Directory.CreateTempSubdirectory("arp-users-").FullName;
    private readonly Dictionary<string, Caller> callers = new(StringComparer.Ordinal);
    private CoreRuntime? core;
    private string? pinned;
    private string development = string.Empty;
    private string production = string.Empty;

    private readonly string folderA = Guid.CreateVersion7().ToString();
    private readonly string folderP = Guid.CreateVersion7().ToString();

    private string Data => Path.Combine(directory, "data");

    private string Socket => Path.Combine(directory, "admin", "admin.sock");

    public async ValueTask DisposeAsync()
    {
        foreach (var caller in callers.Values)
        {
            caller.Client.Dispose();
        }

        if (core is not null)
        {
            await core.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    /// <summary>Starts an installation, mixed by default, with the product's routes: the first administrator
    /// <c>root.admin</c> (Administrator in every environment, by the initial setup) and a folder in each environment.</summary>
    private async Task Start(string mode = "mixed", IDirectory? people = null)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport of the administration channel");
        core = await CoreRuntime.StartAsync(new CoreOptions(Data, "1.2.3-test")
        {
            // These tests log in a person per role and walk every route: the request limits have tests of their own.
            RateLimits = new() { LoginPerMinute = 0, RequestsPerMinute = 0 },
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = Socket,
            AdminCallers = new FixedCallers(new AdminCaller("FAKE\\admin", "S-1-5-21-1-2-3-500", "interactive", 77, 1, true, true, false, false)),
            Directory = people,
        }, cancellation: TestContext.Current.CancellationToken);
        using (var output = new StringWriter())
        using (var error = new StringWriter())
        {
            var code = Cli.Run(["setup", "--name", "Fake Corp", "--mode", mode, "--admin", "root.admin", "--tls-self-signed", "localhost,127.0.0.1",
                "--recovery-key-out", Path.Combine(directory, "recovery.key"), "--admin-socket", Socket], new StringReader($"{Password}\nfake recovery passphrase 0001\n"), output, error);
            Assert.True(code == Cli.Ok, error.ToString());
        }

        pinned = core.Setup.TlsKeyFingerprint();
        var environments = core.Setup.Current()!.Environments;
        development = environments.SingleOrDefault(e => e.Kind == "development")?.Id ?? string.Empty;
        production = environments.SingleOrDefault(e => e.Kind == "production")?.Id ?? string.Empty;
        if (development.Length > 0)
        {
            foreach (var manifest in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Catalog"), "*.json").Order(StringComparer.Ordinal).Select(File.ReadAllText))
            {
                var entry = (string)JsonNode.Parse(manifest)!["entry_point"]!["path"]!;
                core.StepTypes!.Publish(development, manifest, new Dictionary<string, byte[]> { [entry] = Encoding.UTF8.GetBytes("# fake step\n") }, "custom",
                    new AutomatRpa.Abstractions.Audit.AuditActor("system", null, "tester", "system"));
            }

            Sql($"INSERT INTO folders (id, environment_id, name, created_at) VALUES ('{folderA}', '{development}', 'a', 0);");
        }

        if (production.Length > 0)
        {
            Sql($"INSERT INTO folders (id, environment_id, name, created_at) VALUES ('{folderP}', '{production}', 'p', 0);");
        }

        callers["root.admin"] = await Login("root.admin");
    }

    private void Sql(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    private string Scalar(string sql)
    {
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>A local user with the given grants, inserted straight into the database, outside the routes under test.</summary>
    private string AddUser(string username, params (string Role, string Environment, string? Folder)[] grants)
    {
        var id = Guid.CreateVersion7().ToString();
        Sql("INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES (@id, @name, @name, 'local', @hash, 0);",
            ("@id", id), ("@name", username), ("@hash", PasswordHasher.Hash(Password)));
        foreach (var (role, environment, folder) in grants)
        {
            Sql("INSERT INTO role_grants (id, user_id, role, environment_id, folder_id, granted_by, granted_at) VALUES (@id, @user, @role, @env, @folder, 'tester', 0);",
                ("@id", Guid.CreateVersion7().ToString()), ("@user", id), ("@role", role), ("@env", environment), ("@folder", (object?)folder ?? DBNull.Value));
        }

        return id;
    }

    private async Task<Caller> Login(string username, string password = Password)
    {
        var client = NewClient();
        var response = await client.PostAsJsonAsync("session", new { username, password }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var session = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        return new Caller(client, (string)session["csrfToken"]!);
    }

    /// <summary>A client of the API that trusts the core's pinned certificate and keeps cookies.</summary>
    private HttpClient NewClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && CertificateFingerprints.Of(new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate)) == pinned,
            },
        };
        return new HttpClient(handler) { BaseAddress = new Uri(core!.ApiAddress!, "/api/v1/") };
    }

    private async Task<Caller> As(string username) => callers.TryGetValue(username, out var caller) ? caller : callers[username] = await Login(username);

    private static async Task<Reply> Send(Caller caller, HttpMethod method, string path, object? body = null, bool csrf = true, string? key = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is string text)
        {
            request.Content = new StringContent(text, Encoding.UTF8, "application/json");
        }
        else if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (csrf && method != HttpMethod.Get)
        {
            request.Headers.Add(PublicApi.CsrfHeader, caller.Csrf);
        }

        if (key is not null)
        {
            request.Headers.Add(FlowRoutes.IdempotencyHeader, key);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        var response = await caller.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var answer = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        // A stream of JSON lines (an export) is read as text.
        var lines = response.Content.Headers.ContentType?.MediaType == "application/x-ndjson";
        return new Reply(response.StatusCode, !lines && answer.TrimStart().StartsWith('{') ? JsonNode.Parse(answer)!.AsObject() : null, answer, response);
    }

    private List<(string Action, string Result, string? Actor, string? Target, string? Environment, string Detail)> Audit(string prefix)
    {
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        // An action ending with a dot is a family; any other is matched exactly (user.create is not user.create_first_administrator).
        command.CommandText = "SELECT action, result, actor_label, target_id, environment_id, detail FROM audit_events WHERE "
            + (prefix.EndsWith('.') ? "substr(action, 1, length(@prefix)) = @prefix" : "action = @prefix") + " ORDER BY id;";
        command.Parameters.AddWithValue("@prefix", prefix);
        using var rows = command.ExecuteReader();
        var list = new List<(string, string, string?, string?, string?, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4),
                rows.GetString(5)));
        }

        return list;
    }

    /// <summary>Every text value of every row of <paramref name="table"/>.</summary>
    private string Dump(string table)
    {
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {table};";
        using var rows = command.ExecuteReader();
        var text = new StringBuilder();
        while (rows.Read())
        {
            for (var i = 0; i < rows.FieldCount; i++)
            {
                text.Append(rows.IsDBNull(i) ? string.Empty : Convert.ToString(rows.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).Append('|');
            }
        }

        return text.ToString();
    }

    private async Task<string> UserId(string username)
    {
        var list = await Send(await As("root.admin"), HttpMethod.Get, "users?limit=200");
        return (string)list.Body!["items"]!.AsArray().Single(u => (string?)u!["username"] == username)!["id"]!;
    }

    private static async Task<List<JsonNode>> Grants(Caller caller, string query = "")
    {
        var reply = await Send(caller, HttpMethod.Get, "role-grants" + query);
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        return [.. reply.Body!["items"]!.AsArray().Select(g => g!)];
    }

    private static string Flow(string key) => $"""
        schema: automatrpa/flow/v1
        id: {key}
        steps:
          - id: call
            uses: http.request@1.0.0
            with: {"{"} url: https://x.example {"}"}
        """.ReplaceLineEndings("\n");

    public static TheoryData<string> Roles() => [.. LocalUsers.Roles];

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task CA_019_1_the_user_and_role_grant_routes_follow_the_permission_matrix(string role)
    {
        await Start();
        var target = AddUser("target.user");
        var person = role == "administrator" ? "root.admin" : role;
        if (role != "administrator")
        {
            AddUser(role, (role, development, null), (role, production, null));
        }

        var caller = await As(person);
        var rootId = await UserId("root.admin");
        var existing = (string)(await Grants(await As("root.admin"), "?environment=production"))[0]["id"]!;
        // users.manage: the Administrator only (RF-019; API specification, section 3.1).
        var allowed = role == "administrator";
        static HttpStatusCode Expect(bool allowed, HttpStatusCode ok) => allowed ? ok : HttpStatusCode.Forbidden;

        var replies = new List<(Reply Reply, HttpStatusCode Expected)>
        {
            (await Send(caller, HttpMethod.Get, "users"), Expect(allowed, HttpStatusCode.OK)),
            (await Send(caller, HttpMethod.Get, $"users/{rootId}"), Expect(allowed, HttpStatusCode.OK)),
            (await Send(caller, HttpMethod.Post, "users", new { username = "made.by." + role, displayName = "Made", password = NewPassword }),
                Expect(allowed, HttpStatusCode.Created)),
            (await Send(caller, HttpMethod.Get, "role-grants"), Expect(allowed, HttpStatusCode.OK)),
        };
        var grant = await Send(caller, HttpMethod.Post, "role-grants", new { userId = target, role = "reader", environment = "development" });
        replies.Add((grant, Expect(allowed, HttpStatusCode.Created)));
        var revoked = allowed ? (string)grant.Body!["id"]! : existing;
        replies.Add((await Send(caller, HttpMethod.Delete, $"role-grants/{revoked}"), Expect(allowed, HttpStatusCode.NoContent)));

        Assert.Equal(replies.Select(r => r.Expected), replies.Select(r => r.Reply.Status));
        Assert.All(replies.Where(r => r.Reply.Status == HttpStatusCode.Forbidden), r => Assert.Equal("permission.denied", (string?)r.Reply.Body!["code"]));
        // Every refusal is audited as authorization.denied, with the caller and the refused operation (RF-020).
        var denied = Audit("authorization.denied");
        Assert.Equal(allowed ? 0 : 6, denied.Count);
        Assert.All(denied, a => Assert.Equal(("denied", person), (a.Result, a.Actor)));
        Assert.Equal(allowed ? [] : DeniedOperations,
            denied.Select(a => (string)JsonNode.Parse(a.Detail)!["operation"]!));
        Assert.All(denied, a => Assert.Equal("users.manage", (string?)JsonNode.Parse(a.Detail)!["permission"]));
        // Nothing changed for a refused caller.
        Assert.Equal(allowed ? "1" : "0", Scalar($"SELECT COUNT(*) FROM users WHERE username = 'made.by.{role}';"));
        Assert.Equal("1", Scalar($"SELECT COUNT(*) FROM role_grants WHERE id = '{existing}';"));
    }

    [Fact]
    public async Task CA_019_2_an_administrator_of_development_only_manages_grants_only_in_development()
    {
        await Start();
        var target = AddUser("target.user", ("reader", production, null));
        AddUser("dev.admin", ("administrator", development, null));
        var devAdmin = await As("dev.admin");
        var productionGrant = (string)(await Grants(await As("root.admin"), $"?userId={target}"))[0]["id"]!;

        var inProduction = await Send(devAdmin, HttpMethod.Post, "role-grants", new { userId = target, role = "operator", environment = "production" });
        var listProduction = await Send(devAdmin, HttpMethod.Get, "role-grants?environment=production");
        var revokeProduction = await Send(devAdmin, HttpMethod.Delete, $"role-grants/{productionGrant}");
        var inDevelopment = await Send(devAdmin, HttpMethod.Post, "role-grants", new { userId = target, role = "operator", environment = "development" });
        // Users belong to the installation: an Administrator of any environment creates them (RF-019, DEC-80).
        var user = await Send(devAdmin, HttpMethod.Post, "users", new { username = "made.by.dev", displayName = "Made", password = NewPassword });

        Assert.Equal(HttpStatusCode.Forbidden, inProduction.Status);
        Assert.Equal(HttpStatusCode.Forbidden, listProduction.Status);
        // A grant of an environment the caller does not administer is out of reach: 404, not 403.
        Assert.Equal(HttpStatusCode.NotFound, revokeProduction.Status);
        Assert.Equal(HttpStatusCode.Created, inDevelopment.Status);
        Assert.Equal(HttpStatusCode.Created, user.Status);
        // Its list holds only development grants.
        Assert.All(await Grants(devAdmin), g => Assert.Equal("development", (string?)g["environment"]));
        Assert.Equal("1", Scalar($"SELECT COUNT(*) FROM role_grants WHERE id = '{productionGrant}';"));
        Assert.Equal(production, Audit("authorization.denied").First().Environment);
    }

    [Fact]
    public async Task CA_019_1_a_folder_administrator_does_not_manage_users_or_grants()
    {
        await Start();
        AddUser("folder.admin", ("administrator", development, folderA));
        var caller = await As("folder.admin");

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Get, "users")).Status);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Send(caller, HttpMethod.Post, "role-grants", new { userId = await UserId("folder.admin"), role = "reader", environment = "development", folderId = folderA })).Status);
    }

    [Fact]
    public async Task RF_019_an_administrator_creates_a_local_user_and_grants_a_role_that_takes_effect_on_the_next_request()
    {
        await Start();
        var admin = await As("root.admin");
        var created = await Send(admin, HttpMethod.Post, "users", new { username = "new.dev", displayName = "  New Developer ", password = NewPassword });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var userId = (string)created.Body!["id"]!;
        Assert.Equal($"/api/v1/users/{userId}", created.Response.Headers.Location?.OriginalString);
        Assert.Equal(("new.dev", "New Developer", "local", "active"),
            ((string?)created.Body["username"], (string?)created.Body["displayName"], (string?)created.Body["kind"], (string?)created.Body["status"]));
        Assert.Null(created.Body["lastLoginAt"]);
        Assert.Equal("\"1\"", created.Response.Headers.ETag?.Tag);

        // The new person logs in with no role: it sees nothing and creates nothing (DEC-138: refused before the body).
        var developer = await Login("new.dev", NewPassword);
        callers["new.dev"] = developer;
        var before = await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content = Flow("first_flow") });
        Assert.Equal(HttpStatusCode.Forbidden, before.Status);

        var grant = await Send(admin, HttpMethod.Post, "role-grants", new { userId, role = "developer", environment = "development" });
        Assert.Equal(HttpStatusCode.Created, grant.Status);
        var grantId = (string)grant.Body!["id"]!;
        Assert.Equal((userId, "developer", "development"), ((string?)grant.Body["userId"], (string?)grant.Body["role"], (string?)grant.Body["environment"]));
        Assert.Null(grant.Body["folderId"]);
        Assert.Equal(await UserId("root.admin"), (string?)grant.Body["grantedBy"]);
        Assert.Equal($"/api/v1/role-grants/{grantId}", grant.Response.Headers.Location?.OriginalString);

        // The same session, the next request: roles are read on every request, never kept in the session.
        var session = await Send(developer, HttpMethod.Get, "session");
        Assert.Equal(["developer"], session.Body!["roles"]!.AsArray().Select(r => (string)r!["role"]!));
        var after = await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content = Flow("first_flow") });
        Assert.Equal(HttpStatusCode.Created, after.Status);
        // The user has logged in: the list shows it.
        Assert.NotNull((await Send(admin, HttpMethod.Get, $"users/{userId}")).Body!["lastLoginAt"]);

        // A revocation also takes effect at once.
        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, $"role-grants/{grantId}")).Status);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content = Flow("second_flow") })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Delete, $"role-grants/{grantId}")).Status);

        // Audited in the transaction of each change, with the administrator as the actor (RF-020).
        var changes = Audit("user.create").Concat(Audit("role_grant.")).ToList();
        Assert.Equal([("user.create", userId), ("role_grant.create", grantId), ("role_grant.delete", grantId)], changes.Select(a => (a.Action, a.Target!)));
        Assert.All(changes, a => Assert.Equal(("allowed", "root.admin"), (a.Result, a.Actor)));
        Assert.Equal(new string?[] { null, development, development }, changes.Select(a => a.Environment));
        Assert.Equal("developer", (string?)JsonNode.Parse(changes[1].Detail)!["role"]);
    }

    [Fact]
    public async Task RF_019_the_password_never_appears_in_a_response_an_audit_record_or_an_idempotency_record()
    {
        await Start();
        var admin = await As("root.admin");
        var created = await Send(admin, HttpMethod.Post, "users", new { username = "secret.keeper", displayName = "Keeper", password = NewPassword }, key: "user-key-0001");
        var listed = await Send(admin, HttpMethod.Get, "users");
        var read = await Send(admin, HttpMethod.Get, $"users/{(string)created.Body!["id"]!}");

        Assert.Equal(HttpStatusCode.Created, created.Status);
        foreach (var text in new[] { created.Text, listed.Text, read.Text })
        {
            Assert.DoesNotContain(NewPassword, text, StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordHasher.Algorithm, text, StringComparison.Ordinal);
            Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain(NewPassword, Dump("audit_events"), StringComparison.Ordinal);
        Assert.DoesNotContain(PasswordHasher.Algorithm, Dump("audit_events"), StringComparison.Ordinal);
        Assert.DoesNotContain(NewPassword, Dump("idempotency_keys"), StringComparison.Ordinal);
        // The stored hash is a PBKDF2 string (DEC-99); the idempotency record exists, without the password.
        Assert.StartsWith(PasswordHasher.Algorithm + "$", Scalar("SELECT password_hash FROM users WHERE username = 'secret.keeper';"), StringComparison.Ordinal);
        Assert.Equal("1", Scalar("SELECT COUNT(*) FROM idempotency_keys WHERE key = 'user-key-0001';"));
    }

    [Fact]
    public async Task RF_019_user_creation_refuses_a_weak_password_a_bad_name_a_missing_field_and_a_name_in_use()
    {
        await Start();
        var admin = await As("root.admin");
        var weak = await Send(admin, HttpMethod.Post, "users", new { username = "weak.user", displayName = "Weak", password = "short-pass" });
        var tooLong = await Send(admin, HttpMethod.Post, "users", new { username = "long.user", displayName = "Long", password = new string('x', 257) });
        var badName = await Send(admin, HttpMethod.Post, "users", new { username = "-bad name", displayName = "Bad", password = NewPassword });
        var badDisplay = await Send(admin, HttpMethod.Post, "users", new { username = "blank.user", displayName = "   ", password = NewPassword });
        var missing = await Send(admin, HttpMethod.Post, "users", new { username = "no.password", displayName = "None" });
        var malformed = await Send(admin, HttpMethod.Post, "users", "{not json");
        var taken = await Send(admin, HttpMethod.Post, "users", new { username = "ROOT.ADMIN", displayName = "Again", password = NewPassword });
        var noCsrf = await Send(admin, HttpMethod.Post, "users", new { username = "no.csrf", displayName = "No", password = NewPassword }, csrf: false);
        var badKey = await Send(admin, HttpMethod.Post, "users", new { username = "bad.key", displayName = "Key", password = NewPassword }, key: "short");
        var unknown = await Send(admin, HttpMethod.Get, $"users/{Guid.CreateVersion7()}");

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "auth.password_policy"), (weak.Status, (string?)weak.Body!["code"]));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "auth.password_policy"), (tooLong.Status, (string?)tooLong.Body!["code"]));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (badName.Status, (string?)badName.Body!["code"]));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (badDisplay.Status, (string?)badDisplay.Body!["code"]));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (missing.Status, (string?)missing.Body!["code"]));
        Assert.Equal((HttpStatusCode.BadRequest, "request.malformed"), (malformed.Status, (string?)malformed.Body!["code"]));
        Assert.Equal((HttpStatusCode.Conflict, "resource.name_taken"), (taken.Status, (string?)taken.Body!["code"]));
        Assert.Equal((HttpStatusCode.Forbidden, "csrf.invalid"), (noCsrf.Status, (string?)noCsrf.Body!["code"]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badKey.Status);
        Assert.Equal((HttpStatusCode.NotFound, "resource.not_found"), (unknown.Status, (string?)unknown.Body!["code"]));
        foreach (var reply in new[] { weak, tooLong, badName, taken })
        {
            Assert.Equal(reply.Response.Headers.GetValues(PublicApi.CorrelationHeader).Single(), (string?)reply.Body!["correlationId"]);
        }

        Assert.Equal("1", Scalar("SELECT COUNT(*) FROM users;"));
        Assert.Empty(Audit("user.create"));
    }

    [Fact]
    public async Task RF_015_a_user_gets_the_mail_address_notifications_go_to_and_a_header_or_command_cannot_hide_in_it()
    {
        await Start();
        var admin = await As("root.admin");
        var created = await Send(admin, HttpMethod.Post, "users", new { username = "mail.user", displayName = "Mail", password = NewPassword, email = "mail.user@example.test" });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Equal("mail.user@example.test", (string?)created.Body!["email"]);
        Assert.Equal("mail.user@example.test", (string?)(await Send(admin, HttpMethod.Get, $"users/{created.Body["id"]}")).Body!["email"]);
        var without = await Send(admin, HttpMethod.Post, "users", new { username = "no.mail", displayName = "None", password = NewPassword });
        Assert.Null(without.Body!["email"]);
        foreach (var bad in new object[] { "Mail <m@example.test>", "m@example.test\r\nBcc: x@example.test", "no-at-sign", 5, new string('a', 250) + "@example.test" })
        {
            var refused = await Send(admin, HttpMethod.Post, "users", new { username = "bad.mail", displayName = "Bad", password = NewPassword, email = bad });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (refused.Status, (string?)refused.Body!["code"]));
        }
    }

    [Fact]
    public async Task CA_017_2_user_and_grant_creation_with_the_same_idempotency_key_returns_the_first_result()
    {
        await Start();
        var admin = await As("root.admin");
        var body = new { username = "repeat.user", displayName = "Repeat", password = NewPassword };
        var first = await Send(admin, HttpMethod.Post, "users", body, key: "users-key-0001");
        var again = await Send(admin, HttpMethod.Post, "users", body, key: "users-key-0001");
        var otherBody = await Send(admin, HttpMethod.Post, "users", new { username = "repeat.user", displayName = "Other", password = NewPassword }, key: "users-key-0001");
        var otherPassword = await Send(admin, HttpMethod.Post, "users", new { username = "repeat.user", displayName = "Repeat", password = NewPassword + "x" },
            key: "users-key-0001");

        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal("true", again.Response.Headers.GetValues(FlowRoutes.ReplayedHeader).Single());
        Assert.Equal((string?)first.Body!["id"], (string?)again.Body!["id"]);
        Assert.Equal("idempotency_key_reused", (string?)otherBody.Body!["code"]);
        // The password is not in the request hash; the replay checks it against the user it created.
        Assert.Equal("idempotency_key_reused", (string?)otherPassword.Body!["code"]);

        var userId = (string)first.Body["id"]!;
        var grant = new { userId, role = "auditor", environment = "production" };
        var granted = await Send(admin, HttpMethod.Post, "role-grants", grant, key: "grants-key-0001");
        var repeated = await Send(admin, HttpMethod.Post, "role-grants", grant, key: "grants-key-0001");
        var reused = await Send(admin, HttpMethod.Post, "role-grants", new { userId, role = "reader", environment = "production" }, key: "grants-key-0001");
        var withoutKey = await Send(admin, HttpMethod.Post, "role-grants", grant);

        Assert.Equal(HttpStatusCode.Created, granted.Status);
        Assert.Equal(HttpStatusCode.OK, repeated.Status);
        Assert.Equal((string?)granted.Body!["id"], (string?)repeated.Body!["id"]);
        Assert.Equal("idempotency_key_reused", (string?)reused.Body!["code"]);
        Assert.Equal((HttpStatusCode.Conflict, "role_grant.exists"), (withoutKey.Status, (string?)withoutKey.Body!["code"]));
        Assert.Single(Audit("user.create"));
        Assert.Single(Audit("role_grant.create"));
    }

    [Fact]
    public async Task RF_019_a_grant_is_refused_for_an_unknown_role_environment_user_or_folder()
    {
        await Start();
        var admin = await As("root.admin");
        var target = AddUser("target.user");
        var cases = new (object Body, HttpStatusCode Status, string Code)[]
        {
            (new { userId = target, role = "superuser", environment = "development" }, HttpStatusCode.UnprocessableEntity, "validation.failed"),
            (new { userId = target, role = "reader", environment = "staging" }, HttpStatusCode.UnprocessableEntity, "validation.failed"),
            // Mixed mode: the environment must be named (API specification, section 2.2).
            (new { userId = target, role = "reader" }, HttpStatusCode.UnprocessableEntity, "validation.failed"),
            (new { role = "reader", environment = "development" }, HttpStatusCode.UnprocessableEntity, "validation.failed"),
            (new { userId = target, role = "reader", environment = "development", folderId = 5 }, HttpStatusCode.UnprocessableEntity, "validation.failed"),
            (new { userId = Guid.CreateVersion7().ToString(), role = "reader", environment = "development" }, HttpStatusCode.NotFound, "resource.not_found"),
            (new { userId = target, role = "reader", environment = "development", folderId = Guid.CreateVersion7().ToString() }, HttpStatusCode.NotFound,
                "resource.not_found"),
            // A folder of another environment.
            (new { userId = target, role = "reader", environment = "development", folderId = folderP }, HttpStatusCode.NotFound, "resource.not_found"),
        };

        foreach (var (body, status, code) in cases)
        {
            var reply = await Send(admin, HttpMethod.Post, "role-grants", body);
            Assert.Equal((status, code), (reply.Status, (string?)reply.Body!["code"]));
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(admin, HttpMethod.Post, "role-grants", "[1]")).Status);
        // A folder grant of the right environment, and the same role on the whole environment, are two grants.
        var inFolder = await Send(admin, HttpMethod.Post, "role-grants", new { userId = target, role = "reader", environment = "development", folderId = folderA });
        var whole = await Send(admin, HttpMethod.Post, "role-grants", new { userId = target, role = "reader", environment = "development", folderId = (string?)null });
        Assert.Equal(HttpStatusCode.Created, inFolder.Status);
        Assert.Equal(folderA, (string?)inFolder.Body!["folderId"]);
        Assert.Equal(HttpStatusCode.Created, whole.Status);
        Assert.Equal(2, (await Grants(admin, $"?userId={target}")).Count);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Get, "role-grants?environment=staging")).Status);
    }

    [Fact]
    public async Task RF_019_the_last_environment_administrator_grant_cannot_be_removed()
    {
        await Start();
        var admin = await As("root.admin");
        var rootId = await UserId("root.admin");
        var rootDevelopment = (string)(await Grants(admin, $"?userId={rootId}&environment=development")).Single()["id"]!;

        var last = await Send(admin, HttpMethod.Delete, $"role-grants/{rootDevelopment}");
        Assert.Equal((HttpStatusCode.Conflict, "role_grant.last_administrator"), (last.Status, (string?)last.Body!["code"]));

        // A folder grant of the Administrator, or one of a disabled person, does not keep the environment administrable.
        var folderAdmin = AddUser("folder.admin", ("administrator", development, folderA));
        var disabled = AddUser("gone.admin", ("administrator", development, null));
        Sql($"UPDATE users SET status = 'disabled' WHERE id = '{disabled}';");
        Assert.Equal(HttpStatusCode.Conflict, (await Send(admin, HttpMethod.Delete, $"role-grants/{rootDevelopment}")).Status);
        var folderGrant = (string)(await Grants(admin, $"?userId={folderAdmin}")).Single()["id"]!;
        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, $"role-grants/{folderGrant}")).Status);

        // With a second Administrator of development, the first one's grant can go; then it manages only production.
        var second = await Send(admin, HttpMethod.Post, "role-grants", new { userId = await UserId("folder.admin"), role = "administrator", environment = "development" });
        Assert.Equal(HttpStatusCode.Created, second.Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, $"role-grants/{rootDevelopment}")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(admin, HttpMethod.Get, "role-grants?environment=development")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Delete, $"role-grants/{(string)second.Body!["id"]!}")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(admin, HttpMethod.Get, "users")).Status);
    }

    [Fact]
    public async Task RF_019_the_user_and_grant_lists_page_by_cursor()
    {
        await Start();
        var admin = await As("root.admin");
        foreach (var name in new[] { "page.one", "page.two", "page.three" })
        {
            Assert.Equal(HttpStatusCode.Created, (await Send(admin, HttpMethod.Post, "users", new { username = name, displayName = name, password = NewPassword })).Status);
        }

        var names = new List<string>();
        string? cursor = null;
        do
        {
            var page = await Send(admin, HttpMethod.Get, "users?limit=2" + (cursor is null ? string.Empty : "&cursor=" + cursor));
            Assert.Equal(HttpStatusCode.OK, page.Status);
            names.AddRange(page.Body!["items"]!.AsArray().Select(u => (string)u!["username"]!));
            cursor = (string?)page.Body["page"]!["nextCursor"];
        }
        while (cursor is not null);

        // Most recent first (API specification, section 2.9).
        Assert.Equal(["page.three", "page.two", "page.one", "root.admin"], names);

        var target = await UserId("page.one");
        foreach (var role in new[] { "reader", "operator", "auditor" })
        {
            Assert.Equal(HttpStatusCode.Created, (await Send(admin, HttpMethod.Post, "role-grants", new { userId = target, role, environment = "development" })).Status);
        }

        var first = await Send(admin, HttpMethod.Get, $"role-grants?userId={target}&limit=2");
        var rest = await Send(admin, HttpMethod.Get, $"role-grants?userId={target}&limit=2&cursor={(string)first.Body!["page"]!["nextCursor"]!}");
        // Grants made in the same millisecond come in id order: compare the set.
        Assert.Equal(["auditor", "operator", "reader"],
            first.Body["items"]!.AsArray().Concat(rest.Body!["items"]!.AsArray()).Select(g => (string)g!["role"]!).Order(StringComparer.Ordinal));
        Assert.Equal(2, first.Body["items"]!.AsArray().Count);
        Assert.Null(rest.Body["page"]!["nextCursor"]);

        foreach (var path in new[] { "users?limit=0", "users?limit=201", "users?cursor=%00%01", "role-grants?limit=x", "role-grants?cursor=bm90IG1pbmU" })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Get, path)).Status);
        }
    }

    [Fact]
    public async Task CA_017_1_every_user_and_role_grant_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start();
        var specified = Operations().Where(o => o.Tags.Contains("Users")).ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        var app = WebApplication.CreateSlimBuilder().Build();
        UserRoutes.Map(app.MapGroup(string.Empty), new UserRouteServices(connection, core.Setup.Current, TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            // The writes to /installation only answer 405 mode.local_only (CA-026.4), as the specification says.
            .Where(e => e.RoutePattern.RawText != "/installation")
            .Select(e => $"{e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}").Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), UserRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.All(UserRoutes.Permissions.Values, p => Assert.Contains(p, Permissions.ByRole["administrator"]));
    }

    [Fact]
    public async Task RF_020_a_refused_caller_is_audited_before_the_body_is_judged_and_never_with_an_unbounded_id()
    {
        await Start();
        AddUser("reader", ("reader", development, null), ("reader", production, null));
        var reader = await As("reader");
        var huge = new string('x', 100_000);
        var long4k = new string('y', 4_000);

        var replies = new[]
        {
            await Send(reader, HttpMethod.Post, "role-grants", new { userId = huge, role = "reader", environment = "development" }),
            // An invalid body (unknown role, environment and folder) is refused like a valid one: no 422 tells the
            // reader which roles or environment names exist.
            await Send(reader, HttpMethod.Post, "role-grants", new { userId = "bad", role = "superuser", environment = "staging", folderId = 5 }),
            await Send(reader, HttpMethod.Get, $"users/{long4k}"),
            await Send(reader, HttpMethod.Delete, $"role-grants/{long4k}"),
        };

        Assert.All(replies, r => Assert.Equal((HttpStatusCode.Forbidden, "permission.denied"), (r.Status, (string?)r.Body!["code"])));
        var denied = Audit("authorization.denied");
        Assert.Equal(4, denied.Count);
        Assert.All(denied, a => Assert.Null(a.Target));
        Assert.True(int.Parse(Scalar("SELECT MAX(length(COALESCE(target_id, '')) + length(COALESCE(target_label, '')) + length(detail)) FROM audit_events;"),
            System.Globalization.CultureInfo.InvariantCulture) < 2_000);
        Assert.DoesNotContain("xxxx", Dump("audit_events"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RF_019_ids_that_are_not_uuids_are_refused_before_any_lookup()
    {
        await Start();
        var admin = await As("root.admin");
        var target = AddUser("target.user");
        var cases = new[]
        {
            (await Send(admin, HttpMethod.Post, "role-grants", new { userId = new string('x', 100_000), role = "reader", environment = "development" }),
                HttpStatusCode.UnprocessableEntity),
            (await Send(admin, HttpMethod.Post, "role-grants", new { userId = target, role = "reader", environment = "development", folderId = "not-a-folder-id" }),
                HttpStatusCode.UnprocessableEntity),
            (await Send(admin, HttpMethod.Get, "role-grants?userId=not-a-user-id"), HttpStatusCode.UnprocessableEntity),
            (await Send(admin, HttpMethod.Get, "users/not-a-user-id"), HttpStatusCode.NotFound),
            (await Send(admin, HttpMethod.Delete, "role-grants/not-a-grant-id"), HttpStatusCode.NotFound),
        };

        Assert.Equal(cases.Select(c => c.Item2), cases.Select(c => c.Item1.Status));
        Assert.Equal("0", Scalar($"SELECT COUNT(*) FROM role_grants WHERE user_id = '{target}';"));
        Assert.Empty(Audit("authorization.denied"));
    }

    [Fact]
    public async Task RF_019_a_display_name_without_control_or_bidirectional_characters_and_within_its_length()
    {
        await Start();
        var admin = await As("root.admin");
        var names = new[] { "Bell\u0007Ringer", "Line\nBreak", "Evil‮man", "Isolate⁦x⁩", new string('a', 199) + "  " };
        foreach (var name in names)
        {
            var reply = await Send(admin, HttpMethod.Post, "users", new { username = "odd.name", displayName = name, password = NewPassword });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (reply.Status, (string?)reply.Body!["code"]));
        }

        var trimmed = await Send(admin, HttpMethod.Post, "users", new { username = "odd.name", displayName = " " + new string('a', 198) + " ", password = NewPassword });
        Assert.Equal(HttpStatusCode.Created, trimmed.Status);
        Assert.Equal(198, ((string)trimmed.Body!["displayName"]!).Length);
    }

    [Fact]
    public async Task RF_019_two_concurrent_removals_of_the_last_two_environment_administrator_grants_leave_one()
    {
        await Start();
        var second = AddUser("second.admin", ("administrator", development, null));
        var root = await As("root.admin");
        var other = await As("second.admin");
        var rootGrant = (string)(await Grants(root, $"?userId={await UserId("root.admin")}&environment=development")).Single()["id"]!;
        var otherGrant = (string)(await Grants(root, $"?userId={second}")).Single()["id"]!;

        var both = await Task.WhenAll(Send(root, HttpMethod.Delete, $"role-grants/{rootGrant}"), Send(other, HttpMethod.Delete, $"role-grants/{otherGrant}"));

        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], both.Select(r => r.Status).Order());
        Assert.Equal("1", Scalar($"SELECT COUNT(*) FROM role_grants WHERE environment_id = '{development}' AND role = 'administrator' AND folder_id IS NULL;"));
        Assert.Single(Audit("role_grant.delete"));
    }

    [Fact]
    public async Task RF_019_a_person_token_creates_users_and_grants_without_csrf()
    {
        await Start();
        using var client = NewClient();
        var issued = await client.PostAsJsonAsync("tokens", new { username = "root.admin", password = Password }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var token = (string)JsonNode.Parse(await issued.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["token"]!;

        async Task<HttpResponseMessage> Bearer(HttpMethod method, string path, object? body)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            return await client.SendAsync(request, TestContext.Current.CancellationToken);
        }

        var user = await Bearer(HttpMethod.Post, "users", new { username = "token.made", displayName = "Token", password = NewPassword });
        Assert.Equal(HttpStatusCode.Created, user.StatusCode);
        var userId = (string)JsonNode.Parse(await user.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["id"]!;
        var grant = await Bearer(HttpMethod.Post, "role-grants", new { userId, role = "operator", environment = "production" });
        Assert.Equal(HttpStatusCode.Created, grant.StatusCode);
        var grantId = (string)JsonNode.Parse(await grant.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["id"]!;
        Assert.Equal(HttpStatusCode.NoContent, (await Bearer(HttpMethod.Delete, $"role-grants/{grantId}", null)).StatusCode);
        Assert.Equal("root.admin", Audit("user.create").Single().Actor);
    }

    [Fact]
    public async Task RF_019_in_development_mode_the_environment_of_a_grant_is_implied()
    {
        await Start(mode: "development");
        var admin = await As("root.admin");
        var created = await Send(admin, HttpMethod.Post, "users", new { username = "solo.dev", displayName = "Solo", password = NewPassword });
        var userId = (string)created.Body!["id"]!;

        var grant = await Send(admin, HttpMethod.Post, "role-grants", new { userId, role = "developer" });
        var elsewhere = await Send(admin, HttpMethod.Post, "role-grants", new { userId, role = "reader", environment = "production" });

        Assert.Equal((HttpStatusCode.Created, "development"), (grant.Status, (string?)grant.Body!["environment"]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, elsewhere.Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Get, "role-grants?environment=production")).Status);
        Assert.All(await Grants(admin), g => Assert.Equal("development", (string?)g["environment"]));
        // The new developer publishes at once (RF-019, RF-026).
        var developer = await Login("solo.dev", NewPassword);
        callers["solo.dev"] = developer;
        Assert.Equal(HttpStatusCode.Created, (await Send(developer, HttpMethod.Post, "flows", new { folderId = folderA, content = Flow("solo_flow") })).Status);
    }

    private sealed record Operation(string Method, string Path, HashSet<string> Tags, string Permission);

    /// <summary>The operations of docs/api/openapi.yaml with their tags and x-permission, read line by line.</summary>
    private static List<Operation> Operations()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AutomatRpa.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var result = new List<Operation>();
        string? path = null, method = null;
        HashSet<string> tags = [];
        foreach (var line in File.ReadLines(Path.Combine(root, "docs", "api", "openapi.yaml")))
        {
            if (line == "components:")
            {
                break;
            }

            if (Regex.Match(line, "^  (/[^:]*):$") is { Success: true } p)
            {
                path = p.Groups[1].Value;
            }
            else if (Regex.Match(line, "^    (get|post|put|delete|patch):$") is { Success: true } m)
            {
                (method, tags) = (m.Groups[1].Value.ToUpperInvariant(), []);
            }
            else if (Regex.Match(line, @"^      tags: \[(.*)\]$") is { Success: true } t)
            {
                tags = [.. t.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries)];
            }
            else if (Regex.Match(line, "^      x-permission: (.*)$") is { Success: true } x && path is not null && method is not null)
            {
                result.Add(new Operation(method, path, tags, x.Groups[1].Value.Trim()));
            }
        }

        return result;
    }

    private sealed record Caller(HttpClient Client, string Csrf);

    private sealed record Reply(HttpStatusCode Status, JsonObject? Body, string Text, HttpResponseMessage Response);

    private sealed class FixedCallers(AdminCaller caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }
}
