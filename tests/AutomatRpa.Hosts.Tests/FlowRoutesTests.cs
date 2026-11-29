extern alias CliHost;
extern alias CoreHost;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host;
using CoreHost::AutomatRpa.Core.Host.Admin;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The flow and flow version routes of the public API on the core's own host (RF-001, RF-016, RF-017,
/// RF-025; API specification, sections 2 and 4.3): the permission matrix of these routes per role (CA-019.1, part),
/// publication with immutable versions (CA-001.1), the diagnostics of the single validator (CA-001.2, CA-001.3,
/// CA-025.2), idempotent creation (CA-017.2), 404 outside the caller's folders and 403 without the permission,
/// audited (CA-019.7, RF-020), CSRF on every unsafe method and keyset pagination.</summary>
public sealed partial class FlowRoutesTests : IAsyncDisposable
{
    private const string Password = "fake-User-pass-0001";

    private static readonly string Catalog = Path.Combine(AppContext.BaseDirectory, "Catalog");
    private static readonly string Corpus = Path.Combine(AppContext.BaseDirectory, "Corpus");
    private static readonly AuditActor Tester = new("system", null, "tester", "system");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-flows-").FullName;
    private readonly Dictionary<string, Caller> callers = new(StringComparer.Ordinal);
    private CoreRuntime? core;
    private string? pinned;
    private string development = string.Empty;
    private string production = string.Empty;

    /// <summary>Folders of the fixture: two in development, one in production.</summary>
    private readonly string folderA = Guid.CreateVersion7().ToString();
    private readonly string folderB = Guid.CreateVersion7().ToString();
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

    private static string Flow(string key, string url = "https://x.example") => $"""
        schema: automatrpa/flow/v1
        id: {key}
        steps:
          - id: call
            uses: http.request@1.0.0
            with: {"{"} url: {url} {"}"}
        """.ReplaceLineEndings("\n");

