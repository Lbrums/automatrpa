extern alias CliHost;
extern alias CoreHost;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using AdminCommands = CliHost::AutomatRpa.Cli.AdminCommands;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The audit trail for the Auditor (RF-020, DEC-135; API specification, section 4.9): read and exported
/// only with audit.read, per environment, the installation's records only with it everywhere; the export audited;
/// every refusal recorded (CA-020.4); no route that changes or removes a record (CA-020.2); retention set only
/// through the local CLI.</summary>
public sealed partial class UserRoutesTests
{
    [Fact]
    public async Task CA_017_1_every_audit_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start();
        var specified = Operations().Where(o => o.Tags.Contains("Audit")).ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        var app = WebApplication.CreateSlimBuilder().Build();
        AuditRoutes.Map(app.MapGroup(string.Empty), new AuditRouteServices(connection, core.Setup.Current, TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}").Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), AuditRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
        // CA-020.2: the trail has reads only.
        Assert.All(mapped, m => Assert.StartsWith("GET ", m, StringComparison.Ordinal));
        Assert.All(AuditRoutes.Permissions.Values, p => Assert.Contains(p, Permissions.ByRole["auditor"]));
    }

    [Fact]
    public async Task CA_020_2_no_write_reaches_the_audit_trail_through_the_api()
    {
        await Start();
        var admin = await As("root.admin");
        var before = Scalar("SELECT count(*) FROM audit_events WHERE action NOT LIKE 'authorization.%';");

        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
        {
            foreach (var path in new[] { "audit/events", "audit/events/1", "audit/events/export" })
            {
                var reply = await Send(admin, method, path, new { result = "allowed" });
                Assert.True(reply.Status is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound, $"{method} {path}: {reply.Status}");
            }
        }

        Assert.Equal(before, Scalar("SELECT count(*) FROM audit_events WHERE action NOT LIKE 'authorization.%';"));
    }

    [Fact]
    public async Task CA_020_4_a_caller_without_audit_read_is_refused_and_the_refusal_is_recorded()
    {
        await Start();
        AddUser("dev.one", ("developer", development, null), ("administrator", production, null));
        var dev = await As("dev.one");

        var list = await Send(dev, HttpMethod.Get, "audit/events");
        var export = await Send(dev, HttpMethod.Get, "audit/events/export");

        Assert.Equal((HttpStatusCode.Forbidden, "permission.denied"), (list.Status, (string?)list.Body!["code"]));
        Assert.Equal(HttpStatusCode.Forbidden, export.Status);
        var denied = Audit("authorization.denied").Where(a => a.Actor == "dev.one").ToList();
        Assert.Equal(["audit.list", "audit.export"], denied.Select(d => (string)JsonNode.Parse(d.Detail)!["operation"]!));
        Assert.All(denied, d => Assert.Equal("denied", d.Result));
        Assert.Empty(Audit("audit.export"));
    }

    [Fact]
    public async Task RF_020_the_auditor_reads_only_the_environments_where_it_holds_audit_read_with_origin_address_and_hash()
    {
        await Start();
        AddUser("aud.dev", ("auditor", development, null));
        AddUser("aud.all", ("auditor", development, null), ("auditor", production, null));
        var admin = await As("root.admin");
        // A record in each environment, through the API: a grant made in each.
        var target = AddUser("granted");
        Assert.Equal(HttpStatusCode.Created, (await Send(admin, HttpMethod.Post, "role-grants", new { userId = target, role = "reader", environment = "development" })).Status);
        Assert.Equal(HttpStatusCode.Created, (await Send(admin, HttpMethod.Post, "role-grants", new { userId = target, role = "reader", environment = "production" })).Status);
        var partial = await As("aud.dev");
        var auditor = await As("aud.all");

        var mine = await Send(partial, HttpMethod.Get, "audit/events?limit=200");
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Text);
        var environments = mine.Body!["items"]!.AsArray().Select(i => (string?)i!["environment"]).ToHashSet();
        Assert.Equal(["development"], environments);
        // Neither the other environment nor the installation's records (the logins) for an auditor of one.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(partial, HttpMethod.Get, "audit/events?environment=production")).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(partial, HttpMethod.Get, "audit/events?environment=none")).Status);

