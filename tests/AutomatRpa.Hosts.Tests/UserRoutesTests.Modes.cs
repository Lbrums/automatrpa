extern alias CliHost;

using System.Net;
using AdminCommands = CliHost::AutomatRpa.Cli.AdminCommands;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The installation's mode (RF-026, DEC-35, DEC-134): it changes only through the local CLI, audited with
/// the operating-system user, and only to Mixed, which adds the missing environment with an Administrator.</summary>
public sealed partial class UserRoutesTests
{
    private (int Code, string Out, string Err) Local(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = Cli.Run([.. args, "--admin-socket", Socket], new StringReader(string.Empty), output, error);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task CA_026_4_changing_the_mode_through_the_api_is_refused_and_through_the_local_cli_is_audited()
    {
        await Start("production");
        var admin = await As("root.admin");

        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Patch, HttpMethod.Post, HttpMethod.Delete })
        {
            var refused = await Send(admin, method, "installation", new { mode = "mixed" });
            Assert.Equal(HttpStatusCode.MethodNotAllowed, refused.Status);
            Assert.Equal("mode.local_only", (string?)refused.Body!["code"]);
        }

        Assert.Equal(4, Audit("authorization.denied").Count(a => a.Actor == "root.admin" && a.Detail.Contains("mode.local_only", StringComparison.Ordinal)));
        Assert.Equal("production", (string?)(await Send(admin, HttpMethod.Get, "installation")).Body!["mode"]);

        // Refused by the core: the same mode, a change that removes an environment, an unknown administrator.
        foreach (var args in new[] { new[] { "production", "root.admin" }, ["development", "root.admin"], ["mixed", "nobody.here"], ["chaos", "root.admin"] })
        {
            var (code, _, error) = Local("mode", "set", args[0], "--admin", args[1]);
            Assert.True(code == AdminCommands.Failed, $"{args[0]}: {code} {error}");
        }

        Assert.Equal(AdminCommands.Failed, Local("mode", "set", "--admin", "root.admin", "production").Code);
        Assert.Equal("production", core!.Setup.Current()!.Mode);
        Assert.Empty(Audit("installation.mode_change"));

        var changed = Local("mode", "set", "mixed", "--admin", "root.admin");
        Assert.True(changed.Code == Cli.Ok, changed.Err);

        var installation = (await Send(admin, HttpMethod.Get, "installation")).Body!;
        Assert.Equal("mixed", (string?)installation["mode"]);
        Assert.Equal(["production", "development"], installation["environments"]!.AsArray().Select(e => (string)e!));
        var record = Assert.Single(Audit("installation.mode_change"));
        Assert.Equal(("allowed", "FAKE\\admin"), (record.Result, record.Actor));
        Assert.Contains("\"from\":\"production\"", record.Detail, StringComparison.Ordinal);
        var added = core.Setup.Current()!.Environments.Single(e => e.Kind == "development").Id;
        Assert.Equal(("allowed", "FAKE\\admin", added), Audit("role_grant.create").Select(a => (a.Result, a.Actor!, a.Environment!)).Single());

        // The added environment has its Administrator and its default folder.
        var folders = await Send(admin, HttpMethod.Get, "folders?environment=development");
        Assert.True(folders.Status == HttpStatusCode.OK, folders.Text);
        Assert.Contains("\"default\"", folders.Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await Send(admin, HttpMethod.Get, "role-grants?environment=development")).Status);

        // Back to one environment: refused, nothing removed.
        Assert.Equal(AdminCommands.Failed, Local("mode", "set", "production", "--admin", "root.admin").Code);
        Assert.Equal(2, core.Setup.Current()!.Environments.Count);
    }

    [Fact]
    public async Task CA_026_3_in_a_production_installation_the_ide_neither_runs_nor_saves_through_the_api()
    {
        await Start("production");
        AddUser("dev.one", ("developer", production, null), ("operator", production, null));
        var dev = await As("dev.one");

        var save = await Send(dev, HttpMethod.Post, "flows", new { environment = "production", folderId = folderP, content = Flow("ide_flow") });
        Assert.Equal(HttpStatusCode.Forbidden, save.Status);
        var step = await Send(dev, HttpMethod.Post, "step-executions", new { flow = new { id = Guid.CreateVersion7().ToString() }, version = 1, step = "s", inputs = new { } });
        Assert.True(step.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, step.Text);
        Assert.Equal("0", Scalar("SELECT count(*) FROM flows;"));
        Assert.Equal("0", Scalar("SELECT count(*) FROM runs;"));
    }
}
