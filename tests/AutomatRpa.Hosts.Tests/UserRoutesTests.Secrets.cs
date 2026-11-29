extern alias CoreHost;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow.Catalog;
using CoreHost::AutomatRpa.Core.Host;
using CoreHost::AutomatRpa.Core.Host.Admin;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The routes the specification lists that M7 serves: the secrets of an environment (RF-011,
/// CA-011.1, CA-011.6), the change of one's own password (RF-019) and the activation of a saved version in
/// development (RF-027), with the refusal before the route of a caller that holds the permission nowhere
/// (DEC-138).</summary>
public sealed partial class UserRoutesTests
{
    private const string FakeSecretValue = "fake-secret-value-never-shown-0001";

    [Fact]
    public async Task CA_017_1_every_secret_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start();
        var specified = Operations().Where(o => o.Tags.Contains("Secrets")).ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        var app = WebApplication.CreateSlimBuilder().Build();
        SecretRoutes.Map(app.MapGroup(string.Empty), new SecretRouteServices(connection, core.Setup.Current, () => null, TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}").Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), SecretRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task CA_011_1_a_secret_is_created_listed_and_replaced_through_the_api_and_no_answer_or_record_holds_its_value()
    {
        await Start();
        var admin = await As("root.admin");

        var created = await Send(admin, HttpMethod.Post, "secrets", new
        {
            environment = "production",
            name = "erp.login",
            type = "username_password",
            description = "Fake ERP account",
            value = new { username = "fake.user", password = FakeSecretValue },
        });
        Assert.True(created.Status == HttpStatusCode.Created, created.Text);
        var id = (string)created.Body!["id"]!;
        Assert.Equal(("erp.login", "username_password", 1, "production", "Fake ERP account"),
            ((string?)created.Body["name"], (string?)created.Body["type"], (int)created.Body["revision"]!, (string?)created.Body["environment"], (string?)created.Body["description"]));
        Assert.Equal("\"1\"", created.Response.Headers.ETag?.Tag);
        Assert.Equal($"/api/v1/secrets/{id}", created.Response.Headers.Location?.OriginalString);

        var list = await Send(admin, HttpMethod.Get, "secrets?environment=production");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Equal(id, (string?)list.Body!["items"]![0]!["id"]);
        Assert.Empty((await Send(admin, HttpMethod.Get, "secrets?environment=development")).Body!["items"]!.AsArray());

        // CA-011.6: If-Match is required and must be the revision.
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await Send(admin, HttpMethod.Put, $"secrets/{id}/value", new { username = "fake.user", password = "fake-2" })).Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Put(admin, $"secrets/{id}/value", new { username = "fake.user", password = "fake-2" }, "\"7\"")).Status);
        var replaced = await Put(admin, $"secrets/{id}/value", new { username = "fake.user", password = FakeSecretValue + "-2" }, "\"1\"");
        Assert.True(replaced.Status == HttpStatusCode.OK, replaced.Text);
        Assert.Equal(2, (int)replaced.Body!["revision"]!);
        Assert.NotNull(replaced.Body["replacedAt"]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Put(admin, $"secrets/{id}/value", new { token = "fake" }, "\"2\"")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Put(admin, $"secrets/{Guid.CreateVersion7()}/value", new { token = "fake" }, "\"1\"")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Put(admin, "secrets/not-an-id/value", new { token = "fake" }, "\"1\"")).Status);

        // The value is in no answer, no audit record and no table of the platform database (CA-011.1).
        foreach (var text in new[] { created.Text, list.Text, replaced.Text, Dump("audit_events"), Dump("secrets") })
        {
            Assert.DoesNotContain(FakeSecretValue, text, StringComparison.Ordinal);
        }

        Assert.Equal(["allowed", "allowed"], Audit("secret.").Select(a => a.Result));
        Assert.Equal(["secret.create", "secret.replace"], Audit("secret.").Select(a => a.Action));
    }

    [Fact]
    public async Task RF_011_the_secret_routes_validate_their_input_and_refuse_without_the_permission()
    {
        await Start();
        var admin = await As("root.admin");
        AddUser("dev.reader", ("developer", development, null), ("developer", production, null));
        AddUser("plain.reader", ("reader", production, null));
        var created = await Send(admin, HttpMethod.Post, "secrets", new { environment = "development", name = "api.token", type = "token", value = new { token = "fake-token" } });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = (string)created.Body!["id"]!;

        var cases = new (object Body, HttpStatusCode Status)[]
        {
            (new { environment = "development", name = "api.token", type = "token", value = new { token = "fake" } }, HttpStatusCode.Conflict),
            (new { environment = "development", name = "Bad Name", type = "token", value = new { token = "fake" } }, HttpStatusCode.UnprocessableEntity),
            (new { environment = "development", name = "other", type = "unknown", value = new { token = "fake" } }, HttpStatusCode.UnprocessableEntity),
            (new { environment = "development", name = "other", type = "token" }, HttpStatusCode.UnprocessableEntity),
            (new { environment = "development", name = "other", type = "token", value = new { token = "fake", extra = "x" } }, HttpStatusCode.UnprocessableEntity),
            (new { environment = "development", name = "other", type = "token", description = new string('d', 501), value = new { token = "fake" } }, HttpStatusCode.UnprocessableEntity),
            (new { environment = "nowhere", name = "other", type = "token", value = new { token = "fake" } }, HttpStatusCode.UnprocessableEntity),
            (new { name = "other", type = "token", value = new { token = "fake" } }, HttpStatusCode.UnprocessableEntity),
            ("[1]", HttpStatusCode.BadRequest),
            ("{\"name\": ", HttpStatusCode.BadRequest),
            ("{\"name\": \"x\"} trailing", HttpStatusCode.BadRequest),
            ("{\"environment\":\"development\",\"name\":\"big\",\"type\":\"generic\",\"value\":{\"value\":\"" + new string('v', SecretRoutes.MaxBody) + "\"}}",
                HttpStatusCode.RequestEntityTooLarge),
        };
        foreach (var (body, status) in cases)
        {
            var reply = await Send(admin, HttpMethod.Post, "secrets", body);
            Assert.True(reply.Status == status, $"{body}: {reply.Status} {reply.Text}");
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Get, "secrets?environment=development&limit=0")).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Get, "secrets")).Status);
        await Send(admin, HttpMethod.Post, "secrets", new { environment = "development", name = "b.token", type = "token", value = new { token = "fake" } });
        var first = await Send(admin, HttpMethod.Get, "secrets?environment=development&limit=1");
        Assert.Equal("api.token", (string?)first.Body!["items"]![0]!["name"]);
        var cursor = (string)first.Body["page"]!["nextCursor"]!;
        var second = await Send(admin, HttpMethod.Get, $"secrets?environment=development&limit=1&cursor={cursor}");
        Assert.Equal("b.token", (string?)second.Body!["items"]![0]!["name"]);
        Assert.Null(second.Body["page"]!["nextCursor"]);

        // A developer reads the metadata but writes nothing; a reader holds neither permission anywhere, so its
        // creation is refused before the body is judged (DEC-138).
        var developer = await As("dev.reader");
        Assert.Equal(HttpStatusCode.OK, (await Send(developer, HttpMethod.Get, "secrets?environment=development")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(developer, HttpMethod.Post, "secrets", new { environment = "development", name = "x", type = "token", value = new { token = "fake" } })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(developer, $"secrets/{id}/value", new { token = "fake" }, "\"1\"")).Status);
        var reader = await As("plain.reader");
        var refused = await Send(reader, HttpMethod.Get, "secrets?environment=production");
        Assert.Equal((HttpStatusCode.Forbidden, "permission.denied"), (refused.Status, (string?)refused.Body!["code"]));
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(reader, HttpMethod.Post, "secrets", "not even JSON")).Status);
        // An Administrator of development only reaches the routes, which refuse the production secrets.
        var prodSecret = await Send(admin, HttpMethod.Post, "secrets", new { environment = "production", name = "prod.token", type = "token", value = new { token = "fake" } });
        AddUser("dev.admin", ("administrator", development, null), ("reader", production, null));
        var devAdmin = await As("dev.admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(devAdmin, HttpMethod.Get, "secrets?environment=production")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(devAdmin, HttpMethod.Post, "secrets", new { environment = "production", name = "x", type = "token", value = new { token = "fake" } })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(devAdmin, $"secrets/{(string)prodSecret.Body!["id"]!}/value", new { token = "fake" }, "\"1\"")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(developer, $"secrets/{(string)prodSecret.Body["id"]!}/value", new { token = "fake" }, "\"1\"")).Status);
        var operations = Audit("authorization.denied").Select(a => (string?)JsonNode.Parse(a.Detail)!["operation"]).ToList();
        Assert.Equal(["POST /secrets", "secret.replace", "secret.list", "POST /secrets", "secret.list", "secret.create", "secret.replace", "secret.replace"], operations);
    }

    [Fact]
    public async Task CA_011_3_the_flows_that_may_receive_a_secret_are_set_through_the_api_and_audited()
    {
        await Start();
        var admin = await As("root.admin");
        Sql($"""
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('{ProdFlowA}', '{production}', '{folderP}', 'prod_a', 'tester', 0);
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('{ProdFlowB}', '{production}', '{folderP}', 'prod_b', 'tester', 0);
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('{DevFlow}', '{development}', '{folderA}', 'dev_a', 'tester', 0);
            """);
        var created = await Send(admin, HttpMethod.Post, "secrets", new { environment = "production", name = "erp.api", type = "token", value = new { token = FakeSecretValue } });
        var id = (string)created.Body!["id"]!;

        var set = await Send(admin, HttpMethod.Put, $"secrets/{id}/flows", new { flows = new[] { ProdFlowB, ProdFlowA, ProdFlowA } });
        Assert.True(set.Status == HttpStatusCode.OK, set.Text);
        Assert.Equal([ProdFlowA, ProdFlowB], set.Body!["flows"]!.AsArray().Select(f => (string?)f));
        Assert.Equal(id, (string?)set.Body["secretId"]);
        var narrowed = await Send(admin, HttpMethod.Put, $"secrets/{id}/flows", new { flows = new[] { ProdFlowB } });
        Assert.Equal([ProdFlowB], narrowed.Body!["flows"]!.AsArray().Select(f => (string?)f));
        Assert.Equal(ProdFlowB, Scalar($"SELECT group_concat(flow_id) FROM secret_flows WHERE secret_id = '{id}';"));
        Assert.Equal(["secret.authorize_flow", "secret.authorize_flow", "secret.unauthorize_flow"],
            Audit("secret.").Where(a => a.Action.Contains("_flow", StringComparison.Ordinal)).Select(a => a.Action));

        // Only flows of the secret's environment, by id, in a list; no wildcard (DEC-138).
        foreach (var body in new object[] { new { flows = new[] { DevFlow } }, new { flows = new[] { "*" } }, new { flows = new[] { Guid.CreateVersion7().ToString() } }, new { flows = "all" }, new { other = 1 },
            new { flows = new object[] { 7 } }, new { flows = Enumerable.Repeat(ProdFlowA, SecretRoutes.MaxFlows + 1).ToArray() } })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Put, $"secrets/{id}/flows", body)).Status);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(admin, HttpMethod.Put, $"secrets/{id}/flows", "[]")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(admin, HttpMethod.Put, $"secrets/{id}/flows", "{\"flows\": ")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Put, $"secrets/{Guid.CreateVersion7()}/flows", new { flows = Array.Empty<string>() })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Put, "secrets/not-an-id/flows", new { flows = Array.Empty<string>() })).Status);
        Assert.Equal(ProdFlowB, Scalar($"SELECT group_concat(flow_id) FROM secret_flows WHERE secret_id = '{id}';"));

        // A developer and an operator do not write secrets; outside its environments a secret is not found.
        AddUser("prod.dev", ("developer", production, null));
        var refused = await Send(await As("prod.dev"), HttpMethod.Put, $"secrets/{id}/flows", new { flows = new[] { ProdFlowA } });
        Assert.Equal((HttpStatusCode.Forbidden, "permission.denied"), (refused.Status, (string?)refused.Body!["code"]));
        AddUser("dev.only", ("administrator", development, null));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(await As("dev.only"), HttpMethod.Put, $"secrets/{id}/flows", new { flows = new[] { ProdFlowA } })).Status);

        // An empty list takes every flow off.
        Assert.Empty((await Send(admin, HttpMethod.Put, $"secrets/{id}/flows", new { flows = Array.Empty<string>() })).Body!["flows"]!.AsArray());
        Assert.Equal("0", Scalar($"SELECT count(*) FROM secret_flows WHERE secret_id = '{id}';"));
        Assert.DoesNotContain(FakeSecretValue, Dump("audit_events"), StringComparison.Ordinal);
    }

    private const string ProdFlowA = "0190c0de-0000-7000-8000-00000000000a";
    private const string ProdFlowB = "0190c0de-0000-7000-8000-00000000000b";
    private const string DevFlow = "0190c0de-0000-7000-8000-00000000000d";

    [Fact]
    public async Task RF_019_a_local_user_changes_its_own_password_and_every_session_ends()
    {
        await Start();
        AddUser("changing.user", ("reader", production, null));
        var person = await As("changing.user");
        var other = await Login("changing.user");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(person, HttpMethod.Post, "session/password", new { currentPassword = Password })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(person, HttpMethod.Post, "session/password", "[]")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(person, HttpMethod.Post, "session/password", new { currentPassword = "wrong", newPassword = NewPassword })).Status);
        var weak = await Send(person, HttpMethod.Post, "session/password", new { currentPassword = Password, newPassword = "short" });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "auth.password_policy"), (weak.Status, (string?)weak.Body!["code"]));

        Assert.Equal(HttpStatusCode.NoContent, (await Send(person, HttpMethod.Post, "session/password", new { currentPassword = Password, newPassword = NewPassword })).Status);
        // Every session of the user ended, this one too; the new password logs in.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(person, HttpMethod.Get, "session")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(other, HttpMethod.Get, "session")).Status);
        var again = await Login("changing.user", NewPassword);
        Assert.Equal(HttpStatusCode.OK, (await Send(again, HttpMethod.Get, "session")).Status);
        Assert.DoesNotContain(NewPassword, Dump("audit_events"), StringComparison.Ordinal);
        Assert.Single(Audit("auth.password.change"));

        // A service account has no password here.
        var (_, _, token) = await Token(new object[] { new { permission = "history.view", environment = "production" } });
        using var client = NewClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var service = await Send(new Caller(client, string.Empty), HttpMethod.Post, "session/password", new { currentPassword = "x", newPassword = NewPassword }, csrf: false);
        Assert.Equal((HttpStatusCode.Forbidden, "auth.local_user_required"), (service.Status, (string?)service.Body!["code"]));
    }

    [Fact]
    public async Task RF_027_a_saved_version_is_activated_in_development_with_if_match_and_audited()
    {
        await Start();
        AddUser("dev.activator", ("developer", development, null), ("reader", production, null));
        var developer = await As("dev.activator");
        var flow = await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content = Flow("activated_flow") });
        Assert.True(flow.Status == HttpStatusCode.Created, flow.Text);
        var flowId = (string)flow.Body!["id"]!;
        var first = (string)flow.Body["activeVersion"]!["id"]!;
        var saved = await Send(developer, HttpMethod.Post, $"flows/{flowId}/versions", new { content = Flow("activated_flow").Replace("x.example", "y.example", StringComparison.Ordinal) });
        Assert.Equal(HttpStatusCode.Created, saved.Status);
        var etag = (await Send(developer, HttpMethod.Get, $"flows/{flowId}")).Response.Headers.ETag!.Tag;

        Assert.Equal(HttpStatusCode.PreconditionRequired, (await Send(developer, HttpMethod.Put, $"flows/{flowId}/active-version", new { versionId = first })).Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Put(developer, $"flows/{flowId}/active-version", new { versionId = first }, "\"99\"")).Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Put(developer, $"flows/{flowId}/active-version", new { versionId = first }, "\"x\"")).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Put(developer, $"flows/{flowId}/active-version", new { versionId = "nope" }, etag)).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Put(developer, $"flows/{flowId}/active-version", new { versionId = Guid.CreateVersion7().ToString() }, etag)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(developer, $"flows/{flowId}/active-version", "[]", etag)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Put(developer, $"flows/{Guid.CreateVersion7()}/active-version", new { versionId = first }, etag)).Status);

        var activated = await Put(developer, $"flows/{flowId}/active-version", new { versionId = first }, etag);
        Assert.True(activated.Status == HttpStatusCode.OK, activated.Text);
        Assert.Equal(first, (string?)activated.Body!["activeVersion"]!["id"]);
        // The same version again changes nothing and records nothing more.
        var unchanged = await Put(developer, $"flows/{flowId}/active-version", new { versionId = first }, activated.Response.Headers.ETag!.Tag);
        Assert.Equal((HttpStatusCode.OK, activated.Response.Headers.ETag.Tag), (unchanged.Status, unchanged.Response.Headers.ETag!.Tag));
        var record = Assert.Single(Audit("flow.version.activate"));
        Assert.Equal(("allowed", "dev.activator"), (record.Result, record.Actor));
        Assert.Equal("revert", Scalar($"SELECT reason FROM flow_activations WHERE flow_id = '{flowId}' ORDER BY activated_at DESC, rowid DESC LIMIT 1;"));

        // The Operator holds no ide.use anywhere: refused before the route (DEC-138).
        AddUser("ops.only", ("operator", development, null));
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(await As("ops.only"), $"flows/{flowId}/active-version", new { versionId = first }, etag)).Status);
        // A developer with ide.use only in another folder sees the flow but may not change it.
        Sql($"INSERT INTO folders (id, environment_id, name, created_at) VALUES ('{Guid.CreateVersion7()}', '{development}', 'other', 0);");
        AddUser("dev.elsewhere", ("developer", development, Scalar("SELECT id FROM folders WHERE name = 'other';")), ("reader", development, null));
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(await As("dev.elsewhere"), $"flows/{flowId}/active-version", new { versionId = first }, etag)).Status);
    }

    [Fact]
    public async Task RF_027_outside_development_a_version_is_not_activated_by_hand()
    {
        await Start();
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        Sql($"""
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('prod-flow', '{production}', '{folderP}', 'prod_flow', 'tester', 0);
            INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at)
            VALUES ('prod-version', 'prod-flow', 1, 'x', 'h', 'automatrpa/flow/v1', 'api', 'tester', 0);
            """);
        var publisher = new FlowPublisher(connection, new InMemoryStepTypeCatalog([]), TimeProvider.System, new EnvironmentKinds(connection));
        Assert.Throws<InvalidOperationException>(() => publisher.Activate("prod-flow", "prod-version", 1, "tester"));
        using var transaction = PlatformDatabase.BeginShared(connection);
        Assert.Equal(FlowActivation.NotDevelopment, publisher.Activate("prod-flow", "prod-version", 1, "tester"));
        Assert.Equal(FlowActivation.NotFound, publisher.Activate("no-flow", "prod-version", 1, "tester"));
    }

    [Fact]
    public async Task CA_019_6_the_first_administrator_is_created_only_by_the_local_setup_never_through_the_api_or_the_interface()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport of the administration channel");
        // Before the setup the public API does not run at all, so neither it nor the interface it serves has a route.
        var fresh = Path.Combine(directory, "fresh");
        await using (var waiting = await CoreRuntime.StartAsync(new CoreOptions(fresh, "1.2.3-test")
        {
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = Path.Combine(fresh, "admin.sock"),
            AdminCallers = new FixedCallers(new AdminCaller("FAKE\\admin", "S-1-5-21-1-2-3-500", "interactive", 77, 1, true, true, false, false)),
        }, cancellation: TestContext.Current.CancellationToken))
        {
            Assert.Null(waiting.ApiAddress);
        }

        await Start();
        // After it, no route answers without a credential, and the document names no setup operation.
        using var anonymous = NewClient();
        foreach (var path in new[] { "users", "role-grants", "installation" })
        {
            var reply = await anonymous.PostAsync(path, new StringContent("{\"username\":\"evil.admin\",\"password\":\"fake-Evil-pass-0001\"}", Encoding.UTF8, "application/json"),
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, reply.StatusCode);
        }

        Assert.DoesNotContain(Operations(), o => o.Path.Contains("setup", StringComparison.Ordinal) || o.Path.Contains("first", StringComparison.Ordinal));
        // The first administrator came from the local CLI over the administration channel, and nobody else holds the role.
        Assert.Equal("cli", Scalar("SELECT source FROM audit_events WHERE action = 'user.create_first_administrator';"));
        Assert.Equal("root.admin", Scalar("SELECT group_concat(DISTINCT u.username) FROM role_grants g JOIN users u ON u.id = g.user_id WHERE g.role = 'administrator';"));
        Assert.Equal("0", Scalar("SELECT COUNT(*) FROM users WHERE username = 'evil.admin';"));
    }

    private static async Task<Reply> Put(Caller caller, string path, object body, string ifMatch)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = body is string text ? new StringContent(text, Encoding.UTF8, "application/json") : System.Net.Http.Json.JsonContent.Create(body),
        };
        request.Headers.Add(PublicApi.CsrfHeader, caller.Csrf);
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        var response = await caller.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var answer = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, answer.TrimStart().StartsWith('{') ? JsonNode.Parse(answer)!.AsObject() : null, answer, response);
    }
}