        var everything = await Send(auditor, HttpMethod.Get, "audit/events?limit=200");
        var items = everything.Body!["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
        Assert.Contains(items, i => (string?)i["environment"] == "production");
        var login = items.First(i => (string?)i["action"] == "auth.login");
        Assert.Null(login["environment"]);
        // The browser's session is the interface, with the client's address, and every record carries its hash.
        Assert.Equal(("ui", "127.0.0.1"), ((string?)login["source"], (string?)login["sourceAddress"]));
        Assert.All(items, i => Assert.Matches("^[0-9a-f]{64}$", (string)i["hash"]!));
        Assert.True((long)items[0]["id"]! > (long)items[^1]["id"]!);

        var logins = await Send(auditor, HttpMethod.Get, "audit/events?environment=none&action=auth.");
        Assert.All(logins.Body!["items"]!.AsArray(), i => Assert.StartsWith("auth.", (string)i!["action"]!, StringComparison.Ordinal));
        var grants = await Send(auditor, HttpMethod.Get, "audit/events?environment=production&action=role_grant.");
        Assert.NotEmpty(grants.Body!["items"]!.AsArray());
        Assert.All(grants.Body!["items"]!.AsArray(), i => Assert.Equal("production", (string?)i!["environment"]));

        // Pages: the cursor goes on where the page ended, and a forged one is refused.
        var first = await Send(auditor, HttpMethod.Get, "audit/events?limit=2");
        var cursor = (string)first.Body!["page"]!["nextCursor"]!;
        var second = await Send(auditor, HttpMethod.Get, $"audit/events?limit=2&cursor={cursor}");
        Assert.True((long)second.Body!["items"]![0]!["id"]! < (long)first.Body!["items"]![1]!["id"]!);
        foreach (var bad in new[] { "limit=0", "limit=201", "cursor=bm9wZQ", "result=maybe", "from=2026-01-01", "environment=staging", "actor=" + new string('x', 201) })
        {
            Assert.True((await Send(auditor, HttpMethod.Get, "audit/events?" + bad)).Status == HttpStatusCode.UnprocessableEntity, bad);
        }
    }

