extern alias CliHost;
extern alias CoreHost;

using System.Security.Cryptography;
using AutomatRpa.Abstractions;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Core.Vault;
using CoreHost::AutomatRpa.Core.Host.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using AdminCommands = CliHost::AutomatRpa.Cli.AdminCommands;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The local administration commands of the CLI (RF-018, ADR-013) against the real administration
/// channel of the core over its Linux development transport, with a real platform database: the agent enrollment
/// code and the revocation of DEC-94 (RF-012, T-01, CA-012.1), the status and the master key rotation. Who may
/// call is decided by the core from the transport (CA-018.1); here a fixed caller stands for the peer.</summary>
public sealed class CliAdminTests : IAsyncDisposable
{
    private const string CoreKey = "sha256:00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private static readonly RecoveryKeyFile Recovery = RecoveryKey.Create("fake recovery passphrase cli");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-cli-admin-").FullName;
    private readonly RSA protector = RSA.Create(2048);
    private readonly SqliteConnection connection;
    private readonly AuditTrail trail;
    private readonly AgentCredentials credentials;
    private readonly VaultStore vault;
    private WebApplication? host;

    public CliAdminTests()
    {
        var database = Path.Combine(directory, "platform.db");
        new Migrator(TimeProvider.System).Migrate(database, PlatformMigrations.All);
        connection = PlatformDatabase.Open(database);
        using (var seed = connection.CreateCommand())
        {
            seed.CommandText = "INSERT INTO environments (id, kind, name) VALUES ('env-dev', 'development', 'dev');";
            seed.ExecuteNonQuery();
        }

        trail = new AuditTrail(connection, TimeProvider.System);
        credentials = new AgentCredentials(connection, trail, TimeProvider.System);
        var vaultPath = Path.Combine(directory, VaultStore.FileName);
        VaultStore.Create(vaultPath, new ProtectorKey("test", "p", protector.ExportSubjectPublicKeyInfo()), Recovery.PublicKey, TimeProvider.System);
        vault = VaultStore.Open(vaultPath, new Keys(protector), TimeProvider.System);
    }

    private string Socket => Path.Combine(directory, "admin", "admin.sock");

    public async ValueTask DisposeAsync()
    {
        if (host is not null)
        {
            await host.DisposeAsync();
        }

        vault.Dispose();
        connection.Dispose();
        protector.Dispose();
        SqliteConnection.ClearAllPools();
        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    private async Task Start(bool allowed = true, bool agents = true)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport; the named pipe has its own tests on Windows Server");
        var administration = agents ? new AgentAdministration(credentials, (id, actor) => Task.FromResult(credentials.Revoke(id, actor)), CoreKey) : null;
        host = await AdminChannelHost.StartUnixSocketAsync(Socket, new LocalAdminContext("1.2.3-test", vault, Agents: administration), connection, trail,
            new FixedCallers(new AdminCaller("FAKE\\admin", "S-1-5-21-1-2-3-500", "interactive", 77, 1, allowed, allowed, false, false)),
            TestContext.Current.CancellationToken);
    }

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = Cli.Run([.. args, "--admin-socket", Socket], output, error);
        return (code, output.ToString(), error.ToString());
    }

    private long Count(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private List<(string Kind, string Label, string Action, string Result, string Detail)> Audit()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT actor_kind, actor_label, action, result, coalesce(detail, '') FROM audit_events ORDER BY id;";
        using var rows = command.ExecuteReader();
        var list = new List<(string, string, string, string, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4)));
        }

        return list;
    }

    [Fact]
    public async Task DEC_94_the_enrollment_code_carries_the_core_key_and_enrolls_one_agent_once()
    {
        await Start();

        var (code, output, error) = Run("agent", "enrollment-code", "--environment", "dev");

        Assert.Equal(Cli.Ok, code);
        var token = output.Trim();
        Assert.True(EnrollmentTokens.TryParse(token, out var enrollment, out var coreKey));
        Assert.Equal(CoreKey, coreKey);
        Assert.Contains("one-time enrollment code for 'dev'", error, StringComparison.Ordinal);
        Assert.DoesNotContain(enrollment, error, StringComparison.Ordinal);
        var agent = credentials.Enroll(enrollment, "sha256:fake-agent-key", "agent-1", "1.0.0");
        Assert.NotNull(agent);
        Assert.Equal("env-dev", agent.EnvironmentId);
        Assert.Null(credentials.Enroll(enrollment, "sha256:fake-agent-key-2", "agent-2", "1.0.0"));
        // The CLI call is audited by the channel and the code by the module, both with the operating-system user
        // (CA-020.5); neither keeps the code.
        var audit = Audit();
        Assert.Contains(("os_user", "FAKE\\admin", "admin.create_enrollment_code", "allowed"), audit.Select(a => (a.Kind, a.Label, a.Action, a.Result)));
        Assert.Contains(("os_user", "FAKE\\admin", "agent.enrollment_create", "allowed"), audit.Select(a => (a.Kind, a.Label, a.Action, a.Result)));
        Assert.DoesNotContain(audit, a => a.Detail.Contains(AgentCredentialsCode(enrollment), StringComparison.Ordinal));
    }

    [Fact]
    public async Task DEC_94_an_unknown_environment_creates_no_code()
    {
        await Start();

        var (code, output, error) = Run("agent", "enrollment-code", "--environment", "nowhere");

        Assert.Equal((AdminCommands.Failed, string.Empty), (code, output));
        Assert.Contains("no environment", error, StringComparison.Ordinal);
        Assert.Equal(0, Count("SELECT count(*) FROM agent_enrollments;"));
        Assert.Contains(Audit(), a => a is { Action: "admin.create_enrollment_code", Result: "failed" } && a.Detail.Contains("NotFound", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CA_012_1_revoking_through_the_cli_revokes_every_credential_and_is_audited_with_the_os_user()
    {
        await Start();
        var issued = credentials.CreateEnrollment("env-dev", AutomatRpa.Abstractions.Audit.AuditActor.Core);
        var agent = credentials.Enroll(issued.Code, "sha256:fake-agent-key", "agent-1", "1.0.0")!;

        var (code, output, _) = Run("agent", "revoke", agent.AgentId);

        Assert.Equal(Cli.Ok, code);
        Assert.Contains("revoked", output, StringComparison.Ordinal);
        Assert.Equal(0, Count($"SELECT count(*) FROM agent_credentials WHERE agent_id = '{agent.AgentId}' AND revoked_at IS NULL;"));
        Assert.Contains(("os_user", "FAKE\\admin", "agent.credential_revoke", "allowed"), Audit().Select(a => (a.Kind, a.Label, a.Action, a.Result)));
    }

    [Fact]
    public async Task CA_012_1_revoking_an_unknown_agent_fails()
    {
        await Start();

        var (code, _, error) = Run("agent", "revoke", "no-such-agent");

        Assert.Equal(AdminCommands.Failed, code);
        Assert.Contains("no agent", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_018_1_a_caller_the_core_refuses_gets_no_code_and_the_cli_says_why()
    {
        await Start(allowed: false);

        var (code, output, error) = Run("agent", "enrollment-code", "--environment", "dev");

        Assert.Equal((AdminCommands.NoPermission, string.Empty), (code, output));
        Assert.Contains("administrator", error, StringComparison.Ordinal);
        Assert.Equal(0, Count("SELECT count(*) FROM agent_enrollments;"));
        Assert.Contains(Audit(), a => a is { Action: "admin.create_enrollment_code", Result: "denied" });
    }

    [Fact]
    public async Task ADR_013_agent_commands_fail_when_the_core_runs_no_agent_channel()
    {
        await Start(agents: false);

        Assert.Equal(AdminCommands.Failed, Run("agent", "enrollment-code", "--environment", "dev").Code);
        Assert.Equal(AdminCommands.Failed, Run("agent", "revoke", "agent-1").Code);
    }

    [Fact]
    public void ADR_013_the_cli_says_the_core_is_not_running_and_touches_nothing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport");

        var (code, _, error) = Run("admin", "status");

        Assert.Equal(AdminCommands.Unavailable, code);
        Assert.Contains("not running", error, StringComparison.Ordinal);
        Assert.Equal(0, Count("SELECT count(*) FROM audit_events;"));
    }

    [Fact]
    public async Task ADR_013_status_and_master_key_rotation_through_the_cli()
    {
        await Start();

        var status = Run("admin", "status");
        var rotation = Run("vault", "rotate-master-key");

        Assert.Equal(Cli.Ok, status.Code);
        Assert.Contains("version: 1.2.3-test", status.Out, StringComparison.Ordinal);
        Assert.Contains("caller: FAKE\\admin (S-1-5-21-1-2-3-500)", status.Out, StringComparison.Ordinal);
        Assert.Equal(Cli.Ok, rotation.Code);
        Assert.Contains("done 100%", rotation.Out, StringComparison.Ordinal);
        Assert.Contains("new master key: ", rotation.Out, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("agent", "revoke")]
    [InlineData("agent", "enrollment-code")]
    [InlineData("agent", "revoke", "--environment")]
    [InlineData("vault")]
    public void RF_018_a_wrong_admin_command_line_shows_the_usage(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(Cli.Usage, Cli.Run(args, output, error));
        Assert.Contains("agent enrollment-code --environment <name>", error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>The code as the module hashes it, without its separators.</summary>
    private static string AgentCredentialsCode(string code) => code.Replace("-", string.Empty, StringComparison.Ordinal);

    private sealed class FixedCallers(AdminCaller caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }

    private sealed class Keys(RSA key) : IProtectorKeys
    {
        public RSA? Open(string kind, string keyName)
        {
            var copy = RSA.Create();
            copy.ImportParameters(key.ExportParameters(includePrivateParameters: true));
            return copy;
        }
    }
}
