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

/// <summary>The administration routes of persistent variables on the core's own host (RF-028; API specification,
/// section 4.7): a manual correction is audited without its value (CA-028.6), <c>state.manage</c> on the whole
/// environment (403 audited, 404 outside the caller's environments), <c>If-Match</c> on the value revision, values
/// checked against the variable's type, and the provisional declaration of global variables with their writers
/// (DEC-121, CA-028.4).</summary>
public sealed class StateRoutesTests : IAsyncDisposable
{
    private const string Password = "fake-State-pass-0001";

    private readonly string directory = Directory.CreateTempSubdirectory("arp-state-").FullName;
    private readonly Dictionary<string, Caller> callers = new(StringComparer.Ordinal);
    private readonly string folderD = Guid.CreateVersion7().ToString();
    private readonly string folderP = Guid.CreateVersion7().ToString();
    private readonly string flowD = Guid.CreateVersion7().ToString();
    private readonly string flowP = Guid.CreateVersion7().ToString();
    private CoreRuntime? core;
    private string? pinned;
    private string development = string.Empty;
    private string production = string.Empty;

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

    /// <summary>A mixed installation with the product's routes, the first administrator <c>root.admin</c>
    /// (Administrator in every environment), a folder and a flow in each environment.</summary>
    private async Task Start()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport of the administration channel");
        core = await CoreRuntime.StartAsync(new CoreOptions(Data, "1.2.3-test")
        {
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = Socket,
            AdminCallers = new FixedCallers(new AdminCaller("FAKE\\admin", "S-1-5-21-1-2-3-500", "interactive", 77, 1, true, true, false, false)),
        }, cancellation: TestContext.Current.CancellationToken);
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
        foreach (var (folder, flow, environment, key) in new[] { (folderD, flowD, development, "dev_flow"), (folderP, flowP, production, "prod_flow") })
        {
            Sql("INSERT INTO folders (id, environment_id, name, created_at) VALUES (@id, @env, @name, 0);", ("@id", folder), ("@env", environment), ("@name", key));
            Sql("INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES (@id, @env, @folder, @key, 'tester', 0);",
                ("@id", flow), ("@env", environment), ("@folder", folder), ("@key", key));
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

    /// <summary>A flow variable as a step would have written it, inserted outside the routes under test.</summary>
    private string AddVariable(string environment, string flow, string name, string type, string valueJson)
    {
        var id = Guid.CreateVersion7().ToString();
        Sql("""
            INSERT INTO state_variables (id, environment_id, scope, flow_id, name, type, value, value_revision, updated_by, updated_at)
            VALUES (@id, @env, 'flow', @flow, @name, @type, @value, 1, 'step_run:fake', 0);
            """, ("@id", id), ("@env", environment), ("@flow", flow), ("@name", name), ("@type", type), ("@value", valueJson));
        return id;
    }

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
        var client = NewClient();
        var response = await client.PostAsJsonAsync("session", new { username, password = Password }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var session = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        return new Caller(client, (string)session["csrfToken"]!);
    }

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

    private static async Task<Reply> Send(Caller caller, HttpMethod method, string path, object? body = null, string? ifMatch = null)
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

        if (method != HttpMethod.Get)
        {
            request.Headers.Add(PublicApi.CsrfHeader, caller.Csrf);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        var response = await caller.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var answer = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, answer.TrimStart().StartsWith('{') ? JsonNode.Parse(answer)!.AsObject() : null, response);
    }