    [Fact]
    public async Task RF_020_an_export_streams_every_matching_record_oldest_first_with_its_hashes_and_is_itself_audited()
    {
        await Start();
        AddUser("aud.all", ("auditor", development, null), ("auditor", production, null));
        var auditor = await As("aud.all");

        var reply = await Send(auditor, HttpMethod.Get, "audit/events/export?action=auth.&from=2020-01-01T00:00:00Z");

        Assert.Equal(HttpStatusCode.OK, reply.Status);
        Assert.Equal("application/x-ndjson", reply.Response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("attachment", reply.Response.Content.Headers.ContentDisposition!.ToString(), StringComparison.Ordinal);
        var lines = reply.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        Assert.True(lines.Count >= 2, reply.Text);
        Assert.All(lines, l => Assert.StartsWith("auth.", (string)l["action"]!, StringComparison.Ordinal));
        Assert.Equal(lines.Select(l => (long)l["id"]!).Order(), lines.Select(l => (long)l["id"]!));
        Assert.All(lines.Skip(1), l => Assert.NotNull(l["previousHash"]));

        var record = Assert.Single(Audit("audit.export"));
        Assert.Equal(("allowed", "aud.all"), (record.Result, record.Actor));
        var filter = JsonNode.Parse(record.Detail)!["filter"]!;
        Assert.Equal(("auth.", "2020-01-01T00:00:00Z"), ((string?)filter["action"], (string?)filter["from"]));
    }

    [Fact]
    public async Task RF_020_retention_is_set_only_through_the_local_cli_at_thirty_days_or_more_and_is_audited()
    {
        await Start();

        var shown = Local("audit", "retention");
        Assert.True(shown.Code == Cli.Ok, shown.Err);
        Assert.Null(core!.Setup.AuditRetention());

        Assert.Equal(AdminCommands.Failed, Local("audit", "retention", "--days", "29").Code);
        Assert.NotEqual(Cli.Ok, Local("audit", "retention", "--days", "many").Code);
        Assert.Null(core.Setup.AuditRetention());

        var set = Local("audit", "retention", "--days", "400");
        Assert.True(set.Code == Cli.Ok, set.Err);
        Assert.Equal(400, core.Setup.AuditRetention());
        Assert.Contains("400", Local("audit", "retention").Out, StringComparison.Ordinal);

        var keep = Local("audit", "retention", "--keep-all");
        Assert.True(keep.Code == Cli.Ok, keep.Err);
        Assert.Null(core.Setup.AuditRetention());

        var records = Audit("audit.retention_set");
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Equal(("allowed", "FAKE\\admin"), (r.Result, r.Actor)));
        Assert.Contains("400", records[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_020_3_no_audit_record_holds_a_secret_value_after_the_actions_that_handle_one()
    {
        await Start();
        var admin = await As("root.admin");
        const string wrongPassword = "fake-Wrong-pass-0009";

        // A secret created and replaced, a failed login, a password change and a service account token.
        var created = await Send(admin, HttpMethod.Post, "secrets", new
        {
            environment = "production",
            name = "scan.login",
            type = "username_password",
            value = new { username = "fake.user", password = FakeSecretValue },
        });
        Assert.True(created.Status == HttpStatusCode.Created, created.Text);
        Assert.Equal(HttpStatusCode.OK, (await Put(admin, $"secrets/{(string)created.Body!["id"]!}/value", new { username = "fake.user", password = FakeSecretValue + "-2" }, "\"1\"")).Status);
        using (var client = NewClient())
        {
            var failed = await client.PostAsJsonAsync("session", new { username = "root.admin", password = wrongPassword }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        }

        Sql("INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES (@id, 'scan.user', 'Scan', 'local', @hash, 0);",
            ("@id", Guid.CreateVersion7().ToString()), ("@hash", PasswordHasher.Hash(Password)));
        var person = await Login("scan.user");
        Assert.Equal(HttpStatusCode.NoContent, (await Send(person, HttpMethod.Post, "session/password", new { currentPassword = Password, newPassword = NewPassword })).Status);
        var (_, _, token) = await Token(new object[] { new { permission = "history.view", environment = "production" } });
        Assert.Contains(Audit("auth."), a => a.Result == "denied");
        Assert.Contains(Audit("secret."), a => a.Action == "secret.replace");

        var secrets = new[] { FakeSecretValue, Password, NewPassword, wrongPassword, token, token.Split('_', 3)[2], admin.Csrf };
        Assert.Empty(AuditSecretScan.Findings(core!.DatabasePath, secrets));

        // The scan finds what it looks for, in a copy of the trail with a planted record: a token, a secret given by
        // the test or a credential's shape.
        var copy = Directory.CreateTempSubdirectory("arp-scan-").FullName;
        try
        {
            var path = Path.Combine(copy, "platform.db");
            using (var source = PlatformDatabase.Open(core.DatabasePath))
            using (var target = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                target.Open();
                source.BackupDatabase(target);
                using var insert = target.CreateCommand();
                insert.CommandText = "INSERT INTO audit_events (at, actor_kind, actor_label, action, source, result, detail) VALUES (1, 'system', 'core', 'test.planted', 'system', 'allowed', @detail);";
                insert.Parameters.AddWithValue("@detail", new JsonObject { ["value"] = token, ["note"] = FakeSecretValue }.ToJsonString());
                insert.ExecuteNonQuery();
            }

            var planted = AuditSecretScan.Findings(path, secrets);
            Assert.Contains(planted, f => f.Contains("a secret value given by the test", StringComparison.Ordinal));
            Assert.Contains(AuditSecretScan.Findings(path, []), f => f.EndsWith("an API token", StringComparison.Ordinal));
            Assert.Contains(AuditSecretScan.Findings(path, []), f => f.EndsWith("a secret of the tests", StringComparison.Ordinal));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(copy, recursive: true);
        }

        Assert.Contains(AuditSecretScan.Check(1, "{\"code\":\"7K3M-9QRT-ABCD-EFGH-JKMN-PQRS-TVWX-YZ01\"}", []), f => f.EndsWith("an agent enrollment code", StringComparison.Ordinal));
        var cookie = Convert.ToBase64String([.. Enumerable.Range(0, 32).Select(i => (byte)(i * 37))]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Contains(AuditSecretScan.Check(1, "{\"cookie\":\"" + cookie + "\"}", []), f => f.EndsWith("a session or token secret", StringComparison.Ordinal));
        Assert.Contains(AuditSecretScan.Check(1, "-----BEGIN PRIVATE KEY-----", []), f => f.EndsWith("a PEM key or certificate", StringComparison.Ordinal));
        Assert.Contains(AuditSecretScan.Check(1, PasswordHasher.Algorithm + "$600000$x", []), f => f.EndsWith("a password hash", StringComparison.Ordinal));
        // A digest, an id or a hash is not a secret's shape.
        Assert.Empty(AuditSecretScan.Check(1, $"{{\"digest\":\"sha256:{new string('a', 64)}\",\"id\":\"{Guid.CreateVersion7()}\"}}", []));
    }
}
