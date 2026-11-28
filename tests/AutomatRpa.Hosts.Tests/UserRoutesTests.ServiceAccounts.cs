extern alias CoreHost;

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutomatRpa.Hosts.Tests;

/// <summary>Service accounts and their tokens (RF-017, RF-019, DEC-136): a token does only what its scope says
/// (CA-019.5), one scoped to a flow triggers and reads that flow only (CA-017.4), and a revoked token, or one of a
/// disabled account, is refused at the next request (CA-019.4).</summary>
public sealed partial class UserRoutesTests
{
    [Fact]
    public async Task CA_017_1_every_service_account_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start();
        var specified = Operations().Where(o => o.Tags.Contains("ServiceAccounts")).ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        var app = WebApplication.CreateSlimBuilder().Build();
        ServiceAccountRoutes.Map(app.MapGroup(string.Empty), new ServiceAccountRouteServices(connection, core.Setup.Current, TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}").Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), ServiceAccountRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.All(ServiceAccountRoutes.Permissions.Values, p => Assert.Contains(p, Permissions.ByRole["administrator"]));
    }

    /// <summary>Two published flows in the development folder, each with its active version.</summary>
    private async Task<(string A, string B)> TwoFlows()
    {
        AddUser("flow.dev", ("developer", development, null));
        var dev = await As("flow.dev");
        foreach (var key in new[] { "flow_a", "flow_b" })
        {
            var saved = await Send(dev, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content = Flow(key) });
            Assert.True(saved.Status == HttpStatusCode.Created, saved.Text);
        }