    /// <summary>Starts a mixed installation with the product's routes, the step types of the test catalog in both
    /// environments, three folders and one user per role with a grant on each whole environment.</summary>
    private async Task Start()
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
        }, cancellation: TestContext.Current.CancellationToken);
        // The product's own routes (CoreRuntime.ProductRoutes): the flow routes next to the run routes.
        using (var output = new StringWriter())
        using (var error = new StringWriter())
        {
            var code = Cli.Run(["setup", "--name", "Fake Corp", "--mode", "mixed", "--admin", "root.admin", "--tls-self-signed", "localhost,127.0.0.1",
                "--recovery-key-out", Path.Combine(directory, "recovery.key"), "--admin-socket", Socket], new StringReader($"{Password}\nfake recovery passphrase 0001\n"), output, error);
            Assert.True(code == Cli.Ok, error.ToString());
        }

        pinned = core.Setup.TlsKeyFingerprint();
        var environments = core.Setup.Current()!.Environments;
        development = environments.Single(e => e.Kind == "development").Id;
        production = environments.Single(e => e.Kind == "production").Id;
        foreach (var environment in new[] { development, production })
        {
            foreach (var manifest in Directory.GetFiles(Catalog, "*.json").Order(StringComparer.Ordinal).Select(File.ReadAllText))
            {
                var entry = (string)JsonNode.Parse(manifest)!["entry_point"]!["path"]!;
                core.StepTypes!.Publish(environment, manifest, new Dictionary<string, byte[]> { [entry] = Encoding.UTF8.GetBytes("# fake step\n") }, "custom", Tester);
            }
        }

        Sql($"""
            INSERT INTO folders (id, environment_id, name, created_at) VALUES
              ('{folderA}', '{development}', 'a', 0), ('{folderB}', '{development}', 'b', 0), ('{folderP}', '{production}', 'p', 0);
            """);
        foreach (var role in LocalUsers.Roles)
        {
            AddUser(role, (role, development, null), (role, production, null));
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

    /// <summary>A local user with the given grants, inserted straight into the database, outside the routes under
    /// test (the user and role grant routes have their own tests, UserRoutesTests).</summary>
    private void AddUser(string username, params (string Role, string Environment, string? Folder)[] grants)
    {
        var id = Guid.CreateVersion7().ToString();
        Sql("INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES (@id, @name, @name, 'local', @hash, 0);",
            ("@id", id), ("@name", username), ("@hash", PasswordHasher.Hash(Password)));
        foreach (var (role, environment, folder) in grants)
        {
            Sql("INSERT INTO role_grants (id, user_id, role, environment_id, folder_id, granted_by, granted_at) VALUES (@id, @user, @role, @env, @folder, 'tester', 0);",
                ("@id", Guid.CreateVersion7().ToString()), ("@user", id), ("@role", role), ("@env", environment), ("@folder", (object?)folder ?? DBNull.Value));
        }
    }

    private async Task<Caller> Login(string username)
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
        var client = new HttpClient(handler) { BaseAddress = new Uri(core!.ApiAddress!, "/api/v1/") };
        var response = await client.PostAsJsonAsync("session", new { username, password = Password }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var session = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        return new Caller(client, (string)session["csrfToken"]!);
    }

    private async Task<Caller> As(string username) => callers.TryGetValue(username, out var caller) ? caller : callers[username] = await Login(username);

    private static async Task<Reply> Send(
        Caller caller, HttpMethod method, string path, object? body = null, bool csrf = true, string? key = null, string? language = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (body is not null)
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

        if (language is not null)
        {
            request.Headers.AcceptLanguage.ParseAdd(language);
        }

        var response = await caller.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, text.TrimStart().StartsWith('{') ? JsonNode.Parse(text)!.AsObject() : null, text, response);
    }

    private List<(string Action, string Result, string? Actor, string? Target, string? Correlation)> Audit(string prefix)
    {
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT action, result, actor_label, target_id, correlation_id FROM audit_events WHERE action LIKE @prefix ORDER BY id;";
        command.Parameters.AddWithValue("@prefix", prefix + "%");
        using var rows = command.ExecuteReader();
        var list = new List<(string, string, string?, string?, string?)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4)));
        }

        return list;
    }

    /// <summary>A flow published straight into the core, outside the routes under test.</summary>
    private FlowPublication Seed(string environment, string folder, string key)
    {
        var published = core!.PublishFlow(new FlowPublishRequest(environment, folder, key + ".flow.yaml", Encoding.UTF8.GetBytes(Flow(key)), FlowOrigin.Cli, "tester"));
        Assert.True(published.IsPublished);
        return published;
    }

    public static TheoryData<string> Roles() => [.. LocalUsers.Roles];

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task CA_019_1_the_flow_routes_follow_the_permission_matrix_for_each_role_in_each_environment(string role)
    {
        await Start();
        var caller = await As(role);
        foreach (var (environment, name, folder) in new[] { (development, "development", folderA), (production, "production", folderP) })
        {
            var flow = Seed(environment, folder, $"seed_{name}");
            var development = name == "development";
            // The matrix (RF-019; API specification, section 3): history.view for the six roles; definition.read for
            // the Developer and the Approver; ide.use for the Developer, only in development.
            var history = true;
            var definition = role is "developer" or "approver";
            var ide = role == "developer" && development;
            static HttpStatusCode Expect(bool allowed, HttpStatusCode ok) => allowed ? ok : HttpStatusCode.Forbidden;

            Assert.Equal(Expect(history, HttpStatusCode.OK), (await Send(caller, HttpMethod.Get, $"flows?environment={name}")).Status);
            Assert.Equal(Expect(history, HttpStatusCode.OK), (await Send(caller, HttpMethod.Get, $"flows/{flow.FlowId}")).Status);
            Assert.Equal(Expect(definition, HttpStatusCode.OK), (await Send(caller, HttpMethod.Get, $"flows/{flow.FlowId}/versions")).Status);
            Assert.Equal(Expect(definition, HttpStatusCode.OK), (await Send(caller, HttpMethod.Get, $"flow-versions/{flow.VersionId}")).Status);
            Assert.Equal(Expect(definition, HttpStatusCode.OK), (await Send(caller, HttpMethod.Get, $"flow-versions/{flow.VersionId}/content")).Status);
            Assert.Equal(Expect(ide, HttpStatusCode.OK),
                (await Send(caller, HttpMethod.Post, "flows/validate", new { environment = name, content = Flow("any") })).Status);
            Assert.Equal(Expect(ide, HttpStatusCode.Created),
                (await Send(caller, HttpMethod.Post, $"flows/{flow.FlowId}/versions", new { content = Flow($"seed_{name}", "https://y.example") })).Status);
            var created = await Send(caller, HttpMethod.Post, "flows", new { environment = name, folderId = folder, content = Flow($"new_{name}") });
            Assert.Equal(Expect(ide, HttpStatusCode.Created), created.Status);
            if (!ide)
            {
                Assert.Equal("permission.denied", (string?)created.Body!["code"]);
            }
        }

        // Every refusal is audited as authorization.denied, with the caller (API specification, section 2.4,
        // rule 5; api-security.md). Per environment: three definition.read routes and three ide.use routes.
        var denied = Audit("authorization.denied");
        Assert.All(denied, a => Assert.Equal(("denied", role), (a.Result, a.Actor)));
        Assert.Equal(role switch { "developer" => 3, "approver" => 6, _ => 12 }, denied.Count);
    }

    [Fact]
    public async Task CA_018_2_the_clis_domain_commands_get_the_same_answers_of_the_permission_matrix_as_the_api()
    {
        await Start();
        var file = Path.Combine(directory, "cli_flow.flow.yaml");
        await File.WriteAllTextAsync(file, Flow("cli_flow"), TestContext.Current.CancellationToken);

        (int Code, string Output, string Error) As(string user, params string[] args)
        {
            var profile = Path.Combine(directory, "profile-" + user);
            using var output = new StringWriter();
            using var error = new StringWriter();
            var code = CliHost::AutomatRpa.Cli.DomainCommands.TryRun(args, new StringReader(Password + "\n"), output, error, profile)
                ?? CliHost::AutomatRpa.Cli.FlowRunCommands.TryRun(args, output, error, profile) ?? -1;
            return (code, output.ToString(), error.ToString());
        }

        foreach (var user in new[] { "reader", "developer" })
        {
            var login = As(user, "login", "--server", new Uri(core!.ApiAddress!, "/").ToString(), "--user", user, "--pin", pinned!);
            Assert.True(login.Code == 0, login.Error);
        }

        // ide.use: the reader is refused by the API and the CLI says so; the developer publishes.
        var refused = As("reader", "flow", "publish", file, "--folder", folderA, "--environment", "development");
        var allowed = As("developer", "flow", "publish", file, "--folder", folderA, "--environment", "development");
        Assert.Equal(77, refused.Code);
        Assert.Contains("(403)", refused.Error, StringComparison.Ordinal);
        Assert.True(allowed.Code == 0, allowed.Error);
        // history.view: both read the flows.
        Assert.Contains("cli_flow", As("reader", "flow", "list", "--environment", "development").Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DEC_117_get_folders_lists_the_default_folder_and_only_the_folders_the_caller_sees()
    {
        await Start();
        AddUser("only.a", ("operator", development, folderA));
        AddUser("nobody");

        var all = await Send(await As("reader"), HttpMethod.Get, "folders?environment=development");
        var onlyA = await Send(await As("only.a"), HttpMethod.Get, "folders?environment=development");
        var none = await Send(await As("nobody"), HttpMethod.Get, "folders?environment=development");
        var mixed = await Send(await As("reader"), HttpMethod.Get, "folders");

        Assert.Equal(HttpStatusCode.OK, all.Status);
        Assert.Equal(["a", "b", "default"], all.Body!["items"]!.AsArray().Select(f => (string)f!["name"]!));
        Assert.All(all.Body["items"]!.AsArray(), f => Assert.Equal("development", (string?)f!["environment"]));
        Assert.Equal([folderA], onlyA.Body!["items"]!.AsArray().Select(f => (string)f!["id"]!));
        Assert.Empty(none.Body!["items"]!.AsArray());
        // The installation is in mixed mode: the environment must be named.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mixed.Status);
    }

    [Fact]
    public async Task CA_001_1_each_published_version_gets_an_immutable_id_and_the_same_content_creates_nothing()
    {
        await Start();
        var developer = await As("developer");

        var created = await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content = Flow("billing"), message = "first" });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var flowId = (string)created.Body!["id"]!;
        var first = created.Body["activeVersion"]!;
        Assert.Equal(("billing", "development", folderA, 1), ((string)created.Body["key"]!, (string)created.Body["environment"]!, (string)created.Body["folderId"]!, (int)first["number"]!));
        Assert.Equal($"/api/v1/flows/{flowId}", created.Response.Headers.Location!.OriginalString);
        // A version saved from a browser session is the IDE's (RF-025); a bearer token's stays api.
        Assert.Equal("ide", (string?)first["origin"]);
        Assert.Matches("^sha256:[0-9a-f]{64}$", (string)first["contentHash"]!);

        var second = await Send(developer, HttpMethod.Post, $"flows/{flowId}/versions", new { content = Flow("billing", "https://y.example") });
        var same = await Send(developer, HttpMethod.Post, $"flows/{flowId}/versions", new { content = Flow("billing", "https://y.example") });
        var otherKey = await Send(developer, HttpMethod.Post, $"flows/{flowId}/versions", new { content = Flow("other") });
        var taken = await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content = Flow("billing") });

        Assert.Equal(HttpStatusCode.Created, second.Status);
        Assert.Equal(2, (int)second.Body!["number"]!);
        Assert.NotEqual((string)first["id"]!, (string)second.Body["id"]!);
        Assert.Equal(HttpStatusCode.OK, same.Status);
        Assert.Equal((string)second.Body["id"]!, (string)same.Body!["id"]!);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (otherKey.Status, (string?)otherKey.Body!["code"]));
        Assert.Equal((HttpStatusCode.Conflict, "resource.name_taken"), (taken.Status, (string?)taken.Body!["code"]));
        // In development the new version becomes the active one, and the ETag (the resource version) moves.
        var flow = await Send(developer, HttpMethod.Get, $"flows/{flowId}");
        Assert.Equal(2, (int)flow.Body!["activeVersion"]!["number"]!);
        Assert.Equal($"\"{(long)flow.Body["version"]!}\"", flow.Response.Headers.ETag!.ToString());
        // Version 1 is unchanged and readable by its id, as text too.
        var one = await Send(developer, HttpMethod.Get, $"flow-versions/{(string)first["id"]!}");
        var text = await Send(developer, HttpMethod.Get, $"flow-versions/{(string)first["id"]!}/content");
        Assert.Equal(Flow("billing"), (string?)one.Body!["content"]);
        Assert.Equal("first", (string?)one.Body["message"]);
        Assert.Equal(flowId, (string?)one.Body["flowId"]);
        Assert.Equal(Flow("billing"), text.Text);
        Assert.Equal("text/yaml", text.Response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment; filename=\"billing.flow.yaml\"", text.Response.Content.Headers.ContentDisposition?.ToString());
        // RNF-016: every download is audited.
        Assert.Single(Audit("flow.version.download"), a => a.Result == "allowed" && a.Target == (string)first["id"]! && a.Actor == "developer");
        Assert.Equal(HttpStatusCode.NotFound, (await Send(developer, HttpMethod.Get, $"flow-versions/{Guid.CreateVersion7()}")).Status);
        // Audited in the transaction of the change: one record per created flow and version.
        var audit = Audit("flow.");
        Assert.Single(audit, a => a.Action == "flow.create" && a.Result == "allowed" && a.Target == flowId && a.Actor == "developer");
        Assert.Single(audit, a => a.Action == "flow.version.create" && a.Result == "allowed" && a.Target == (string)second.Body["id"]!
            && a.Correlation == second.Response.Headers.GetValues(PublicApi.CorrelationHeader).Single());
    }

    public static TheoryData<string, string> InvalidCorpus() => new(
        Directory.GetFiles(Corpus, "*.flow.yaml", SearchOption.AllDirectories).Where(f => f.Contains($"{Path.DirectorySeparatorChar}invalid{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).SelectMany(f => new[] { (Path.GetRelativePath(Corpus, f), "pt-BR"), (Path.GetRelativePath(Corpus, f), "en") }));

    [Theory]
    [MemberData(nameof(InvalidCorpus))]
    public async Task CA_025_2_the_api_gives_the_diagnostics_of_the_cli_validator_in_the_callers_language(string file, string language)
    {
        await Start();
        var developer = await As("developer");
        var content = await File.ReadAllTextAsync(Path.Combine(Corpus, file), TestContext.Current.CancellationToken);
        var name = Path.GetFileName(file);

        var validated = await Send(developer, HttpMethod.Post, "flows/validate", new { environment = "development", fileName = name, content }, language: language);
        var published = await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content }, language: language);

        string cli;
        int exit;
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            exit = Cli.Run(["validate", "--catalog", Catalog, "--format", "json", Path.Combine(Corpus, file)], output, error);
            cli = output.ToString();
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }

        static string Line(JsonNode d) => $"{(string)d["code"]!} {(int)d["line"]!}:{(int)d["column"]!} {(string)d["path"]!} {(string)d["message"]!}";
        var expected = JsonNode.Parse(cli)!.AsArray().Single()!["diagnostics"]!.AsArray().Select(d => Line(d!)).ToList();
        Assert.Equal(HttpStatusCode.OK, validated.Status);
        Assert.Equal(expected, validated.Body!["diagnostics"]!.AsArray().Select(d => Line(d!)));
        Assert.Equal(exit == Cli.Ok, (bool)validated.Body["valid"]!);
        if (exit == Cli.Ok)
        {
            // A file whose refusal needs the environment (its vault) is valid for the CLI and for the validator
            // alike; the API publishes it.
            Assert.Equal(HttpStatusCode.Created, published.Status);
            return;
        }

        Assert.Equal(Cli.Invalid, exit);
        Assert.All(validated.Body["diagnostics"]!.AsArray(), d => Assert.Equal(name, (string?)d!["file"]));
        // CA-001.2: publication refuses the document with the same diagnostics, and writes nothing.
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "flow.invalid"), (published.Status, (string?)published.Body!["code"]));
        Assert.Equal(expected, published.Body["errors"]!.AsArray().Select(d => Line(d!)));
        Assert.Empty((await Send(developer, HttpMethod.Get, "flows?environment=development")).Body!["items"]!.AsArray());
        Assert.Empty(Audit("flow.create"));
    }

    [Fact]
    public async Task CA_001_3_validation_of_a_valid_document_gives_the_content_hash_of_the_version_it_would_become()
    {
        await Start();
        var developer = await As("developer");

        var validated = await Send(developer, HttpMethod.Post, "flows/validate", new { environment = "development", content = Flow("hashed") });
        var created = await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content = Flow("hashed") });

        Assert.True((bool)validated.Body!["valid"]!);
        Assert.Empty(validated.Body["diagnostics"]!.AsArray());
        Assert.Equal((string?)created.Body!["activeVersion"]!["contentHash"], (string?)validated.Body["contentHash"]);
    }

    [Fact]
    public async Task CA_017_2_the_same_idempotency_key_replays_the_creation_and_another_body_is_refused()
    {
        await Start();
        var developer = await As("developer");
        var body = new { environment = "development", folderId = folderA, content = Flow("replayed") };

        var first = await Send(developer, HttpMethod.Post, "flows", body, key: "fake-key-0001");
        var again = await Send(developer, HttpMethod.Post, "flows", body, key: "fake-key-0001");
        var other = await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content = Flow("replayed_two") }, key: "fake-key-0001");
        var shortKey = await Send(developer, HttpMethod.Post, "flows", body, key: "short");

        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.False(first.Response.Headers.Contains(FlowRoutes.ReplayedHeader));
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal("true", again.Response.Headers.GetValues(FlowRoutes.ReplayedHeader).Single());
        Assert.Equal((string?)first.Body!["id"], (string?)again.Body!["id"]);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "idempotency_key_reused"), (other.Status, (string?)other.Body!["code"]));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (shortKey.Status, (string?)shortKey.Body!["code"]));
        Assert.Single(Audit("flow.create"));

        // The same for a version; the key is per caller and route family.
        var flowId = (string)first.Body["id"]!;
        var version = new { content = Flow("replayed", "https://y.example") };
        var v1 = await Send(developer, HttpMethod.Post, $"flows/{flowId}/versions", version, key: "fake-key-0001");
        var v2 = await Send(developer, HttpMethod.Post, $"flows/{flowId}/versions", version, key: "fake-key-0001");
        var v3 = await Send(developer, HttpMethod.Post, $"flows/{flowId}/versions", new { content = Flow("replayed", "https://z.example") }, key: "fake-key-0001");
        Assert.Equal(HttpStatusCode.Created, v1.Status);
        Assert.Equal((HttpStatusCode.OK, "true"), (v2.Status, v2.Response.Headers.GetValues(FlowRoutes.ReplayedHeader).Single()));
        Assert.Equal((string?)v1.Body!["id"], (string?)v2.Body!["id"]);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "idempotency_key_reused"), (v3.Status, (string?)v3.Body!["code"]));
        Assert.Single(Audit("flow.version.create"));
    }

    [Fact]
    public async Task CA_019_7_a_flow_outside_the_callers_folders_answers_404_and_a_missing_permission_403_audited()
    {
        await Start();
        AddUser("scoped.developer", ("developer", development, folderA));
        AddUser("scoped.reader", ("reader", development, folderA));
        var inA = Seed(development, folderA, "in_a");
        var inB = Seed(development, folderB, "in_b");
        var developer = await As("scoped.developer");
        var reader = await As("scoped.reader");

        // Folder B is out of reach: every route answers 404, as for an id that does not exist.
        foreach (var path in new[] { $"flows/{inB.FlowId}", $"flows/{inB.FlowId}/versions", $"flow-versions/{inB.VersionId}", $"flow-versions/{inB.VersionId}/content", $"flows/{Guid.CreateVersion7()}" })
        {
            var reply = await Send(developer, HttpMethod.Get, path);
            Assert.Equal((HttpStatusCode.NotFound, "resource.not_found"), (reply.Status, (string?)reply.Body!["code"]));
        }

        Assert.Equal(HttpStatusCode.NotFound, (await Send(developer, HttpMethod.Post, $"flows/{inB.FlowId}/versions", new { content = Flow("in_b", "https://y.example") })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderB, content = Flow("into_b") })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(developer, HttpMethod.Get, $"flows/{inA.FlowId}/versions")).Status);
        Assert.Equal(HttpStatusCode.Created, (await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content = Flow("into_a") })).Status);
        var listed = (await Send(developer, HttpMethod.Get, "flows?environment=development")).Body!["items"]!.AsArray().Select(f => (string)f!["key"]!).Order(StringComparer.Ordinal);
        Assert.Equal(["in_a", "into_a"], listed);
        Assert.Empty((await Send(developer, HttpMethod.Get, "flows?environment=production")).Body!["items"]!.AsArray());

        // The reader sees the flow of folder A but may not read its definition: 403, and the refusal is audited.
        Assert.Equal(HttpStatusCode.OK, (await Send(reader, HttpMethod.Get, $"flows/{inA.FlowId}")).Status);
        var refused = await Send(reader, HttpMethod.Get, $"flows/{inA.FlowId}/versions");
        Assert.Equal((HttpStatusCode.Forbidden, "permission.denied"), (refused.Status, (string?)refused.Body!["code"]));
        Assert.Contains(Audit("authorization.denied"), a => a == ("authorization.denied", "denied", "scoped.reader", inA.FlowId,
            refused.Response.Headers.GetValues(PublicApi.CorrelationHeader).Single()));
        // A 404 reveals nothing and is not a refusal of a visible resource.
        Assert.DoesNotContain(Audit("authorization.denied"), a => a.Target == inB.FlowId);
    }

    [Fact]
    public async Task RF_019_every_unsafe_flow_route_needs_the_csrf_token_of_the_session()
    {
        await Start();
        var developer = await As("developer");
        var flow = Seed(development, folderA, "csrf");

        foreach (var (path, body) in new (string, object)[]
        {
            ("flows", new { environment = "development", folderId = folderA, content = Flow("csrf_new") }),
            ("flows/validate", new { environment = "development", content = Flow("csrf_new") }),
            ($"flows/{flow.FlowId}/versions", new { content = Flow("csrf", "https://y.example") }),
        })
        {
            var reply = await Send(developer, HttpMethod.Post, path, body, csrf: false);
            Assert.Equal((HttpStatusCode.Forbidden, "csrf.invalid"), (reply.Status, (string?)reply.Body!["code"]));
        }

        Assert.Empty(Audit("flow.create"));
        Assert.Empty(Audit("flow.version.create"));
    }

    [Fact]
    public async Task RF_016_lists_are_keyset_pages_newest_first_and_the_environment_is_required_in_mixed_mode()
    {
        await Start();
        var reader = await As("reader");
        var seeded = new List<string>();
        for (var i = 1; i <= 5; i++)
        {
            seeded.Add(Seed(development, i % 2 == 0 ? folderA : folderB, $"page_{i}").FlowId!);
            // Flows created in the same millisecond come in id order, which a version 7 UUID does not keep
            // within a millisecond: each one in a millisecond of its own, so "newest first" is defined.
            await Task.Delay(3, TestContext.Current.CancellationToken);
        }

        var flowId = seeded[0];
        for (var i = 0; i < 4; i++)
        {
            core!.PublishFlow(new FlowPublishRequest(development, folderB, "page_1.flow.yaml", Encoding.UTF8.GetBytes(Flow("page_1", $"https://v{i}.example")), FlowOrigin.Cli, "tester"));
        }

        var keys = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await Send(reader, HttpMethod.Get, $"flows?environment=development&limit=2{(cursor is null ? string.Empty : "&cursor=" + cursor)}");
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Equal(2, (int)page.Body!["page"]!["limit"]!);
            keys.AddRange(page.Body["items"]!.AsArray().Select(f => (string)f!["key"]!));
            cursor = (string?)page.Body["page"]!["nextCursor"];
            pages++;
        }
        while (cursor is not null);

        Assert.Equal(3, pages);
        Assert.Equal(["page_5", "page_4", "page_3", "page_2", "page_1"], keys);
        var filtered = await Send(reader, HttpMethod.Get, $"flows?environment=development&folder={folderA}&q=page");
        Assert.Equal(["page_4", "page_2"], filtered.Body!["items"]!.AsArray().Select(f => (string)f!["key"]!));

        var approver = await As("approver");
        var numbers = new List<int>();
        cursor = null;
        do
        {
            var page = await Send(approver, HttpMethod.Get, $"flows/{flowId}/versions?limit=2{(cursor is null ? string.Empty : "&cursor=" + cursor)}");
            Assert.All(page.Body!["items"]!.AsArray(), v => Assert.False(v!.AsObject().ContainsKey("content")));
            numbers.AddRange(page.Body["items"]!.AsArray().Select(v => (int)v!["number"]!));
            cursor = (string?)page.Body["page"]!["nextCursor"];
        }
        while (cursor is not null);

        Assert.Equal([5, 4, 3, 2, 1], numbers);
        foreach (var bad in new[] { "flows", "flows?environment=staging", "flows?environment=development&limit=0", "flows?environment=development&limit=201",
            "flows?environment=development&cursor=not-a-cursor", $"flows/{flowId}/versions?cursor=not-a-cursor" })
        {
            var reply = await Send(approver, HttpMethod.Get, bad);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (reply.Status, (string?)reply.Body!["code"]));
        }

        var malformed = new HttpRequestMessage(HttpMethod.Post, "flows/validate") { Content = new StringContent("{not json", Encoding.UTF8, "application/json") };
        malformed.Headers.Add(PublicApi.CsrfHeader, (await As("developer")).Csrf);
        var response = await (await As("developer")).Client.SendAsync(malformed, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RF_008_the_settings_of_a_flow_are_read_and_replaced_with_validation_an_etag_and_an_audit_record()
    {
        await Start();
        var flow = Seed(development, folderA, "tuned");
        var ops = await As("operator");
        var reader = await As("reader");
        var path = $"flows/{flow.FlowId}/settings";

        // Never set: the defaults of the data model, version 0.
        var initial = await Send(ops, HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, initial.Status);
        Assert.Equal("""{"maxConcurrentRuns":null,"overlapPolicy":"queue","maxQueueWaitMs":null,"defaultPriority":"normal"}""", initial.Body!.ToJsonString());
        Assert.Equal("\"0\"", initial.Response.Headers.ETag!.ToString());

        var put = await Send(ops, HttpMethod.Put, path, new { maxConcurrentRuns = 3, overlapPolicy = "allow", maxQueueWaitMs = 60000, defaultPriority = "high" }, ifMatch: "\"0\"");
        Assert.Equal(HttpStatusCode.OK, put.Status);
        Assert.Equal("""{"maxConcurrentRuns":3,"overlapPolicy":"allow","maxQueueWaitMs":60000,"defaultPriority":"high"}""", put.Body!.ToJsonString());
        Assert.Equal("\"1\"", put.Response.Headers.ETag!.ToString());
        Assert.Equal(put.Body.ToJsonString(), (await Send(ops, HttpMethod.Get, path)).Body!.ToJsonString());
        Assert.Equal("allow", (string?)(await Send(reader, HttpMethod.Get, $"flows/{flow.FlowId}")).Body!["settings"]!["overlapPolicy"]);

        // A stale ETag is refused; without If-Match the change applies; a field left out takes its default.
        var stale = await Send(ops, HttpMethod.Put, path, new { overlapPolicy = "drop" }, ifMatch: "\"0\"");
        Assert.Equal((HttpStatusCode.PreconditionFailed, "concurrency.stale"), (stale.Status, (string?)stale.Body!["code"]));
        var partial = await Send(ops, HttpMethod.Put, path, new { overlapPolicy = "drop" });
        Assert.Equal("""{"maxConcurrentRuns":null,"overlapPolicy":"drop","maxQueueWaitMs":null,"defaultPriority":"normal"}""", partial.Body!.ToJsonString());
        Assert.Equal("\"2\"", partial.Response.Headers.ETag!.ToString());

        foreach (var bad in new object[]
        {
            new { maxConcurrentRuns = 0 }, new { maxConcurrentRuns = "3" }, new { overlapPolicy = "skip" }, new { maxQueueWaitMs = 0 },
            new { maxQueueWaitMs = 1.5 }, new { defaultPriority = "urgent" }, new { overlapPolicy = (string?)null }, new { unknown = 1 },
        })
        {
            var refused = await Send(ops, HttpMethod.Put, path, bad);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (refused.Status, (string?)refused.Body!["code"]));
        }

        // flow.settings.manage: the Reader is refused, audited; CSRF holds; an unknown flow is a 404.
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, HttpMethod.Get, path)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, HttpMethod.Put, path, new { overlapPolicy = "allow" })).Status);
        var noCsrf = await Send(ops, HttpMethod.Put, path, new { overlapPolicy = "allow" }, csrf: false);
        Assert.Equal((HttpStatusCode.Forbidden, "csrf.invalid"), (noCsrf.Status, (string?)noCsrf.Body!["code"]));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(ops, HttpMethod.Get, $"flows/{Guid.CreateVersion7()}/settings")).Status);
        Assert.Equal(2, Audit("authorization.denied").Count(a => a.Actor == "reader" && a.Target == flow.FlowId));

        // Every change is audited once, with the caller; refused and stale ones change nothing.
        var updates = Audit("flow.settings.update");
        Assert.Equal(2, updates.Count);
        Assert.All(updates, a => Assert.Equal(("allowed", "operator", flow.FlowId), (a.Result, a.Actor, a.Target)));
        Assert.Equal("\"2\"", (await Send(ops, HttpMethod.Get, path)).Response.Headers.ETag!.ToString());
    }

    [Fact]
    public async Task CA_008_5_a_trigger_the_drop_policy_discards_answers_409_and_is_audited_and_the_default_priority_applies()
    {
        await Start();
        var flow = Seed(development, folderA, "single");
        Sql($"UPDATE flows SET active_version_id = '{flow.VersionId}' WHERE id = '{flow.FlowId}';");
        var ops = await As("operator");
        Assert.Equal(HttpStatusCode.OK, (await Send(ops, HttpMethod.Put, $"flows/{flow.FlowId}/settings", new { overlapPolicy = "drop", defaultPriority = "low" })).Status);

        var first = await Send(ops, HttpMethod.Post, "runs", new { flow = new { id = flow.FlowId }, parameters = new { } });
        var dropped = await Send(ops, HttpMethod.Post, "runs", new { flow = new { id = flow.FlowId }, parameters = new { }, priority = "high" });

        // The trigger without a priority takes the flow's default.
        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal("low", (string?)first.Body!["priority"]);
        Assert.Equal((HttpStatusCode.Conflict, "run.dropped_by_overlap_policy"), (dropped.Status, (string?)dropped.Body!["code"]));
        var drop = Assert.Single(Audit("run.dropped"));
        Assert.Equal(("allowed", "operator", flow.FlowId), (drop.Result, drop.Actor, drop.Target));
        Assert.Equal(dropped.Response.Headers.GetValues(PublicApi.CorrelationHeader).Single(), drop.Correlation);
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT (SELECT count(*) FROM runs WHERE flow_id = '{flow.FlowId}'), (SELECT detail FROM audit_events WHERE action = 'run.dropped');";
        using var row = command.ExecuteReader();
        Assert.True(row.Read());
        Assert.Equal(1L, row.GetInt64(0));
        var detail = JsonNode.Parse(row.GetString(1))!;
        Assert.Equal((string)first.Body["id"]!, (string?)detail["activeRunIds"]![0]);
        Assert.Equal("run.dropped_by_overlap_policy", (string?)detail["code"]);
    }

    private sealed record Caller(HttpClient Client, string Csrf);

    private sealed record Reply(HttpStatusCode Status, JsonObject? Body, string Text, HttpResponseMessage Response);

    private sealed class FixedCallers(AdminCaller caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }
}
