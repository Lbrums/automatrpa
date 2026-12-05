extern alias CliHost;

using System.Net;
using AutomatRpa.Abstractions.Keys;
using IServerInstaller = CliHost::AutomatRpa.Cli.IServerInstaller;
using InstallCommands = CliHost::AutomatRpa.Cli.InstallCommands;
using UpdateCommands = CliHost::AutomatRpa.Cli.UpdateCommands;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The minimal installer of M3 (RNF-010, part; DEC-115; ADR-006 rules 1, 2 and 8; DEC-96, DEC-97): the
/// order and the arguments of every step, with a recording fake of the server. The Windows side (services, rights,
/// DACLs, firewall) is <c>ServiceInstallerTests</c>, on the Windows CI.</summary>
public sealed class CliInstallTests
{
    private readonly Recorder server = new();

    private (int Code, string Output, string Error) Cli(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = InstallCommands.TryRun(args, output, error, server) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public void RNF_010_install_core_registers_the_service_protects_the_data_opens_the_ports_then_starts()
    {
        var (code, output, error) = Cli("install", "core", "--binary", @"C:\Program Files\AutomatRPA\automatrpa-core.exe", "--data", @"D:\arp data",
            "--api-port", "9443", "--agent-port", "9444");

        Assert.Equal((0, string.Empty), (code, error));
        Assert.Equal(
        [
            @"binary C:\Program Files\AutomatRPA\automatrpa-core.exe",
            @"service AutomatRpaCore C:\Program Files\AutomatRPA\automatrpa-core.exe | run --service --data D:\arp data --api-endpoint 0.0.0.0:9443 --agent-endpoint 0.0.0.0:9444",
            @"secure D:\arp data for S-1-5-80-AutomatRpaCore",
            $"vault key {VaultKeyNames.Protector(@"D:\arp data")} for S-1-5-80-AutomatRpaCore",
            "inbound AutomatRPA core 9443,9444",
            "start AutomatRpaCore",
        ], server.Steps);
        Assert.Contains(@"running as NT SERVICE\AutomatRpaCore", output, StringComparison.Ordinal);
        Assert.Contains($"vault key {VaultKeyNames.Protector(@"D:\arp data")} created for", output, StringComparison.Ordinal);
        Assert.Contains("next: automatrpa setup", output, StringComparison.Ordinal);
    }

    /// <summary>RNF-014 (provisional DEC-151): the administrator sets the run limit at install; the agent takes
    /// none.</summary>
    [Fact]
    public void RNF_014_install_core_passes_the_run_limit_to_the_service()
    {
        var (code, _, error) = Cli("install", "core", "--binary", @"C:\Program Files\AutomatRPA\automatrpa-core.exe", "--run-limit", "32");
        Assert.Equal((0, string.Empty), (code, error));
        Assert.Contains(server.Steps, s => s.StartsWith("service AutomatRpaCore", StringComparison.Ordinal) && s.EndsWith("--agent-endpoint 0.0.0.0:7443 --run-limit 32", StringComparison.Ordinal));

        Assert.Equal(64, Cli("install", "core", "--binary", @"C:\Program Files\AutomatRPA\automatrpa-core.exe", "--run-limit", "0").Code);
        Assert.Equal(64, Cli("install", "agent", "--binary", @"C:\Program Files\AutomatRPA\automatrpa-agent.exe", "--slots", "2", "--run-limit", "4").Code);
    }

    [Fact]
    public void DEC_118_installing_the_core_again_keeps_the_vault_key_of_its_data_folder()
    {
        server.KeyExists = true;
        var (code, output, _) = Cli("install", "core", "--binary", @"C:\arp\core.exe", "--data", @"D:\arp data");

        Assert.Equal(0, code);
        Assert.Contains($"vault key {VaultKeyNames.Protector(@"D:\arp data")} kept", output, StringComparison.Ordinal);
        // One key per data folder, whatever the spelling of the same folder.
        Assert.Equal(VaultKeyNames.Protector(@"D:\arp data"), VaultKeyNames.Protector(@"D:\ARP DATA" + Path.DirectorySeparatorChar));
        Assert.NotEqual(VaultKeyNames.Protector(@"D:\arp data"), VaultKeyNames.Protector(@"D:\arp data 2"));
    }

    [Fact]
    public void DEC_115_DEC_143_install_agent_grants_the_slot_rights_and_the_security_log_creates_the_slots_and_hands_their_passwords_to_the_agent()
    {
        var (code, output, error) = Cli("install", "agent", "--binary", @"C:\arp\automatrpa-agent.exe", "--slots", "2", "--state", @"C:\arp\agent",
            "--allow", "10.0.0.5", "--python", @"C:\Python312\python.exe");

        Assert.Equal((0, string.Empty), (code, error));
        Assert.Equal(
        [
            @"binary C:\arp\automatrpa-agent.exe",
            @"service AutomatRpaAgent C:\arp\automatrpa-agent.exe | run --service --state C:\arp\agent --slot-account arp-slot-1 --slot-account arp-slot-2 --python C:\Python312\python.exe",
            "rights S-1-5-80-AutomatRpaAgent SeAssignPrimaryTokenPrivilege,SeIncreaseQuotaPrivilege",
            "audit blocked S-1-5-80-AutomatRpaAgent",
            @"secure C:\arp\agent for S-1-5-80-AutomatRpaAgent",
            "slot arp-slot-1",
            "slot arp-slot-2",
            @"traverse C:\arp\agent S-1-5-21-arp-slot-1,S-1-5-21-arp-slot-2",
            $"traverse {Path.Combine(@"C:\arp\agent", "attempts")} S-1-5-21-arp-slot-1,S-1-5-21-arp-slot-2",
            "slot firewall S-1-5-21-arp-slot-1,S-1-5-21-arp-slot-2 allow 10.0.0.5",
            "start AutomatRpaAgent",
            "rotate arp-slot-1",
            "rotate arp-slot-2",
        ], server.Steps);
        Assert.Contains("the slots reach only: 10.0.0.5", output, StringComparison.Ordinal);
        Assert.Contains("automatrpa agent enroll", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DEC_96_an_agent_without_allowed_destinations_blocks_every_one_and_a_failed_rotation_stops_the_install()
    {
        server.RotationFails = true;
        var (code, output, error) = Cli("install", "agent", "--binary", "agent.exe", "--slots", "1", "--slot-prefix", "rpa-");

        Assert.Equal(1, code);
        Assert.Contains("slot firewall S-1-5-21-rpa-1 allow ", server.Steps);
        Assert.Contains("run 'automatrpa slot rotate-password rpa-1' again", error, StringComparison.Ordinal);
        Assert.DoesNotContain("running as", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RNF_010_uninstall_removes_the_services_and_rules_and_the_slots_only_when_asked()
    {
        Assert.Equal(0, Cli("uninstall", "core").Code);
        Assert.Equal(0, Cli("uninstall", "agent").Code);
        Assert.Equal(0, Cli("uninstall", "agent", "--remove-slots", "--slots", "2").Code);

        Assert.Equal(
        [
            "revoke AutomatRpaCore", "uninstall AutomatRpaCore", "remove inbound AutomatRPA core",
            "revoke AutomatRpaAgent", "uninstall AutomatRpaAgent", "remove slot firewall",
            "revoke AutomatRpaAgent", "uninstall AutomatRpaAgent", "remove slot firewall", "remove slot arp-slot-1", "remove slot arp-slot-2",
        ], server.Steps);
    }

    [Theory]
    [InlineData("install", "core")]
    [InlineData("install", "core", "--binary", "core.exe", "--slots", "2")]
    [InlineData("install", "agent", "--binary", "agent.exe")]
    [InlineData("install", "agent", "--binary", "agent.exe", "--slots", "0")]
    [InlineData("install", "agent", "--binary", "agent.exe", "--slots", "2", "--api-port", "1")]
    [InlineData("install", "agent", "--binary", "agent.exe", "--slots", "2", "--allow", "not-an-address")]
    [InlineData("install", "agent", "--binary", "agent.exe", "--slots", "2", "--slot-prefix", "bad prefix")]
    [InlineData("install", "core", "--binary", "core.exe", "--api-port", "70000")]
    [InlineData("install", "core", "--unknown")]
    [InlineData("install", "core", "--binary", "core.exe", "--state", "x")]
    [InlineData("install", "core", "--binary", "core.exe", "--data", "x", "--data", "y")]
    [InlineData("install", "agent", "--binary", "agent.exe", "--slots", "2", "--data", "x")]
    [InlineData("install", "agent", "--binary", "agent.exe", "--slots", "2", "--remove-slots")]
    [InlineData("uninstall", "core", "--binary", "core.exe")]
    [InlineData("uninstall", "agent", "--remove-slots")]
    [InlineData("uninstall", "agent", "--slots", "2")]
    public void RNF_010_a_wrong_command_line_changes_nothing(params string[] args)
    {
        Assert.Equal(64, Cli(args).Code);
        Assert.Empty(server.Steps);
    }

    [Fact]
    public void RNF_010_off_windows_without_a_server_installer_the_command_says_so()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("on Windows the real installer is used");
            return;
        }

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(69, InstallCommands.TryRun(["install", "core", "--binary", "core"], output, error));
        Assert.Contains("Windows server only", error.ToString(), StringComparison.Ordinal);
        Assert.Null(InstallCommands.TryRun(["setup"], output, error));
    }

    [Fact]
    public void DEC_115_a_binary_in_a_folder_other_accounts_can_change_is_refused_before_anything_changes()
    {
        server.BinaryRefused = "S-1-5-32-545 may write in C:\\tools";
        var core = Cli("install", "core", "--binary", @"C:\tools\core.exe");
        var agent = Cli("install", "agent", "--binary", @"C:\tools\agent.exe", "--slots", "1");

        Assert.Equal((1, 1), (core.Code, agent.Code));
        Assert.Contains("only administrators can change", core.Error, StringComparison.Ordinal);
        Assert.Contains("S-1-5-32-545 may write", agent.Error, StringComparison.Ordinal);
        Assert.Equal([@"binary C:\tools\core.exe", @"binary C:\tools\agent.exe"], server.Steps);
    }

    [Fact]
    public void RNF_010_a_refusal_of_windows_stops_the_installation_with_the_reason()
    {
        server.Refuse = true;
        var (code, _, error) = Cli("install", "core", "--binary", "core.exe");

        Assert.Equal(1, code);
        Assert.Contains("the installation stopped", error, StringComparison.Ordinal);
        Assert.Contains("run the terminal as administrator", error, StringComparison.Ordinal);
    }

    private (int Code, string Output, string Error) Update(Func<string[], int> channel, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = UpdateCommands.TryRun(args, TextReader.Null, output, error, server, command =>
        {
            server.Steps.Add("core: " + string.Join(' ', command));
            return channel(command);
        }, command =>
        {
            server.Steps.Add("agent: " + string.Join(' ', command));
            return channel(command);
        }) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public void RNF_010_update_core_makes_a_backup_first_then_points_the_service_and_its_rule_at_the_new_binary()
    {
        var (code, output, error) = Update(_ => 0, "update", "core", "--binary", @"C:\Program Files\AutomatRPA\v2\core.exe", "--backup-out", @"E:\b\pre-v2.zip",
            "--admin-pipe", "fake-pipe");

        Assert.Equal((0, string.Empty), (code, error));
        Assert.Equal(
        [
            @"binary C:\Program Files\AutomatRPA\v2\core.exe",
            @"core: backup create --out E:\b\pre-v2.zip --admin-pipe fake-pipe",
            @"replace AutomatRpaCore C:\Program Files\AutomatRPA\v2\core.exe",
            "inbound AutomatRPA core 8443,7443",
            "start AutomatRpaCore",
            "core: admin status --admin-pipe fake-pipe",
        ], server.Steps);
        Assert.Contains("to go back", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DEC_159_maintenance_on_and_off_restart_the_core_service_with_and_without_the_flag()
    {
        // ADR-013 rule 7: the CLI reaches only the service's process, so the service itself runs in maintenance
        // mode for a restore (CA-018.4) and goes back to normal operation, which applies it.
        var (code, output, error) = Update(_ => 0, "maintenance", "on", "--admin-pipe", "fake-pipe");
        Assert.Equal((0, string.Empty), (code, error));
        Assert.Equal(["maintenance AutomatRpaCore on", "start AutomatRpaCore", "core: admin status --admin-pipe fake-pipe"], server.Steps);
        Assert.Contains("maintenance off", output, StringComparison.Ordinal);

        server.Steps.Clear();
        Assert.Equal(0, Update(_ => 0, "maintenance", "off").Code);
        Assert.Equal(["maintenance AutomatRpaCore off", "start AutomatRpaCore", "core: admin status"], server.Steps);

        server.Steps.Clear();
        Assert.Equal(64, Update(_ => 0, "maintenance").Code);
        Assert.Equal(64, Update(_ => 0, "maintenance", "maybe").Code);
        Assert.Equal(64, Update(_ => 0, "maintenance", "on", "--binary", "x").Code);
        Assert.Empty(server.Steps);
    }

    [Fact]
    public void RNF_010_without_its_backup_or_its_drain_an_update_changes_nothing()
    {
        var (code, _, error) = Update(command => command[0] == "backup" ? 1 : 0, "update", "core", "--binary", @"C:\arp\core.exe", "--backup-out", @"E:\b.zip");
        Assert.Equal(1, code);
        Assert.Contains("no backup, no update", error, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Steps, s => s.StartsWith("replace", StringComparison.Ordinal) || s.StartsWith("start", StringComparison.Ordinal));

        server.Steps.Clear();
        (code, _, error) = Update(command => command[1] == "drain" ? 1 : 0, "update", "agent", "--binary", @"C:\arp\agent.exe", "--drain-wait-min", "5");
        Assert.Equal(1, code);
        Assert.Contains("not drained", error, StringComparison.Ordinal);
        Assert.Equal([@"binary C:\arp\agent.exe", "agent: agent drain start --wait-min 5"], server.Steps);

        server.Steps.Clear();
        server.BinaryRefused = "BUILTIN\\Users can write";
        Assert.Equal(1, Update(_ => 0, "update", "core", "--binary", @"C:\Users\x\core.exe", "--backup-out", @"E:\b.zip").Code);
        Assert.Equal([@"binary C:\Users\x\core.exe"], server.Steps);
        server.Steps.Clear();
        Assert.Equal(1, Update(_ => 0, "update", "agent", "--binary", @"C:\Users\x\agent.exe").Code);
        Assert.Equal([@"binary C:\Users\x\agent.exe"], server.Steps);
    }

    [Fact]
    public void RNF_010_update_agent_drains_it_then_restarts_it_on_the_new_binary()
    {
        var (code, output, error) = Update(_ => 0, "update", "agent", "--binary", @"C:\Program Files\AutomatRPA\v2\agent.exe", "--agent-pipe", "fake-agent");

        Assert.Equal((0, string.Empty), (code, error));
        Assert.Equal(
        [
            @"binary C:\Program Files\AutomatRPA\v2\agent.exe",
            "agent: agent drain start --wait-min 60 --agent-pipe fake-agent",
            @"replace AutomatRpaAgent C:\Program Files\AutomatRPA\v2\agent.exe",
            "start AutomatRpaAgent",
        ], server.Steps);
        Assert.Contains("takes work again", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("update", "core", "--binary", "core.exe")]
    [InlineData("update", "agent", "--binary", "agent.exe", "--backup-out", "b.zip")]
    [InlineData("update", "core", "--binary", "core.exe", "--backup-out", "b.zip", "--drain-wait-min", "5")]
    [InlineData("update", "agent", "--binary", "agent.exe", "--drain-wait-min", "0")]
    [InlineData("update", "agent")]
    [InlineData("update", "both", "--binary", "x.exe")]
    [InlineData("update", "agent", "--binary", "a.exe", "--unknown")]
    public void RNF_010_a_wrong_update_command_line_shows_the_usage(params string[] args)
    {
        Assert.Equal(64, Update(_ => 0, args).Code);
        Assert.Empty(server.Steps);
    }

    [Fact]
    public void RNF_010_an_update_that_windows_refuses_says_so()
    {
        server.Refuse = true;
        var (code, _, error) = Update(_ => 0, "update", "agent", "--binary", @"C:\arp\agent.exe");

        Assert.Equal(1, code);
        Assert.Contains("the update stopped", error, StringComparison.Ordinal);
        Assert.Null(UpdateCommands.TryRun(["install", "core"], null, TextWriter.Null, TextWriter.Null, server));
    }

    [Fact]
    public void RNF_018_the_usage_puts_every_command_on_a_line_of_its_own()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(64, CliHost::AutomatRpa.Cli.Program.Run(["no-such-command"], TextReader.Null, output, error));
        var lines = error.ToString().Split('\n');
        foreach (var command in new[] { "flow publish", "step-type publish", "install core", "update core", "admin status", "slot status" })
        {
            Assert.Contains(lines, line => line.TrimStart().StartsWith("automatrpa " + command, StringComparison.Ordinal));
        }
    }

    private sealed class Recorder : IServerInstaller
    {
        public List<string> Steps { get; } = [];

        public bool RotationFails { get; set; }

        public bool Refuse { get; set; }

        public string? BinaryRefused { get; set; }

        public string? BinaryProblem(string executable)
        {
            Steps.Add($"binary {executable}");
            return BinaryRefused;
        }

        public void GrantTraverse(string path, IReadOnlyCollection<string> slotSids) => Steps.Add($"traverse {path} {string.Join(',', slotSids)}");

        public void RevokeServiceRights(string name) => Steps.Add($"revoke {name}");

        public string InstallService(string name, string displayName, string description, string executable, IReadOnlyList<string> arguments)
        {
            if (Refuse)
            {
                throw new UnauthorizedAccessException("access denied");
            }

            Steps.Add($"service {name} {executable} | {string.Join(' ', arguments)}");
            return "S-1-5-80-" + name;
        }

        public void SecureFolder(string path, string serviceSid) => Steps.Add($"secure {path} for {serviceSid}");

        public bool KeyExists { get; set; }

        public bool PrepareVaultKey(string keyName, string serviceSid)
        {
            Steps.Add($"vault key {keyName} for {serviceSid}");
            return !KeyExists;
        }

        public void GrantRights(string sid, IReadOnlyCollection<string> rights) => Steps.Add($"rights {sid} {string.Join(',', rights)}");

        public void AuditBlockedConnections(string agentSid) => Steps.Add($"audit blocked {agentSid}");

        public void AllowInbound(string ruleName, string description, string executable, IReadOnlyCollection<int> ports) =>
            Steps.Add($"inbound {ruleName} {string.Join(',', ports)}");

        public string ProvisionSlot(string name)
        {
            Steps.Add($"slot {name}");
            return "S-1-5-21-" + name;
        }

        public void ApplySlotFirewall(IReadOnlyCollection<string> slotSids, IReadOnlyCollection<IPAddress> allowed) =>
            Steps.Add($"slot firewall {string.Join(',', slotSids)} allow {string.Join(',', allowed)}");

        public void Start(string name) => Steps.Add($"start {name}");

        public void Uninstall(string name) => Steps.Add($"uninstall {name}");

        public void RemoveInbound(string ruleName) => Steps.Add($"remove inbound {ruleName}");

        public void ReplaceBinary(string name, string executable)
        {
            if (Refuse)
            {
                throw new System.ComponentModel.Win32Exception(5, "access denied");
            }

            Steps.Add($"replace {name} {executable}");
        }

        public void SetMaintenance(string name, bool enabled) => Steps.Add($"maintenance {name} {(enabled ? "on" : "off")}");

        public IReadOnlyCollection<int>? InboundPorts(string ruleName) => [8443, 7443];

        public string? ServiceCommandLine(string name) => null;

        public string? ServiceState(string name) => null;

        public string ServiceSid(string name) => "S-1-5-80-" + name;

        public void StopService(string name) => Steps.Add($"stop {name}");

        public void SetServiceCommandLine(string name, string commandLine) => Steps.Add($"command line {name} {commandLine}");

        public void RemoveSlotFirewall() => Steps.Add("remove slot firewall");

        public void RemoveSlot(string name) => Steps.Add($"remove slot {name}");

        public int RotateSlotPassword(string slot, TextWriter output, TextWriter errors)
        {
            Steps.Add($"rotate {slot}");
            return RotationFails ? 1 : 0;
        }
    }
}