        Sql("UPDATE flows SET active_version_id = (SELECT id FROM flow_versions v WHERE v.flow_id = flows.id ORDER BY version_number DESC LIMIT 1);");
        return (Scalar("SELECT id FROM flows WHERE flow_key = 'flow_a';"), Scalar("SELECT id FROM flows WHERE flow_key = 'flow_b';"));
    }

    private async Task<(string Account, string TokenId, string Value)> Token(object scopes, string account = "erp.sync")
    {
        var admin = await As("root.admin");
        var id = Scalar($"SELECT id FROM service_accounts WHERE name = '{account}';");
        if (id.Length == 0)
        {
            var created = await Send(admin, HttpMethod.Post, "service-accounts", new { name = account, description = "Fake ERP integration" });
            Assert.True(created.Status == HttpStatusCode.Created, created.Text);
            id = (string)created.Body!["id"]!;
        }

        var issued = await Send(admin, HttpMethod.Post, $"service-accounts/{id}/tokens",
            new { name = "main", expiresAt = DateTimeOffset.UtcNow.AddDays(30).ToString("O", System.Globalization.CultureInfo.InvariantCulture), scopes });
        Assert.True(issued.Status == HttpStatusCode.Created, issued.Text);
        return (id, (string)issued.Body!["id"]!, (string)issued.Body["value"]!);
    }

    private async Task<Reply> Bearer(string token, HttpMethod method, string path, object? body = null)
    {
        using var client = NewClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await Send(new Caller(client, string.Empty), method, path, body, csrf: false);
    }

    [Fact]
    public async Task CA_017_4_an_external_system_with_a_token_restricted_to_one_flow_triggers_and_reads_only_that_flow()
    {
        await Start();
        var (flowA, flowB) = await TwoFlows();
        var (account, _, token) = await Token(new object[]
        {
            new { permission = "run.trigger", environment = "development", flowId = flowA },
            new { permission = "history.view", environment = "development", flowId = flowA },
        });

        var run = await Bearer(token, HttpMethod.Post, "runs", new { flow = new { id = flowA }, parameters = new { } });
        Assert.True(run.Status == HttpStatusCode.Created, run.Text);
        var runId = (string)run.Body!["id"]!;
        var read = await Bearer(token, HttpMethod.Get, $"runs/{runId}");
        Assert.True(read.Status == HttpStatusCode.OK, read.Text);
        Assert.Equal(flowA, (string?)read.Body!["flow"]!["id"]);

        // The other flow is out of reach: neither triggered nor read, as if it did not exist.
        Assert.Equal(HttpStatusCode.NotFound, (await Bearer(token, HttpMethod.Post, "runs", new { flow = new { id = flowB }, parameters = new { } })).Status);
        AddUser("ops.b", ("operator", development, null));
        var other = await Send(await As("ops.b"), HttpMethod.Post, "runs", new { flow = new { id = flowB }, parameters = new { } });
        Assert.True(other.Status == HttpStatusCode.Created, other.Text);
        Assert.Equal(HttpStatusCode.NotFound, (await Bearer(token, HttpMethod.Get, $"runs/{(string)other.Body!["id"]!}")).Status);
        // And nothing outside the scope's permissions: no users, no grants, no flow text.
        Assert.Equal(HttpStatusCode.Forbidden, (await Bearer(token, HttpMethod.Get, "users")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Bearer(token, HttpMethod.Get, "service-accounts")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Bearer(token, HttpMethod.Get, "audit/events")).Status);

        // The run names the account, not a person, and its audit record says it is a service account (RF-020).
        Assert.Equal(("erp.sync", string.Empty), (Scalar($"SELECT triggered_by FROM runs WHERE id = '{runId}';"),
            Scalar($"SELECT triggered_by_user_id FROM runs WHERE id = '{runId}';")));
        Assert.Equal(("service_account", "api"), (Scalar($"SELECT actor_kind FROM audit_events WHERE action = 'run.create' AND target_id = '{runId}';"),
            Scalar($"SELECT source FROM audit_events WHERE action = 'run.create' AND target_id = '{runId}';")));
        Assert.Equal(account, Scalar($"SELECT actor_id FROM audit_events WHERE action = 'run.create' AND target_id = '{runId}';"));
        // Its value is in no table and no record.
        Assert.DoesNotContain(token.Split('_')[2], Dump("api_tokens") + Dump("audit_events"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_019_5_a_token_does_only_the_actions_of_its_scope()
    {
        await Start();
        var (flowA, _) = await TwoFlows();
        // Reading only, the whole environment: it lists and reads runs but triggers none.
        var (_, _, reader) = await Token(new object[] { new { permission = "history.view", environment = "development" } });
        var trigger = await Bearer(reader, HttpMethod.Post, "runs", new { flow = new { id = flowA }, parameters = new { } });
        Assert.Equal(HttpStatusCode.Forbidden, trigger.Status);
        Assert.Equal(HttpStatusCode.OK, (await Bearer(reader, HttpMethod.Get, "runs?environment=development")).Status);
        // Not in the other environment.
        var production = await Bearer(reader, HttpMethod.Get, "runs?environment=production");
        Assert.True(production.Status is HttpStatusCode.Forbidden or HttpStatusCode.UnprocessableEntity, production.Text);

        // A scope never gives a permission outside the four of Q-AP.6, nor an environment the administrator does not manage.
        var admin = await As("root.admin");
        var account = Scalar("SELECT id FROM service_accounts WHERE name = 'erp.sync';");
        foreach (var scope in new object[]
        {
            new { permission = "users.manage", environment = "development" },
            new { permission = "run.control", environment = "development" },
            new { permission = "history.view", environment = "staging" },
            new { permission = "run.trigger", environment = "development", flowId = flowA, folderId = folderA },
        })
        {
            var refused = await Send(admin, HttpMethod.Post, $"service-accounts/{account}/tokens",
                new { name = "bad", expiresAt = DateTimeOffset.UtcNow.AddDays(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture), scopes = new[] { scope } });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.Status);
        }

        // An expiry is always set, and within 366 days.
        foreach (var expires in new[] { "2020-01-01T00:00:00Z", DateTimeOffset.UtcNow.AddDays(400).ToString("O", System.Globalization.CultureInfo.InvariantCulture), "tomorrow" })
        {
            var refused = await Send(admin, HttpMethod.Post, $"service-accounts/{account}/tokens",
                new { name = "bad", expiresAt = expires, scopes = new[] { new { permission = "history.view", environment = "development" } } });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.Status);
        }

        // Someone without users.manage creates no account and issues no token, and is recorded.
        AddUser("ops.x", ("operator", development, null));
        var ops = await As("ops.x");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(ops, HttpMethod.Post, "service-accounts", new { name = "rogue" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(ops, HttpMethod.Post, $"service-accounts/{account}/tokens", new { })).Status);
        Assert.Equal(2, Audit("authorization.denied").Count(a => a.Actor == "ops.x"));
    }

    [Fact]
    public async Task CA_019_4_a_revoked_token_and_a_token_of_a_disabled_account_are_refused_immediately()
    {
        await Start();
        var (account, tokenId, token) = await Token(new object[] { new { permission = "history.view", environment = "development" } });
        var admin = await As("root.admin");
        Assert.Equal(HttpStatusCode.OK, (await Bearer(token, HttpMethod.Get, "runs?environment=development")).Status);

        var listed = await Send(admin, HttpMethod.Get, $"service-accounts/{account}/tokens");
        var shown = Assert.Single(listed.Body!["items"]!.AsArray())!;
        Assert.Null(shown["value"]);
        Assert.Equal(token.Split('_')[1], (string?)shown["prefix"]);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, $"service-accounts/{account}/tokens/{tokenId}")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Bearer(token, HttpMethod.Get, "runs?environment=development")).Status);
        var revoke = Assert.Single(Audit("auth.token.revoke"));
        Assert.Equal(("allowed", "root.admin"), (revoke.Result, revoke.Actor));
        Assert.Contains(tokenId, revoke.Detail, StringComparison.Ordinal);

        // A disabled account: every token of it stops at once, and comes back when enabled.
        var (_, _, second) = await Token(new object[] { new { permission = "history.view", environment = "development" } });
        Assert.Equal(HttpStatusCode.OK, (await Bearer(second, HttpMethod.Get, "runs?environment=development")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(admin, HttpMethod.Patch, $"service-accounts/{account}", new { status = "disabled" })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Bearer(second, HttpMethod.Get, "runs?environment=development")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(admin, HttpMethod.Patch, $"service-accounts/{account}", new { status = "active" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Bearer(second, HttpMethod.Get, "runs?environment=development")).Status);

        // Removing the account removes its tokens.
        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, $"service-accounts/{account}")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Bearer(second, HttpMethod.Get, "runs?environment=development")).Status);
        Assert.Equal("0", Scalar("SELECT count(*) FROM api_tokens WHERE owner_service_account_id IS NOT NULL;"));
        Assert.Equal(["service_account.create", "service_account.token_create", "service_account.token_create", "service_account.update", "service_account.update",
            "service_account.delete"], Audit("service_account.").Select(a => a.Action));
        // A forged token of the right shape is refused like an unknown one.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Bearer("arp_0123456789abcdef_" + new string('A', 43), HttpMethod.Get, "runs")).Status);
    }
}
