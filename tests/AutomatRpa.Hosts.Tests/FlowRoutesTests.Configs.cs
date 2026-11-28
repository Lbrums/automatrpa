extern alias CoreHost;

using System.Net;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The configuration values and retention settings of an environment (RF-010, CA-010.6, DEC-79; API
/// specification, section 4.2), on the same installation as the flow routes.</summary>
public sealed partial class FlowRoutesTests
{
    [Fact]
    public async Task CA_010_6_changing_a_configuration_needs_the_administrator_and_is_audited()
    {
        await Start();
        var admin = await As("administrator");
        foreach (var role in LocalUsers.Roles.Where(r => r != "administrator"))
        {
            var caller = await As(role);
            // config.read is held by every role but the Reader and the Auditor (RF-019; API specification, section 3).
            var reads = role is "developer" or "operator" or "approver";
            Assert.Equal(reads ? HttpStatusCode.OK : HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Get, "configs?environment=development")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Put, "configs/base_url?environment=development", new { value = "https://x.example" })).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Delete, "configs/base_url?environment=development")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Put, "settings/retention.data_days?environment=development", new { value = 7 })).Status);
        }

        // Three writes refused to each of the five other roles, and the reading refused to the Reader and the Auditor.
        Assert.Equal(17, Audit("authorization.denied").Count(a => a.Result == "denied"));
        Assert.Empty(Audit("config."));

        var created = await Send(admin, HttpMethod.Put, "configs/base_url?environment=development",
            new { value = new { url = "https://fake-erp.example", timeout = 30 }, description = "ERP of the test environment" });
        Assert.Equal(HttpStatusCode.OK, created.Status);
        Assert.Equal(("\"1\"", 1L, "development"), (created.Response.Headers.ETag?.Tag, (long)created.Body!["version"]!, (string?)created.Body["environment"]));

        // A stale version is refused and changes nothing; the current one replaces the value.
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(admin, HttpMethod.Put, "configs/base_url?environment=development", new { value = 1 }, ifMatch: "\"7\"")).Status);
        var replaced = await Send(admin, HttpMethod.Put, "configs/base_url?environment=development", new { value = new { url = "https://fake-erp2.example" } }, ifMatch: "\"1\"");
        Assert.Equal((HttpStatusCode.OK, 2L), (replaced.Status, (long)replaced.Body!["version"]!));

        // The value is of its environment: production does not see it, and the engine reads it as config (RF-010).
        var listed = await Send(admin, HttpMethod.Get, "configs?environment=development");
        Assert.Equal("https://fake-erp2.example", (string?)listed.Body!["items"]![0]!["value"]!["url"]);
        Assert.Empty((await Send(admin, HttpMethod.Get, "configs?environment=production")).Body!["items"]!.AsArray());
        using (var connection = PlatformDatabase.Open(core!.DatabasePath))
        {
            Assert.Equal("""{"url":"https://fake-erp2.example"}""", new ConfigValues(connection, TimeProvider.System).Values(development)["base_url"]);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, "configs/base_url?environment=development")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Delete, "configs/base_url?environment=development")).Status);

        // Every change is audited with the caller and the versions, never the value (RF-020).
        Assert.Equal(
            [("config.update", "allowed", "administrator", "base_url"), ("config.update", "allowed", "administrator", "base_url"), ("config.delete", "allowed", "administrator", "base_url")],
            Audit("config.").Select(a => (a.Action, a.Result, a.Actor, a.Target)));
        Assert.DoesNotContain(AuditDetails("config."), d => d.Contains("fake-erp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RF_010_configuration_names_values_and_the_environment_are_validated()
    {
        await Start();
        var admin = await As("administrator");

        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Put, "configs/Not-A-Name?environment=development", new { value = 1 })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Put, "configs/x?environment=development", new { other = 1 })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await Send(admin, HttpMethod.Put, "configs/x?environment=development", new { value = new string('x', ConfigValues.MaxValueBytes) })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await Send(admin, HttpMethod.Put, "configs/x?environment=development", new { value = 1, description = new string('d', 501) })).Status);
        // Mixed mode: the environment is required (API specification, section 2.2).
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Put, "configs/x", new { value = 1 })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Get, "configs?environment=staging")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(admin, HttpMethod.Put, "configs/x?environment=development", new { value = 1 }, csrf: false)).Status);
        Assert.Empty(Audit("config."));
    }

    [Fact]
    public async Task RNF_016_the_retention_of_an_environment_is_read_and_changed_by_the_administrator_and_audited()
    {
        await Start();
        var admin = await As("administrator");

        var defaults = await Send(admin, HttpMethod.Get, "settings?environment=production");
        Assert.Equal(["retention.data_days=30", "retention.detail_days=90", "retention.summary_days=365"],
            defaults.Body!["items"]!.AsArray().Select(s => $"{(string)s!["key"]!}={(int)s["value"]!}"));

        var changed = await Send(admin, HttpMethod.Put, "settings/retention.data_days?environment=production", new { value = 7 });
        Assert.Equal((HttpStatusCode.OK, 7), (changed.Status, (int)changed.Body!["value"]!));
        using (var connection = PlatformDatabase.Open(core!.DatabasePath))
        {
            var retention = new ConfigValues(connection, TimeProvider.System);
            Assert.Equal((TimeSpan.FromDays(7), TimeSpan.FromDays(30)), (retention.Retention(production).Data, retention.Retention(development).Data));
        }

        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Put, "settings/retention.forever?environment=production", new { value = 7 })).Status);
        foreach (var bad in new object[] { new { value = 0 }, new { value = 36501 }, new { value = "7" }, new { other = 7 } })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Put, "settings/retention.detail_days?environment=production", bad)).Status);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(await As("operator"), HttpMethod.Get, "settings?environment=production")).Status);
        Assert.Equal([("settings.update", "allowed", "administrator", "retention.data_days")], Audit("settings.").Select(a => (a.Action, a.Result, a.Actor, a.Target)));
        Assert.Contains("\"before\":30", AuditDetails("settings.").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RF_015_the_mail_server_of_the_installation_is_set_by_the_administrator_without_a_password()
    {
        await Start();
        var admin = await As("administrator");
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Get, "settings/notifications/mail")).Status);

        var mail = new
        {
            host = "smtp.fake-mail.example",
            port = 587,
            tls = "starttls",
            sender = "automatrpa@fake-mail.example",
            runLinkBase = "https://automatrpa.fake.example",
            credential = new { environment = "production", secret = "smtp_login" },
        };
        foreach (var role in LocalUsers.Roles.Where(r => r != "administrator"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(await As(role), HttpMethod.Put, "settings/notifications/mail", mail)).Status);
        }

        var stored = await Send(admin, HttpMethod.Put, "settings/notifications/mail", mail);
        Assert.Equal(HttpStatusCode.OK, stored.Status);
        Assert.Equal(("smtp.fake-mail.example", "production", "smtp_login"),
            ((string?)stored.Body!["host"], (string?)stored.Body["credential"]!["environment"], (string?)stored.Body["credential"]!["secret"]));
        Assert.Equal("starttls", (string?)(await Send(admin, HttpMethod.Get, "settings/notifications/mail")).Body!["tls"]);
        using (var connection = PlatformDatabase.Open(core!.DatabasePath))
        {
            var current = new MailSettingsStore(connection, () => core.Setup.Current()?.Id, TimeProvider.System).Current()!;
            Assert.Equal((587, production), (current.Port, current.CredentialEnvironmentId));
        }

        // RNF-002: no clear-text mode; links only over https; the credential names an environment of the installation.
        foreach (var bad in new object[]
        {
            new { host = "smtp.fake-mail.example", port = 25, tls = "none", sender = "a@fake-mail.example", runLinkBase = "https://x.example" },
            new { host = "smtp.fake-mail.example", port = 25, tls = "starttls", sender = "a@fake-mail.example", runLinkBase = "http://x.example" },
            new { host = "smtp.fake-mail.example", port = 25, tls = "starttls", sender = "a@fake-mail.example\r\nBcc: b@x.example", runLinkBase = "https://x.example" },
            new { host = "smtp.fake-mail.example", port = 25, tls = "starttls", sender = "a@fake-mail.example", runLinkBase = "https://x.example", credential = new { environment = "staging", secret = "s" } },
        })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Put, "settings/notifications/mail", bad)).Status);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, "settings/notifications/mail")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Delete, "settings/notifications/mail")).Status);
        Assert.Equal([("settings.update", "allowed", "administrator"), ("settings.delete", "allowed", "administrator")],
            Audit("settings.").Select(a => (a.Action, a.Result, a.Actor)));
        Assert.Equal(5, Audit("authorization.denied").Count(a => a.Result == "denied"));
    }

    [Fact]
    public async Task CA_017_1_every_configuration_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start();
        var specified = RunRoutesTests.Operations().Where(o => o.Tags.Contains("Configuration"))
            .ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        var app = WebApplication.CreateSlimBuilder().Build();
        ConfigRoutes.Map(app.MapGroup(string.Empty), new ConfigRouteServices(PlatformDatabase.Open(core!.DatabasePath), core.Setup.Current, TimeProvider.System));
        // The allowed network destinations are configuration of the environment too (RF-029, DEC-141).
        NetworkRoutes.Map(app.MapGroup(string.Empty), new NetworkRouteServices(PlatformDatabase.Open(core.DatabasePath), core.Setup.Current, TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}")
            .Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal),
            ConfigRoutes.Permissions.Concat(NetworkRoutes.Permissions).OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task CA_017_1_every_flow_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start();
        var specified = RunRoutesTests.Operations().Where(o => o.Tags.Contains("Flows"))
            .ToDictionary(o => $"{o.Method} {o.Path}", o => o.Permission, StringComparer.Ordinal);

        var app = WebApplication.CreateSlimBuilder().Build();
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        FlowRoutes.Map(app.MapGroup(string.Empty), new FlowRouteServices(connection, core.Setup.Current, TimeProvider.System,
            System.Globalization.CultureInfo.GetCultureInfo("pt-BR")));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e => $"{e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}")
            .Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), FlowRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    private List<string> AuditDetails(string prefix)
    {
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(detail, '') FROM audit_events WHERE action LIKE @prefix ORDER BY id;";
        command.Parameters.AddWithValue("@prefix", prefix + "%");
        using var rows = command.ExecuteReader();
        var list = new List<string>();
        while (rows.Read())
        {
            list.Add(rows.GetString(0));
        }

        return list;
    }
}
