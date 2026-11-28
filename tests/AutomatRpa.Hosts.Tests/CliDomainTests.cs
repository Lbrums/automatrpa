extern alias CliHost;
extern alias CoreHost;

using System.Net;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host;
using CoreHost::AutomatRpa.Core.Host.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Cli = CliHost::AutomatRpa.Cli.Program;
using DomainCommands = CliHost::AutomatRpa.Cli.DomainCommands;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The domain commands of the CLI against the core's own API (RF-018: "operações de domínio, que usam a
/// API com as mesmas permissões e auditoria da interface"; RF-017): login with a person token, whoami, logout
/// that revokes the token, and the password never as an argument (CA-018.3).</summary>
public sealed class CliDomainTests : IAsyncDisposable
{
    private const string AdminPassword = "fake-Admin-pass-0001";

    private readonly string directory = Directory.CreateTempSubdirectory("arp-cli-domain-").FullName;
    private CoreRuntime? core;

    private string Profile => Path.Combine(directory, "profile");

    private string Socket => Path.Combine(directory, "admin", "admin.sock");

    public async ValueTask DisposeAsync()
    {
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

    private async Task Start()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport of the administration channel");
        core = await CoreRuntime.StartAsync(new CoreOptions(Path.Combine(directory, "data"), "1.2.3-test")
        {
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = Socket,
            AdminCallers = new FixedCallers(new AdminCaller("FAKE\\admin", "S-1-5-21-1-2-3-500", "interactive", 77, 1, true, true, false, false)),
        }, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(Cli.Ok, Run($"{AdminPassword}\nfake recovery passphrase 0001\n", "setup", "--name", "Fake Corp", "--mode", "production", "--admin", "root.admin",
            "--tls-self-signed", "localhost,127.0.0.1", "--recovery-key-out", Path.Combine(directory, "recovery.key"), "--admin-socket", Socket).Code);
    }

    private static (int Code, string Out, string Err) Run(string? input, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        return (Cli.Run(args, new StringReader(input ?? string.Empty), output, error), output.ToString(), error.ToString());
    }

    private (int Code, string Out, string Err) Domain(string? input, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = DomainCommands.TryRun(args, new StringReader(input ?? string.Empty), output, error, Profile) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    private string[] LoginArgs() => ["login", "--server", core!.ApiAddress!.GetLeftPart(UriPartial.Authority), "--user", "root.admin", "--pin", core.Setup.TlsKeyFingerprint()!];

    [Fact]
    public async Task RF_018_the_cli_logs_in_says_who_it_is_and_logs_out_revoking_its_token()
    {
        await Start();

        var login = Domain(AdminPassword + "\n", LoginArgs());
        Assert.True(login.Code == Cli.Ok, login.Err);
        Assert.Contains("logged in", login.Out, StringComparison.Ordinal);
        var whoami = Domain(null, "whoami");
        Assert.Equal(Cli.Ok, whoami.Code);
        Assert.Contains("user: root.admin", whoami.Out, StringComparison.Ordinal);
        Assert.Contains("role: administrator in production", whoami.Out, StringComparison.Ordinal);
        // The stored login never holds the password, and only the user reads it.
        var file = DomainCommands.LoginFile(Profile);
        Assert.DoesNotContain(AdminPassword, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }

        var token = DomainCommands.Load(Profile)!.Token;

        var logout = Domain(null, "logout");

        Assert.Contains("the token is revoked", logout.Out, StringComparison.Ordinal);
        Assert.False(File.Exists(file));
        using var client = DomainCommands.Client(core!.ApiAddress!, core.Setup.TlsKeyFingerprint(), token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("session", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(CliHost::AutomatRpa.Cli.AdminCommands.NoPermission, Domain(null, "whoami").Code);
    }

    [Fact]
    public async Task CA_018_3_the_password_is_never_an_argument_and_a_wrong_one_is_refused()
    {
        await Start();

        var refused = Run(null, "login", "--server", "https://localhost:1", "--user", "root.admin", "--password", AdminPassword);
        var wrong = Domain("not-the-password-0\n", LoginArgs());

        Assert.Equal(Cli.Usage, refused.Code);
        Assert.Contains("never passed as command-line arguments", refused.Err, StringComparison.Ordinal);
        Assert.Equal(CliHost::AutomatRpa.Cli.AdminCommands.NoPermission, wrong.Code);
        Assert.Contains("auth.invalid_credentials", wrong.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(DomainCommands.LoginFile(Profile)));
    }

    [Fact]
    public async Task RNF_002_the_cli_refuses_a_core_whose_key_is_not_the_pinned_one()
    {
        await Start();
        var args = LoginArgs();
        args[^1] = "sha256:" + new string('0', 64);

        var (code, _, error) = Domain(AdminPassword + "\n", args);

        Assert.Equal(CliHost::AutomatRpa.Cli.AdminCommands.Unavailable, code);
        Assert.Contains("cannot be reached", error, StringComparison.Ordinal);
        Assert.False(File.Exists(DomainCommands.LoginFile(Profile)));
    }

    private sealed class FixedCallers(AdminCaller caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }
}
