extern alias CliHost;
extern alias CoreHost;

using System.Net;
using System.Net.Http.Json;
using AutomatRpa.Core.Identity;
using CoreHost::AutomatRpa.Core.Host.Setup;
using AdminCommands = CliHost::AutomatRpa.Cli.AdminCommands;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>People of the Active Directory (RF-019, DEC-36, DEC-137): roles granted to a directory group follow the
/// group at every login (CA-019.8), and the local administrator logs in while the directory is down (CA-019.9).
/// The directory is a fake <see cref="IDirectory"/>; the LDAPS adapter is not exercised against a real server
/// here.</summary>
public sealed partial class UserRoutesTests
{
    private const string Operators = "S-1-5-21-1000-2000-3000-1105";
    private const string AnaSid = "S-1-5-21-1000-2000-3000-2001";

    private sealed class FakeDirectory : IDirectory
    {
        public bool Down { get; set; }

        public List<DirectoryGroup> Groups { get; } = [new(Operators, "RPA Operators")];

        public bool Configured => true;

        public DirectoryLogin Authenticate(string username, ReadOnlySpan<char> password) =>
            Down ? DirectoryLogin.Down
            : username == "imposter" ? new DirectoryLogin(DirectoryOutcome.Authenticated, "S-1-5-21-1000-2000-3000-6666", "root.admin", "Imposter", [])
            : username.Equals("ana.ad", StringComparison.OrdinalIgnoreCase) && password.SequenceEqual("fake-AD-pass-0001")
                ? new DirectoryLogin(DirectoryOutcome.Authenticated, AnaSid, "ana.ad", "Ana (AD)", [.. Groups])
                : DirectoryLogin.Invalid;
    }

    private async Task<(HttpStatusCode Status, Caller? Caller)> SignIn(string username, string password)
    {
        var client = NewClient();
        var response = await client.PostAsJsonAsync("session", new { username, password }, TestContext.Current.CancellationToken);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            client.Dispose();
            return (response.StatusCode, null);
        }

