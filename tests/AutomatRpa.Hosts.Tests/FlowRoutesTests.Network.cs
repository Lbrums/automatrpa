extern alias CoreHost;

using System.Net;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host.Api;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The allowed network destinations of an environment (RF-029, CA-029.3, DEC-141; API specification,
/// section 4.9), on the same installation as the flow routes.</summary>
public sealed partial class FlowRoutesTests
{
    [Fact]
    public async Task CA_029_3_changing_the_allowed_destinations_needs_the_administrator_and_is_audited()
    {
        await Start();
        var admin = await As("administrator");
        var list = new { items = new object[] { new { host = "ERP.fake-corp.example.", port = 443, description = "ERP of the test environment" }, new { host = "10.0.0.5", port = 1433 } } };
        foreach (var role in LocalUsers.Roles.Where(r => r != "administrator"))
        {
            var caller = await As(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Get, "network-allowlist?environment=production")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Put, "network-allowlist?environment=production", list)).Status);
        }

        Assert.Empty(Audit("network."));
        Assert.True(Audit("authorization.denied").Count >= 10);

        // Nothing is allowed until the administrator says so: the empty list has a digest of its own.
        var empty = await Send(admin, HttpMethod.Get, "network-allowlist?environment=production");
        Assert.Equal(HttpStatusCode.OK, empty.Status);
        Assert.Empty(empty.Body!["items"]!.AsArray());
        Assert.Equal(NetworkAllowlistDigest.Of(Array.Empty<AllowedDestination>()), (string?)empty.Body["digest"]);
        Assert.Equal($"\"{(string?)empty.Body["digest"]}\"", empty.Response.Headers.ETag?.Tag);

        var stored = await Send(admin, HttpMethod.Put, "network-allowlist?environment=production", list, ifMatch: empty.Response.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, stored.Status);
        Assert.Equal(["10.0.0.5:1433", "erp.fake-corp.example:443"], stored.Body!["items"]!.AsArray().Select(i => $"{(string?)i!["host"]}:{(int)i["port"]!}"));
        Assert.Equal("ERP of the test environment", (string?)stored.Body["items"]![1]!["description"]);
        var digest = (string)stored.Body["digest"]!;
        Assert.Equal(NetworkAllowlistDigest.Of([("10.0.0.5", 1433), ("erp.fake-corp.example", 443)]), digest);

        // A stale version is refused and changes nothing; the list is of its environment.
        Assert.Equal(HttpStatusCode.PreconditionFailed,
            (await Send(admin, HttpMethod.Put, "network-allowlist?environment=production", new { items = Array.Empty<object>() }, ifMatch: empty.Response.Headers.ETag!.Tag)).Status);
        Assert.Equal(digest, (string?)(await Send(admin, HttpMethod.Get, "network-allowlist?environment=production")).Body!["digest"]);
        Assert.Empty((await Send(admin, HttpMethod.Get, "network-allowlist?environment=development")).Body!["items"]!.AsArray());
        using (var connection = PlatformDatabase.Open(core!.DatabasePath))
        {
            Assert.Equal(digest, new NetworkAllowlists(connection, TimeProvider.System).Allowed(production).Digest);
        }

        var replaced = await Send(admin, HttpMethod.Put, "network-allowlist?environment=production", new { items = new object[] { new { host = "10.0.0.5", port = 1433 }, new { host = "::FFFF:10.0.0.9", port = 80 } } },
            ifMatch: $"\"{digest}\"");
        Assert.Equal(HttpStatusCode.OK, replaced.Status);
        Assert.Equal("::ffff:10.0.0.9", (string?)replaced.Body!["items"]![1]!["host"]);

        // Every change is audited with what was added and removed, and the digests (CA-029.3, RF-020).
        Assert.Equal([("network.allowlist.replace", "allowed", "administrator", production), ("network.allowlist.replace", "allowed", "administrator", production)],
            Audit("network.").Select(a => (a.Action, a.Result, a.Actor, a.Target)));
        var details = AuditDetails("network.").Select(d => JsonNode.Parse(d)!).ToList();
        Assert.Equal((digest, 2), ((string?)details[0]["digest"], (int)details[0]["count"]!));
        Assert.Equal(["10.0.0.5:1433", "erp.fake-corp.example:443"], details[0]["added"]!.AsArray().Select(n => (string?)n));
        Assert.Empty(details[0]["removed"]!.AsArray());
        Assert.Equal((digest, "::ffff:10.0.0.9:80", "erp.fake-corp.example:443"),
            ((string?)details[1]["digestBefore"], (string?)details[1]["added"]![0], (string?)details[1]["removed"]![0]));
    }

    [Fact]
    public async Task RF_029_the_allowed_destinations_and_the_environment_are_validated()
    {
        await Start();
        var admin = await As("administrator");
        foreach (var bad in new object[]
        {
            new { items = new object[] { new { host = "*.fake.example", port = 443 } } },
            new { items = new object[] { new { host = "https://fake.example", port = 443 } } },
            new { items = new object[] { new { host = "10.0.0.0/8", port = 443 } } },
            new { items = new object[] { new { host = "10.1", port = 443 } } },
            new { items = new object[] { new { host = "fe80::1%3", port = 443 } } },
            new { items = new object[] { new { host = "-bad.example", port = 443 } } },
            new { items = new object[] { new { host = "fake.example", port = 0 } } },
            new { items = new object[] { new { host = "fake.example", port = 65536 } } },
            new { items = new object[] { new { host = "fake.example", port = "443" } } },
            new { items = new object[] { new { host = "fake.example", port = 443, description = new string('d', 201) } } },
            new { items = new object[] { new { host = "fake.example", port = 443, description = 7 } } },
            new { items = new object[] { new { host = "fake.example", port = 443, flow = "f" } } },
            new { items = new object[] { new { host = "fake.example", port = 443 }, new { host = "FAKE.example", port = 443 } } },
            new { items = Enumerable.Range(0, NetworkAllowlists.MaxEntries + 1).Select(i => (object)new { host = "fake.example", port = i + 1 }).ToArray() },
            new { items = new object[] { "fake.example:443" } },
            new { items = "fake.example" },
            new { other = 1 },
        })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Put, "network-allowlist?environment=production", bad)).Status);
        }

        // Mixed mode: the environment is required (API specification, section 2.2).
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Get, "network-allowlist")).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Put, "network-allowlist?environment=staging", new { items = Array.Empty<object>() })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(admin, HttpMethod.Put, "network-allowlist?environment=production", new { items = Array.Empty<object>() }, csrf: false)).Status);
        Assert.Empty(Audit("network."));

        // A body that is not JSON is malformed.
        using var request = new HttpRequestMessage(HttpMethod.Put, "network-allowlist?environment=production") { Content = new StringContent("not json") };
        request.Headers.Add(PublicApi.CsrfHeader, admin.Csrf);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.SendAsync(request, TestContext.Current.CancellationToken)).StatusCode);
    }
}