    private List<(string Action, string Result, string? Actor, string? Target, string? Environment, string Detail)> Audit(string action)
    {
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT action, result, actor_label, target_id, environment_id, detail FROM audit_events WHERE action = @action ORDER BY id;";
        command.Parameters.AddWithValue("@action", action);
        using var rows = command.ExecuteReader();
        var list = new List<(string, string, string?, string?, string?, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4),
                rows.GetString(5)));
        }

        return list;
    }

    private static string? Code(Reply reply) => (string?)reply.Body?["code"];

    [Fact]
    public async Task CA_028_6_a_manual_correction_by_an_administrator_is_audited()
    {
        await Start();
        var id = AddVariable(development, flowD, "last_invoice", "decimal", "\"10.00\"");
        var admin = await As("root.admin");

        var read = await Send(admin, HttpMethod.Get, $"state/variables/{id}");
        Assert.Equal(HttpStatusCode.OK, read.Status);
        Assert.Equal("\"1\"", read.Response.Headers.ETag?.Tag);
        Assert.Equal(("10.00", "development", "flow", flowD), ((string?)read.Body!["value"], (string?)read.Body["environment"], (string?)read.Body["scope"], (string?)read.Body["flowId"]));

        var corrected = await Send(admin, HttpMethod.Put, $"state/variables/{id}", new { value = "12345.67" }, ifMatch: "\"1\"");

        Assert.Equal(HttpStatusCode.OK, corrected.Status);
        Assert.Equal("\"2\"", corrected.Response.Headers.ETag?.Tag);
        Assert.Equal(("12345.67", 2L), ((string?)corrected.Body!["value"], (long)corrected.Body["revision"]!));
        Assert.Equal("\"12345.67\"", Scalar($"SELECT value FROM state_variables WHERE id = '{id}';"));
        Assert.StartsWith("user:", Scalar($"SELECT updated_by FROM state_variables WHERE id = '{id}';"), StringComparison.Ordinal);
        var record = Assert.Single(Audit("state.variable.correct"));
        Assert.Equal(("allowed", "root.admin", id, development), (record.Result, record.Actor, record.Target, record.Environment));
        var detail = JsonNode.Parse(record.Detail)!;
        Assert.Equal(("last_invoice", "flow", flowD, 1L, 2L),
            ((string?)detail["name"], (string?)detail["scope"], (string?)detail["flowId"], (long)detail["oldRevision"]!, (long)detail["newRevision"]!));
        // RF-020: the record names the variable, never its old or new value.
        Assert.DoesNotContain("12345.67", record.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("10.00", record.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RF_028_a_correction_needs_the_current_revision_in_if_match()
    {
        await Start();
        var id = AddVariable(development, flowD, "cursor", "string", "\"a\"");
        var admin = await As("root.admin");

        var missing = await Send(admin, HttpMethod.Put, $"state/variables/{id}", new { value = "b" });
        var stale = await Send(admin, HttpMethod.Put, $"state/variables/{id}", new { value = "b" }, ifMatch: "\"7\"");
        var staleClear = await Send(admin, HttpMethod.Delete, $"state/variables/{id}", ifMatch: "\"7\"");

        Assert.Equal((HttpStatusCode.PreconditionRequired, "concurrency.required"), (missing.Status, Code(missing)));
        Assert.Equal((HttpStatusCode.PreconditionFailed, "concurrency.stale"), (stale.Status, Code(stale)));
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleClear.Status);
        Assert.Equal("\"a\"|1", Scalar($"SELECT value || '|' || value_revision FROM state_variables WHERE id = '{id}';"));
        Assert.Empty(Audit("state.variable.correct"));
        Assert.Empty(Audit("state.variable.clear"));
    }

    [Fact]
    public async Task RF_028_a_value_must_fit_the_type_and_the_size_of_the_variable()
    {
        await Start();
        var counter = AddVariable(development, flowD, "counter", "int", "3");
        var note = AddVariable(development, flowD, "note", "string", "\"x\"");
        var admin = await As("root.admin");

        var wrong = await Send(admin, HttpMethod.Put, $"state/variables/{counter}", new { value = "three" }, ifMatch: "\"1\"");
        var large = await Send(admin, HttpMethod.Put, $"state/variables/{note}", new { value = new string('y', 70_000) }, ifMatch: "\"1\"");
        var noValue = await Send(admin, HttpMethod.Put, $"state/variables/{note}", new { }, ifMatch: "\"1\"");
        var writersOfFlow = await Send(admin, HttpMethod.Put, $"state/variables/{note}", new { value = "z", writers = new[] { flowD } }, ifMatch: "\"1\"");
        var right = await Send(admin, HttpMethod.Put, $"state/variables/{counter}", new { value = 4 }, ifMatch: "\"1\"");

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "state.value_wrong_type"), (wrong.Status, Code(wrong)));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "state.value_too_large"), (large.Status, Code(large)));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (noValue.Status, Code(noValue)));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (writersOfFlow.Status, Code(writersOfFlow)));
        Assert.Equal(HttpStatusCode.OK, right.Status);
        Assert.Equal("\"x\"", Scalar($"SELECT value FROM state_variables WHERE id = '{note}';"));
        Assert.Single(Audit("state.variable.correct"));
    }

    [Fact]
    public async Task RF_028_state_manage_is_needed_on_the_whole_environment_and_other_environments_are_not_found()
    {
        await Start();
        var id = AddVariable(development, flowD, "counter", "int", "3");
        AddUser("dev.reader", ("reader", development, null));
        AddUser("prod.admin", ("administrator", production, null));
        AddUser("folder.admin", ("administrator", development, folderD));

        foreach (var name in new[] { "dev.reader", "folder.admin" })
        {
            var caller = await As(name);
            var read = await Send(caller, HttpMethod.Get, $"state/variables/{id}");
            var put = await Send(caller, HttpMethod.Put, $"state/variables/{id}", new { value = 9 }, ifMatch: "\"1\"");
            var delete = await Send(caller, HttpMethod.Delete, $"state/variables/{id}");
            var list = await Send(caller, HttpMethod.Get, "state/variables?environment=development");
            Assert.All([read, put, delete, list], r => Assert.Equal((HttpStatusCode.Forbidden, "permission.denied"), (r.Status, Code(r))));
        }

        var outsider = await As("prod.admin");
        var hidden = await Send(outsider, HttpMethod.Get, $"state/variables/{id}");
        var hiddenPut = await Send(outsider, HttpMethod.Put, $"state/variables/{id}", new { value = 9 }, ifMatch: "\"1\"");
        var own = await Send(outsider, HttpMethod.Get, "state/variables?environment=production");

        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), (hidden.Status, hiddenPut.Status));
        Assert.Equal((HttpStatusCode.OK, 0), (own.Status, own.Body!["items"]!.AsArray().Count));
        Assert.Equal("3|1", Scalar($"SELECT value || '|' || value_revision FROM state_variables WHERE id = '{id}';"));
        var denied = Audit("authorization.denied").Select(a => JsonNode.Parse(a.Detail)!).Where(d => (string?)d["permission"] == Permissions.StateManage).ToList();
        Assert.Equal(8, denied.Count);
        Assert.Contains(denied, d => (string?)d["operation"] == "state.variable.correct");
        Assert.Empty(Audit("state.variable.correct"));
    }

    [Fact]
    public async Task RF_028_the_list_shows_the_variables_of_one_environment_with_their_values()
    {
        await Start();
        var dev = AddVariable(development, flowD, "counter", "int", "3");
        AddVariable(production, flowP, "counter", "int", "40");
        var admin = await As("root.admin");

        var list = await Send(admin, HttpMethod.Get, "state/variables?environment=development");
        var byFlow = await Send(admin, HttpMethod.Get, $"state/variables?environment=production&flowId={flowD}");
        var noEnvironment = await Send(admin, HttpMethod.Get, "state/variables");
        var badFlow = await Send(admin, HttpMethod.Get, "state/variables?environment=development&flowId=x");

        var item = Assert.Single(list.Body!["items"]!.AsArray())!;
        Assert.Equal((dev, 3, "int"), ((string?)item["id"], (int)item["value"]!, (string?)item["type"]));
        // CA-028.5: development values do not appear in production.
        Assert.Empty(byFlow.Body!["items"]!.AsArray());
        Assert.Equal((HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity), (noEnvironment.Status, badFlow.Status));
    }

    [Fact]
    public async Task CA_028_4_an_administrator_declares_a_global_variable_with_its_writers()
    {
        await Start();
        var admin = await As("root.admin");

        var created = await Send(admin, HttpMethod.Post, "state/variables",
            new { environment = "development", scope = "global", name = "fx_rate", type = "decimal", value = "5.10", writers = new[] { flowD } });
        var again = await Send(admin, HttpMethod.Post, "state/variables",
            new { environment = "development", scope = "global", name = "fx_rate", type = "decimal", value = "5.20" });
        var otherEnvironment = await Send(admin, HttpMethod.Post, "state/variables",
            new { environment = "development", scope = "global", name = "other", type = "int", writers = new[] { flowP } });
        var flowScope = await Send(admin, HttpMethod.Post, "state/variables", new { environment = "development", scope = "flow", name = "x", type = "int" });
        var badType = await Send(admin, HttpMethod.Post, "state/variables", new { environment = "development", scope = "global", name = "y", type = "money" });
        var badName = await Send(admin, HttpMethod.Post, "state/variables", new { environment = "development", scope = "global", name = "Bad-Name", type = "int" });
        var badValue = await Send(admin, HttpMethod.Post, "state/variables", new { environment = "development", scope = "global", name = "z", type = "int", value = "x" });

        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = (string)created.Body!["id"]!;
        Assert.Equal(("global", null, "5.10", flowD), ((string?)created.Body["scope"], (string?)created.Body["flowId"], (string?)created.Body["value"],
            (string?)created.Body["writers"]!.AsArray().Single()));
        Assert.Equal((HttpStatusCode.Conflict, "resource.name_taken"), (again.Status, Code(again)));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "state.writer_unknown"), (otherEnvironment.Status, Code(otherEnvironment)));
        Assert.All([flowScope, badType, badName], r => Assert.Equal((HttpStatusCode.UnprocessableEntity, "validation.failed"), (r.Status, Code(r))));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "state.value_wrong_type"), (badValue.Status, Code(badValue)));
        var declared = Assert.Single(Audit("state.variable.declare"));
        Assert.Equal((id, development), (declared.Target, declared.Environment));
        Assert.DoesNotContain("5.10", declared.Detail, StringComparison.Ordinal);

        // The writers of a global variable change with a correction, audited with the old and new lists.
        var rewritten = await Send(admin, HttpMethod.Put, $"state/variables/{id}", new { value = "5.30", writers = Array.Empty<string>() }, ifMatch: "\"1\"");
        Assert.Equal(HttpStatusCode.OK, rewritten.Status);
        Assert.Empty(rewritten.Body!["writers"]!.AsArray());
        Assert.Equal("0", Scalar($"SELECT COUNT(*) FROM state_variable_writers WHERE variable_id = '{id}';"));
        var detail = JsonNode.Parse(Assert.Single(Audit("state.variable.correct")).Detail)!;
        Assert.Equal((flowD, 0), ((string?)detail["oldWriters"]!.AsArray().Single(), detail["newWriters"]!.AsArray().Count));

        var cleared = await Send(admin, HttpMethod.Delete, $"state/variables/{id}");
        Assert.Equal(HttpStatusCode.NoContent, cleared.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Get, $"state/variables/{id}")).Status);
        Assert.Equal(id, Assert.Single(Audit("state.variable.clear")).Target);
    }

    [Fact]
    public async Task RF_028_a_caller_without_state_manage_anywhere_is_refused_before_the_declaration_is_judged()
    {
        await Start();
        AddUser("reader", ("reader", development, null), ("reader", production, null));

        var refused = await Send(await As("reader"), HttpMethod.Post, "state/variables", new { scope = "nonsense" });

        Assert.Equal((HttpStatusCode.Forbidden, "permission.denied"), (refused.Status, Code(refused)));
        Assert.Equal("POST /state/variables", (string?)JsonNode.Parse(Assert.Single(Audit("authorization.denied")).Detail)!["operation"]);
    }

    [Fact]
    public async Task CA_017_1_every_state_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start();
        var specified = Operations().Where(o => o.Tags.Contains("State")).ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        var app = WebApplication.CreateSlimBuilder().Build();
        StateRoutes.Map(app.MapGroup(string.Empty), new StateRouteServices(connection, core.Setup.Current, TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}").Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.NotEmpty(specified);
        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), StateRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.All(StateRoutes.Permissions.Values, p => Assert.Contains(p, Permissions.ByRole["administrator"]));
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

    private sealed record Reply(HttpStatusCode Status, JsonObject? Body, HttpResponseMessage Response);

    private sealed class FixedCallers(AdminCaller caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }
}