        var session = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        var caller = new Caller(client, (string)session["csrfToken"]!);
        callers[username + Guid.NewGuid()] = caller;
        return (response.StatusCode, caller);
    }

    [Fact]
    public async Task CA_019_8_a_directory_user_gets_the_roles_of_its_group_at_login_and_loses_them_at_the_next_login_after_leaving_it()
    {
        var directory = new FakeDirectory();
        await Start(people: directory);
        var admin = await As("root.admin");
        var grant = await Send(admin, HttpMethod.Post, "role-grants", new { groupSid = Operators, role = "operator", environment = "development" });
        Assert.True(grant.Status == HttpStatusCode.Created, grant.Text);
        Assert.Equal((Operators, (string?)null), ((string?)grant.Body!["groupSid"], (string?)grant.Body["userId"]));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(admin, HttpMethod.Post, "role-grants", new { groupSid = Operators, role = "operator", environment = "development" })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Post, "role-grants", new { groupSid = "S-1-5-*", role = "operator", environment = "development" })).Status);

        var (status, ana) = await SignIn("ana.ad", "fake-AD-pass-0001");
        Assert.Equal(HttpStatusCode.OK, status);
        var roles = (await Send(ana!, HttpMethod.Get, "session")).Body!["roles"]!.AsArray();
        Assert.Equal([("operator", "development")], roles.Select(r => ((string)r!["role"]!, (string)r["environment"]!)));
        Assert.Equal(HttpStatusCode.OK, (await Send(ana!, HttpMethod.Get, "runs?environment=development")).Status);
        Assert.Equal(("directory", AnaSid), (Scalar("SELECT kind FROM users WHERE username = 'ana.ad';"), Scalar("SELECT directory_sid FROM users WHERE username = 'ana.ad';")));
        Assert.Equal("RPA Operators", Scalar("SELECT group_name FROM directory_memberships;"));
        Assert.Contains("\"groups\":1", Audit("auth.login").Last().Detail, StringComparison.Ordinal);

        // Out of the group: the next login has no role, and the same person (by SID) keeps its one user row.
        directory.Groups.Clear();
        var (again, later) = await SignIn("ANA.AD", "fake-AD-pass-0001");
        Assert.Equal(HttpStatusCode.OK, again);
        Assert.Empty((await Send(later!, HttpMethod.Get, "session")).Body!["roles"]!.AsArray());
        Assert.NotEqual(HttpStatusCode.OK, (await Send(later!, HttpMethod.Get, "runs?environment=development")).Status);
        Assert.Equal("1", Scalar("SELECT count(*) FROM users WHERE kind = 'directory';"));
        Assert.Equal("0", Scalar("SELECT count(*) FROM directory_memberships;"));

        // A wrong password is refused by the directory and audited.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("ana.ad", "wrong-password-0001")).Status);
        Assert.Contains(Audit("auth.login.failed"), a => a.Detail.Contains("\"directory\":true", StringComparison.Ordinal));
        Assert.Equal("0", Scalar("SELECT count(*) FROM users WHERE kind = 'directory' AND password_hash IS NOT NULL;"));

        // A directory account named like a local one never takes it over.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("imposter", "anything-at-all-01")).Status);
        Assert.Equal("1", Scalar("SELECT count(*) FROM users WHERE kind = 'directory';"));
    }

    [Fact]
    public async Task CA_019_9_with_the_directory_unavailable_the_local_administrator_still_logs_in()
    {
        var directory = new FakeDirectory { Down = true };
        await Start(people: directory);

        var (status, _) = await SignIn("ana.ad", "fake-AD-pass-0001");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains(Audit("auth.login.failed"), a => a.Result == "failed" && a.Detail.Contains("auth.directory_unavailable", StringComparison.Ordinal));

        var (local, admin) = await SignIn("root.admin", Password);
        Assert.Equal(HttpStatusCode.OK, local);
        Assert.Equal(HttpStatusCode.OK, (await Send(admin!, HttpMethod.Get, "users")).Status);
    }

    [Fact]
    public async Task RF_019_the_directory_is_set_only_through_the_local_cli_with_no_credential_and_audited()
    {
        await Start();
        Assert.Contains("local accounts only", Local("directory", "show").Out, StringComparison.Ordinal);

        Assert.NotEqual(Cli.Ok, Local("directory", "set", "--host", "dc1.corp.example").Code);
        Assert.NotEqual(Cli.Ok, Local("directory", "set", "--host", "dc1", "--base-dn", "DC=a", "--domain", "a.example", "--port").Code);
        Assert.NotEqual(Cli.Ok, Local("directory", "set", "--host", "dc1", "--base-dn", "DC=a", "--base-dn", "DC=b", "--domain", "a.example").Code);
        Assert.NotEqual(Cli.Ok, Local("directory", "set", "--host", "dc1", "--port", "0", "--base-dn", "DC=a", "--domain", "a.example").Code);
        Assert.Equal(AdminCommands.Failed, Local("directory", "set", "--host", "dc1", "--base-dn", "corp", "--domain", "corp.example").Code);
        Assert.Equal(AdminCommands.Failed, Local("directory", "set", "--host", "dc1", "--base-dn", "DC=corp", "--domain", "bad domain").Code);
        var port = Local("directory", "set", "--host", "dc1", "--port", "3269", "--base-dn", "DC=corp", "--domain", "corp.example");
        Assert.True(port.Code == Cli.Ok, port.Err);
        Assert.Equal(3269, core!.Setup.Directory()!.Port);
        Assert.Equal(AdminCommands.Failed, Local("directory", "set", "--host", "ldap://dc1", "--base-dn", "DC=corp,DC=example", "--domain", "corp.example").Code);
        var set = Local("directory", "set", "--host", "dc1.corp.example", "--host", "dc2.corp.example", "--base-dn", "DC=corp,DC=example", "--domain", "corp.example");
        Assert.True(set.Code == Cli.Ok, set.Err);
        var settings = core!.Setup.Directory()!;
        Assert.Equal(["dc1.corp.example", "dc2.corp.example"], settings.Hosts);
        Assert.Equal((636, "DC=corp,DC=example", "corp.example"), (settings.Port, settings.BaseDn, settings.Domain));
        Assert.Contains("dc2.corp.example", Local("directory", "show").Out, StringComparison.Ordinal);

        Assert.Equal(Cli.Ok, Local("directory", "clear").Code);
        Assert.Null(core.Setup.Directory());
        var records = Audit("directory.set");
        Assert.Equal(3, records.Count);
        Assert.All(records, r => Assert.Equal(("allowed", "FAKE\\admin"), (r.Result, r.Actor)));
        // With no directory set, a name that is not local is refused without one, and a local login works.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("ana.ad", "fake-AD-pass-0001")).Status);
    }

    [Theory]
    [InlineData(new byte[] { 1, 5, 0, 0, 0, 0, 0, 5, 21, 0, 0, 0, 232, 3, 0, 0, 208, 7, 0, 0, 184, 11, 0, 0, 81, 4, 0, 0 }, "S-1-5-21-1000-2000-3000-1105")]
    [InlineData(new byte[] { 1, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0 }, "S-1-1-0")]
    [InlineData(new byte[] { 2, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0 }, null)]
    [InlineData(new byte[] { 1, 2, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0 }, null)]
    public void RF_019_a_binary_sid_reads_as_its_text_form(byte[] value, string? expected) => Assert.Equal(expected, LdapsDirectory.Sid(value));

    [Fact]
    public void RF_019_a_login_name_never_changes_an_ldap_filter() =>
        Assert.Equal(@"ana\2a\29\28objectClass=\2a\5c\00", LdapsDirectory.Escape("ana*)(objectClass=*\\\0"));

    [Fact]
    public void CA_019_9_an_unreachable_domain_controller_makes_the_directory_unavailable_and_nothing_configured_refuses()
    {
        var none = new LdapsDirectory(() => null);
        Assert.False(none.Configured);
        Assert.Equal(DirectoryOutcome.InvalidCredentials, none.Authenticate("ana", "fake-AD-pass-0001").Outcome);

        // A closed port on the loopback: no controller answers.
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var down = new LdapsDirectory(() => new AutomatRpa.Core.Configuration.DirectorySettings(["127.0.0.1"], port, "DC=corp,DC=example", "corp.example"));
        Assert.True(down.Configured);
        Assert.Equal(DirectoryOutcome.InvalidCredentials, down.Authenticate("ana", []).Outcome);
        Assert.Equal(DirectoryOutcome.InvalidCredentials, down.Authenticate("ana\n", "x").Outcome);
        Assert.Equal(DirectoryOutcome.Unavailable, down.Authenticate("ana", "fake-AD-pass-0001").Outcome);
    }
}
