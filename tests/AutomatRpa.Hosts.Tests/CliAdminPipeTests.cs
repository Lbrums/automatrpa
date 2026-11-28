extern alias CliHost;
extern alias CoreHost;

using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Core.Vault;
using AutomatRpa.Platform.Windows;
using CoreHost::AutomatRpa.Core.Host.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using AdminCommands = CliHost::AutomatRpa.Cli.AdminCommands;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The local administration channel on Windows (ADR-013, rules 1 to 5; CA-018.1, CA-020.5): the core
/// serves the named pipe with the narrow DACL, takes the caller from the client's token and audits it; the CLI
/// reaches it at the identification level and sends nothing when the pipe's server is not the core service. The
/// test process serves the pipe, so it stands for the core service's process. Windows Server only.</summary>
public sealed class CliAdminPipeTests : IAsyncDisposable
{
    private const string CoreKey = "sha256:00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private static readonly RecoveryKeyFile Recovery = RecoveryKey.Create("fake recovery passphrase pipe");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-cli-pipe-").FullName;
    private readonly string pipe = "automatrpa-admin-test-" + Guid.NewGuid().ToString("N");
    private readonly RSA protector = RSA.Create(2048);
    private readonly SqliteConnection connection;
    private readonly AuditTrail trail;
    private readonly AgentCredentials credentials;
    private readonly VaultStore vault;
    private WebApplication? host;

    public CliAdminPipeTests()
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

    private async Task<bool> Start()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the named pipe is the Windows transport; the Unix socket has its own tests");
            return false;
        }

        host = await AdminChannelHost.StartNamedPipeAsync(pipe, new LocalAdminContext("1.2.3-pipe", vault,
            Agents: new AgentAdministration(credentials, (id, actor) => Task.FromResult(credentials.Revoke(id, actor)), CoreKey)), connection, trail,
            TestContext.Current.CancellationToken);
        return true;
    }

    private (int Code, string Out, string Err) Run(Func<uint?> coreProcess, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = AdminCommands.TryRun([.. args, "--admin-pipe", pipe], output, error, coreProcess) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    private static uint? ThisProcess() => (uint)Environment.ProcessId;

    private long Count(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private (string Kind, string? Id, string Label, string Result)? LastAudit()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT actor_kind, actor_id, actor_label, result FROM audit_events WHERE action = 'admin.get_status' ORDER BY id DESC LIMIT 1;";
        using var rows = command.ExecuteReader();
        return rows.Read() ? (rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetString(1), rows.GetString(2), rows.GetString(3)) : null;
    }

    [Fact]
    public async Task CA_018_1_over_the_named_pipe_the_core_takes_the_caller_from_the_client_token_and_audits_it()
    {
        if (!await Start() || !OperatingSystem.IsWindows())
        {
            return;
        }

        using var me = WindowsIdentity.GetCurrent();
        var elevated = me.User!.IsWellKnown(WellKnownSidType.LocalSystemSid) || new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);

        var (code, output, error) = Run(ThisProcess, "admin", "status");

        if (elevated)
        {
            Assert.Equal(CliHost::AutomatRpa.Cli.Program.Ok, code);
            Assert.Contains($"caller: {me.Name} ({me.User.Value}), logon ", output, StringComparison.Ordinal);
            Assert.Contains($", process {Environment.ProcessId}", output, StringComparison.Ordinal);
            Assert.Equal(("os_user", me.User.Value, me.Name, "allowed"), LastAudit());
        }
        else
        {
            // A filtered administrator token or a standard user that the DACL lets through is refused by the core.
            Assert.Equal(AdminCommands.NoPermission, code);
            Assert.Contains("administrator", error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ADR_013_the_cli_sends_nothing_to_a_pipe_whose_server_is_not_the_core_service()
    {
        if (!await Start())
        {
            return;
        }

        var (code, output, error) = Run(() => (uint)Environment.ProcessId + 1, "agent", "enrollment-code", "--environment", "dev");

        Assert.Equal((AdminCommands.Unavailable, string.Empty), (code, output));
        Assert.Contains("nothing was sent", error, StringComparison.Ordinal);
        Assert.Equal(0, Count("SELECT count(*) FROM audit_events;"));
        Assert.Equal(0, Count("SELECT count(*) FROM agent_enrollments;"));
    }

    [Fact]
    public async Task ADR_013_the_cli_says_the_core_is_not_running_and_touches_nothing()
    {
        if (!await Start())
        {
            return;
        }

        var stopped = Run(() => null, "admin", "status");
        using var output = new StringWriter();
        using var error = new StringWriter();
        var noPipe = AdminCommands.TryRun(["admin", "status", "--admin-pipe", "automatrpa-admin-absent-" + Guid.NewGuid().ToString("N")], output, error, ThisProcess);

        Assert.Equal(AdminCommands.Unavailable, stopped.Code);
        Assert.Contains("not running", stopped.Err, StringComparison.Ordinal);
        Assert.Equal(AdminCommands.Unavailable, noPipe);
        Assert.Contains("not running", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, Count("SELECT count(*) FROM audit_events;"));
    }

    [Fact]
    public async Task ADR_013_the_pipe_has_the_narrow_dacl()
    {
        if (!await Start() || !OperatingSystem.IsWindows())
        {
            return;
        }

        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
        await client.ConnectAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var security = client.GetAccessControl();
        using var me = WindowsIdentity.GetCurrent();

        Assert.Equal((uint)Environment.ProcessId, AdminPipe.ServerProcessId(client));
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(me.User, security.GetOwner(typeof(SecurityIdentifier)));
        var rules = new Dictionary<SecurityIdentifier, PipeAccessRights>();
        foreach (PipeAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            var sid = (SecurityIdentifier)rule.IdentityReference;
            rules[sid] = rules.GetValueOrDefault(sid) | rule.PipeAccessRights;
        }

        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        Assert.Equal(new HashSet<SecurityIdentifier> { administrators, system, me.User! }, rules.Keys.ToHashSet());
        Assert.Equal(PipeAccessRights.FullControl, rules[system] & PipeAccessRights.FullControl);
        Assert.Equal(PipeAccessRights.FullControl, rules[me.User!] & PipeAccessRights.FullControl);
        // Administrators read and write, and cannot create instances of the pipe (only the service and SYSTEM can).
        Assert.Equal(PipeAccessRights.ReadWrite, rules[administrators] & ~PipeAccessRights.Synchronize);
        Assert.Equal((PipeAccessRights)0, rules[administrators] & PipeAccessRights.CreateNewInstance);
    }

    [Fact]
    public void ADR_013_the_service_control_manager_gives_the_process_of_a_running_service_only()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the service control manager is Windows only");
            return;
        }

        Assert.True(AdminPipe.ServiceProcessId("EventLog") is > 0);
        Assert.Null(AdminPipe.ServiceProcessId("AutomatRpaNoSuchService" + Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public void ADR_013_the_pipe_name_carries_the_installation_id()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the named pipe is the Windows transport");
            return;
        }

        Assert.Equal("automatrpa-admin-inst-1", AdminPipe.Name("inst-1"));
        var blank = false;
        try
        {
            AdminPipe.Name(" ");
        }
        catch (ArgumentException)
        {
            blank = true;
        }

        Assert.True(blank);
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
