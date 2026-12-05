extern alias CliHost;

using System.Net;
using InstallerCommands = CliHost::AutomatRpa.Cli.InstallerCommands;
using InstallerContext = CliHost::AutomatRpa.Cli.InstallerContext;
using IServerInstaller = CliHost::AutomatRpa.Cli.IServerInstaller;
using CommandLine = CliHost::AutomatRpa.Cli.ServiceCommandLine;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The steps the Windows Installer packages run (RNF-010, ADR-014): a first install, a repair and an upgrade
/// that keeps the service's settings, the copy of the core's data before an upgrade, the drain of the agent, the
/// rollback of a failed transaction and the removal, with a recording fake of the server and real folders for the
/// data. The packages themselves run on the Windows CI (installer/tests).</summary>
public sealed class CliInstallerTests : IDisposable
{
    private const string OldCore = @"C:\Program Files\AutomatRPA\1.1.0\core\AutomatRpa.Core.Host.exe";
    private const string NewCore = @"C:\Program Files\AutomatRPA\1.2.0\core\AutomatRpa.Core.Host.exe";
    private const string OldAgent = @"C:\Program Files\AutomatRPA\1.1.0\agent\AutomatRpa.Agent.exe";
    private const string NewAgent = @"C:\Program Files\AutomatRPA\1.2.0\agent\AutomatRpa.Agent.exe";
    private const string NewPython = @"C:\Program Files\AutomatRPA\1.2.0\python\python.exe";

    private readonly string root = Directory.CreateTempSubdirectory("arp-installer-").FullName;
    private readonly Server server = new();
    private readonly List<string> channel = [];
    private int adminFailures;
    private bool drainFails;
    private long? freeBytes;
    private readonly HashSet<int> busyPorts = [];

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string Data => Path.Combine(root, "core data");

    private (int Code, string Output, string Error) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var context = new InstallerContext(server, Path.Combine(root, "installer"),
            command =>
            {
                channel.Add("core " + string.Join(' ', command));
                return adminFailures-- > 0 ? 69 : 0;
            },
            command =>
            {
                channel.Add("agent " + string.Join(' ', command));
                return drainFails ? 1 : 0;
            })
        {
            HealthTimeout = TimeSpan.FromMilliseconds(300),
            HealthInterval = TimeSpan.FromMilliseconds(10),
            FreeBytes = _ => freeBytes,
            PortFree = port => !busyPorts.Contains(port),
            Protect = path => server.Steps.Add($"protect {Path.GetFileName(path)}"),
        };
        var code = InstallerCommands.TryRun(args, output, error, context) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    private void CoreInstalled(string program, params string[] extra)
    {
        server.Services["AutomatRpaCore"] = CommandLine.Format(
            [program, "run", "--service", "--data", Data, "--api-endpoint", "0.0.0.0:9443", "--agent-endpoint", "0.0.0.0:9444", .. extra]);
        server.States["AutomatRpaCore"] = "running";
        Directory.CreateDirectory(Path.Combine(Data, "logs"));
        File.WriteAllText(Path.Combine(Data, "platform.db"), "before");
        File.WriteAllText(Path.Combine(Data, "logs", "core.log"), "log");
    }

    [Fact]
    public void RNF_010_a_first_install_registers_the_core_waits_for_its_channel_and_the_commit_ends_the_journal()
    {
        adminFailures = 2;
        var (code, output, error) = Run("installer", "configure", "core", "--binary", NewCore, "--api-port", "8443");

        Assert.Equal((0, string.Empty), (code, error));
        Assert.Contains(server.Steps, s => s.StartsWith($"service AutomatRpaCore {NewCore} | run --service --data ", StringComparison.Ordinal)
            && s.EndsWith("--api-endpoint 0.0.0.0:8443 --agent-endpoint 0.0.0.0:7443", StringComparison.Ordinal));
        Assert.Equal("start AutomatRpaCore", server.Steps[^1]);
        Assert.Equal(3, channel.Count(c => c == "core admin status"));
        Assert.Contains("next: the initial setup", output, StringComparison.Ordinal);
        Assert.Contains("protect installer", server.Steps);
        Assert.True(File.Exists(Path.Combine(root, "installer", "core", "journal.json")));

        Assert.Equal(0, Run("installer", "commit", "core").Code);
        Assert.False(File.Exists(Path.Combine(root, "installer", "core", "journal.json")));
        Assert.Contains("nothing to roll back", Run("installer", "rollback", "core").Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RNF_010_a_first_install_on_a_busy_port_stops_before_anything_changes()
    {
        busyPorts.Add(7443);
        var (code, _, error) = Run("installer", "configure", "core", "--binary", NewCore, "--api-port", "");

        Assert.Equal(1, code);
        Assert.Contains("the port 7443 is in use by another program", error, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Steps, s => s.StartsWith("service ", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(root, "installer", "core", "journal.json")));
    }

    [Fact]
    public void RNF_010_an_empty_port_from_the_package_keeps_the_port_the_service_runs_with()
    {
        CoreInstalled(OldCore);
        busyPorts.Add(8443);
        var (code, _, error) = Run("installer", "configure", "core", "--binary", NewCore, "--api-port", "", "--agent-port", "", "--data", "");

        Assert.Equal((0, string.Empty), (code, error));
        Assert.Contains($"service AutomatRpaCore {NewCore} | run --service --data {Data} --api-endpoint 0.0.0.0:9443 --agent-endpoint 0.0.0.0:9444", server.Steps);
    }

    [Fact]
    public void RNF_010_the_ports_and_folder_of_the_installed_core_win_over_the_package_defaults()
    {
        CoreInstalled(OldCore);
        var (code, _, error) = Run("installer", "configure", "core", "--binary", NewCore, "--api-port", "8443", "--agent-port", "7443", "--data", @"D:\other");

        Assert.Equal((0, string.Empty), (code, error));
        Assert.Contains($"service AutomatRpaCore {NewCore} | run --service --data {Data} --api-endpoint 0.0.0.0:9443 --agent-endpoint 0.0.0.0:9444", server.Steps);
    }

    [Fact]
    public void RNF_010_an_upgrade_onto_a_port_taken_while_the_core_was_stopped_fails_for_the_rollback()
    {
        CoreInstalled(OldCore);
        busyPorts.Add(9444);
        var (code, _, error) = Run("installer", "configure", "core", "--binary", NewCore);

        Assert.Equal(1, code);
        Assert.Contains("the port 9444 is in use", error, StringComparison.Ordinal);
        Assert.Contains("stop AutomatRpaCore", server.Steps);
        Assert.DoesNotContain(server.Steps, s => s.StartsWith("service ", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(root, "installer", "core", "journal.json")));
    }

    [Fact]
    public void RNF_010_a_binary_the_service_cannot_run_fails_the_core_and_the_agent_for_the_rollback()
    {
        server.Problem = "not a program";
        var core = Run("installer", "configure", "core", "--binary", NewCore);
        var agent = Run("installer", "configure", "agent", "--binary", NewAgent, "--slots", "2");

        Assert.NotEqual(0, core.Code);
        Assert.Contains("the core service was not configured", core.Error, StringComparison.Ordinal);
        Assert.NotEqual(0, agent.Code);
        Assert.Contains("the agent service was not configured", agent.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void RNF_010_the_port_check_sees_a_port_another_program_listens_on()
    {
        var context = new InstallerContext(server, root, _ => 0, _ => 0);
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            Assert.False(context.PortFree(port));
        }
        finally
        {
            listener.Stop();
        }

        Assert.True(context.PortFree(port));
    }

    [Fact]
    public void RNF_010_the_context_of_this_server_keeps_its_journal_under_the_common_application_data_and_protects_folders()
    {
        var context = InstallerContext.Windows(TextWriter.Null, TextWriter.Null);
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutomatRpa", "installer"),
            context.Root);
        var folder = Path.Combine(root, "protected");
        Directory.CreateDirectory(folder);
        context.Protect(folder);
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void RNF_010_the_installer_commands_run_only_on_windows_without_a_context()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "on Windows the real context would act on this machine");
        using var error = new StringWriter();
        Assert.Equal(69, InstallerCommands.TryRun(["installer", "configure", "core", "--binary", NewCore], TextWriter.Null, error));
        Assert.Contains("runs on the Windows server only", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void RNF_010_an_upgrade_keeps_the_data_folder_ports_and_run_limit_of_the_service_and_copies_the_data_first()
    {
        CoreInstalled(OldCore, "--run-limit", "12");
        // The packages pass every option: an empty one is not given.
        var (code, output, error) = Run("installer", "configure", "core", "--binary", NewCore, "--data", string.Empty, "--api-port", string.Empty);

        Assert.Equal((0, string.Empty), (code, error));
        var stop = server.Steps.IndexOf("stop AutomatRpaCore");
        var install = server.Steps.FindIndex(s => s.StartsWith("service AutomatRpaCore", StringComparison.Ordinal));
        Assert.True(stop >= 0 && stop < install, string.Join('\n', server.Steps));
        Assert.Equal($"service AutomatRpaCore {NewCore} | run --service --data {Data} --api-endpoint 0.0.0.0:9443 --agent-endpoint 0.0.0.0:9444 --run-limit 12",
            server.Steps[install]);
        Assert.Contains("inbound AutomatRPA core 9443,9444", server.Steps);
        var snapshot = Path.Combine(root, "installer", "core", "data-before-upgrade");
        Assert.Equal("before", File.ReadAllText(Path.Combine(snapshot, "platform.db")));
        Assert.Equal("log", File.ReadAllText(Path.Combine(snapshot, "logs", "core.log")));
        Assert.Contains("protect data-before-upgrade", server.Steps);
        Assert.Contains($"upgraded from {OldCore}", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RNF_010_a_failed_upgrade_rolls_back_to_the_previous_binary_and_the_data_as_it_was()
    {
        CoreInstalled(OldCore);
        var before = server.Services["AutomatRpaCore"];
        adminFailures = int.MaxValue;
        var (code, _, error) = Run("installer", "configure", "core", "--binary", NewCore);
        Assert.Equal(1, code);
        Assert.Contains("did not answer on its local channel", error, StringComparison.Ordinal);

        // The new core migrated the data before it failed.
        File.WriteAllText(Path.Combine(Data, "platform.db"), "migrated");
        server.Steps.Clear();
        var rollback = Run("installer", "rollback", "core");

        Assert.Equal((0, string.Empty), (rollback.Code, rollback.Error));
        Assert.Equal("before", File.ReadAllText(Path.Combine(Data, "platform.db")));
        Assert.False(Directory.Exists(Path.Combine(root, "installer", "core", "data-before-upgrade")));
        Assert.Equal(
        [
            "stop AutomatRpaCore",
            $"secure {Data} for S-1-5-80-AutomatRpaCore",
            $"command line AutomatRpaCore {before}",
            "inbound AutomatRPA core 9443,9444",
            "start AutomatRpaCore",
        ], server.Steps);
        Assert.Equal(before, server.Services["AutomatRpaCore"]);
        Assert.Contains("nothing to roll back", Run("installer", "rollback", "core").Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RNF_010_an_upgrade_interrupted_before_its_rollback_is_put_back_by_the_next_run_first()
    {
        CoreInstalled(OldCore);
        var before = server.Services["AutomatRpaCore"];
        adminFailures = int.MaxValue;
        Assert.Equal(1, Run("installer", "configure", "core", "--binary", NewCore).Code);
        // The power went off: no rollback ran, and the new core had migrated the data.
        File.WriteAllText(Path.Combine(Data, "platform.db"), "migrated");
        adminFailures = 0;
        server.Steps.Clear();

        var (code, output, _) = Run("installer", "configure", "core", "--binary", NewCore);

        Assert.Equal(0, code);
        Assert.Contains("did not finish: putting it back first", output, StringComparison.Ordinal);
        Assert.Equal($"command line AutomatRpaCore {before}", server.Steps[2]);
        // The second upgrade copied the data as it was before the first one.
        Assert.Equal("before", File.ReadAllText(Path.Combine(root, "installer", "core", "data-before-upgrade", "platform.db")));
        Assert.Equal(0, Run("installer", "commit", "core").Code);
        Assert.False(Directory.Exists(Path.Combine(root, "installer", "core", "data-before-upgrade")));
    }

    [Fact]
    public void RNF_010_the_rollback_of_a_first_install_removes_the_service_and_its_rule()
    {
        Assert.Equal(0, Run("installer", "configure", "core", "--binary", NewCore).Code);
        server.Steps.Clear();

        Assert.Equal(0, Run("installer", "rollback", "core").Code);
        Assert.Equal(["revoke AutomatRpaCore", "uninstall AutomatRpaCore", "remove inbound AutomatRPA core"], server.Steps);
    }

    [Fact]
    public void RNF_010_a_repair_runs_the_same_binary_again_without_a_copy_of_the_data()
    {
        CoreInstalled(NewCore);
        var (code, output, _) = Run("installer", "configure", "core", "--binary", NewCore.ToUpperInvariant());

        Assert.Equal(0, code);
        Assert.Contains("repaired", output, StringComparison.Ordinal);
        Assert.Contains("stop AutomatRpaCore", server.Steps);
        Assert.False(Directory.Exists(Path.Combine(root, "installer", "core", "data-before-upgrade")));
    }

    [Fact]
    public void RNF_010_an_upgrade_stops_before_anything_changes_when_the_volume_has_no_room_for_the_copy_or_the_core_is_in_maintenance()
    {
        CoreInstalled(OldCore);
        freeBytes = 1024;
        var (code, _, error) = Run("installer", "configure", "core", "--binary", NewCore);
        Assert.Equal(1, code);
        Assert.Contains("MiB free", error, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Steps, s => s.StartsWith("service ", StringComparison.Ordinal));
        // The service was stopped for the copy: the rollback starts it again with its command line.
        var before = server.Services["AutomatRpaCore"];
        server.Steps.Clear();
        Assert.Equal(0, Run("installer", "rollback", "core").Code);
        Assert.Equal(["stop AutomatRpaCore", $"command line AutomatRpaCore {before}", "inbound AutomatRPA core 9443,9444", "start AutomatRpaCore"], server.Steps);

        freeBytes = null;
        server.Steps.Clear();
        CoreInstalled(OldCore, "--maintenance");
        (code, _, error) = Run("installer", "configure", "core", "--binary", NewCore);
        Assert.Equal(1, code);
        Assert.Contains("maintenance mode", error, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Steps, s => !s.StartsWith("protect", StringComparison.Ordinal));
    }

    [Fact]
    public void RNF_010_DEC_149_an_agent_upgrade_drains_first_and_keeps_its_state_slots_and_interpreter()
    {
        server.Services["AutomatRpaAgent"] = CommandLine.Format(
            [OldAgent, "run", "--service", "--state", @"D:\arp agent", "--slot-account", "robot-1", "--slot-account", "robot-2", "--slot-account", "robot-3",
            "--python", @"C:\Python\python.exe"]);
        server.States["AutomatRpaAgent"] = "running";
        var (code, output, error) = Run("installer", "configure", "agent", "--binary", NewAgent, "--drain-wait-min", "5");

        Assert.Equal((0, string.Empty), (code, error));
        Assert.Equal(["agent agent drain start --wait-min 5"], channel);
        Assert.Equal("stop AutomatRpaAgent", server.Steps.First(s => !s.StartsWith("protect", StringComparison.Ordinal)));
        Assert.Contains($@"service AutomatRpaAgent {NewAgent} | run --service --state D:\arp agent --slot-account robot-1 --slot-account robot-2 --slot-account robot-3 --python C:\Python\python.exe",
            server.Steps);
        Assert.Contains("rotate robot-3", server.Steps);
        Assert.Contains("takes work again", output, StringComparison.Ordinal);

        // A new interpreter from the package replaces the old one; the slots stay.
        Assert.Equal(0, Run("installer", "commit", "agent").Code);
        server.Steps.Clear();
        server.Services["AutomatRpaAgent"] = CommandLine.Format([NewAgent, "run", "--service", "--state", @"D:\arp agent", "--slot-account", "robot-1"]);
        Assert.Equal(0, Run("installer", "configure", "agent", "--binary", NewAgent, "--python", @"C:\Program Files\AutomatRPA\1.2.0\python\python.exe").Code);
        Assert.Contains(server.Steps, s => s.EndsWith(@"--slot-account robot-1 --python C:\Program Files\AutomatRPA\1.2.0\python\python.exe", StringComparison.Ordinal));
    }

    [Fact]
    public void RNF_010_an_agent_that_does_not_drain_is_left_as_it_was_and_a_new_one_gets_two_slots()
    {
        server.Services["AutomatRpaAgent"] = CommandLine.Format([OldAgent, "run", "--service", "--state", @"D:\a", "--slot-account", "arp-slot-1"]);
        server.States["AutomatRpaAgent"] = "running";
        drainFails = true;
        var (code, _, error) = Run("installer", "configure", "agent", "--binary", NewAgent);
        Assert.Equal(1, code);
        Assert.Contains("not drained", error, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Steps, s => !s.StartsWith("protect", StringComparison.Ordinal));

        server.Services.Clear();
        server.Steps.Clear();
        Assert.Equal(0, Run("installer", "configure", "agent", "--binary", NewAgent).Code);
        Assert.Contains("slot arp-slot-2", server.Steps);
        Assert.DoesNotContain("slot arp-slot-3", server.Steps);

        // Its rollback removes what it created: the service, the egress rule and the two slot accounts.
        server.Steps.Clear();
        Assert.Equal(0, Run("installer", "rollback", "agent").Code);
        Assert.Equal(["revoke AutomatRpaAgent", "uninstall AutomatRpaAgent", "remove slot firewall", "remove slot arp-slot-1", "remove slot arp-slot-2"], server.Steps);
    }

    [Fact]
    public void RNF_010_an_upgrade_keeps_the_installed_slots_and_replaces_only_the_private_python_of_the_old_version_and_odd_names_stop_it()
    {
        var oldPython = @"C:\Program Files\AutomatRPA\1.1.0\python\python.exe";
        server.Services["AutomatRpaAgent"] = CommandLine.Format([OldAgent, "run", "--service", "--slot-account", "bot-1", "--slot-account", "bot-2", "--python", oldPython]);
        Assert.Equal(0, Run("installer", "configure", "agent", "--binary", NewAgent, "--slots", "3", "--python", NewPython).Code);
        Assert.EndsWith($"--slot-account bot-1 --slot-account bot-2 --python {NewPython}", server.Steps.Single(s => s.StartsWith($"service AutomatRpaAgent {NewAgent} |", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.DoesNotContain("slot bot-3", server.Steps);
        Assert.Empty(channel);
        Assert.Equal(0, Run("installer", "commit", "agent").Code);

        server.Services["AutomatRpaAgent"] = CommandLine.Format([OldAgent, "run", "--service", "--slot-account", "alpha", "--slot-account", "beta"]);
        var (code, _, error) = Run("installer", "configure", "agent", "--binary", NewAgent);
        Assert.Equal(1, code);
        Assert.Contains("are not <prefix>1..<prefix>n", error, StringComparison.Ordinal);
    }

    [Fact]
    public void RNF_010_removing_the_agent_removes_its_slot_accounts_by_the_names_it_ran_with_and_the_core_keeps_its_data()
    {
        server.Services["AutomatRpaAgent"] = CommandLine.Format([OldAgent, "run", "--service", "--slot-account", "bot-1", "--slot-account", "bot-2"]);
        Assert.Equal(0, Run("installer", "remove", "agent").Code);
        Assert.Equal(["revoke AutomatRpaAgent", "uninstall AutomatRpaAgent", "remove slot firewall", "remove slot bot-1", "remove slot bot-2"], server.Steps);

        server.Steps.Clear();
        var (code, output, _) = Run("installer", "remove", "core");
        Assert.Equal(0, code);
        Assert.Equal(["revoke AutomatRpaCore", "uninstall AutomatRpaCore", "remove inbound AutomatRPA core"], server.Steps);
        Assert.Contains("the data folder stays", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("installer")]
    [InlineData("installer", "configure")]
    [InlineData("installer", "configure", "core")]
    [InlineData("installer", "configure", "core", "--binary")]
    [InlineData("installer", "configure", "core", "--binary", "a.exe", "--slots", "2")]
    [InlineData("installer", "configure", "agent", "--binary", "a.exe", "--drain-wait-min", "0")]
    [InlineData("installer", "configure", "agent", "--slots", "2")]
    [InlineData("installer", "rollback", "core", "--binary", "a.exe")]
    [InlineData("installer", "upgrade", "core")]
    [InlineData("installer", "configure", "core", "--binary", "a.exe", "--data", @"D:\data"" --api-port 8443")]
    public void RNF_010_a_wrong_installer_command_line_changes_nothing(params string[] args)
    {
        Assert.Equal(64, Run(args).Code);
        Assert.Empty(server.Steps);
        Assert.Null(InstallerCommands.TryRun(["install", "core"], TextWriter.Null, TextWriter.Null));
    }

    [Theory]
    [InlineData(@"C:\Program Files\AutomatRPA\core.exe")]
    [InlineData(@"D:\data with ""quotes"" and \ slashes\")]
    [InlineData(@"trailing\\")]
    [InlineData("")]
    public void RNF_010_a_service_command_line_splits_back_into_the_arguments_it_was_made_of(string argument)
    {
        var line = CommandLine.Format([@"C:\Program Files\AutomatRPA\1.2.0\core\core.exe", "run", "--data", argument, "--api-endpoint", "0.0.0.0:8443"]);
        var parsed = CommandLine.Parse(line);

        Assert.Equal(@"C:\Program Files\AutomatRPA\1.2.0\core\core.exe", parsed.Program);
        Assert.Equal(["run", "--data", argument, "--api-endpoint", "0.0.0.0:8443"], parsed.Arguments);
        Assert.Equal(argument, parsed.Value("--data"));
        Assert.Equal("8443", parsed.Port("--api-endpoint"));
        Assert.Null(parsed.Port("--agent-endpoint"));
        Assert.Equal("plain.exe", CommandLine.Parse("plain.exe").Program);
        if (OperatingSystem.IsWindows())
        {
            // The same quoting as the platform module's, which writes the services' command lines.
            Assert.Equal(AutomatRpa.Platform.Windows.ServiceInstaller.CommandLine(["a b", argument, @"c\"]), CommandLine.Format(["a b", argument, @"c\"]));
        }
    }

    private sealed class Server : IServerInstaller
    {
        public List<string> Steps { get; } = [];

        public Dictionary<string, string> Services { get; } = [];

        public Dictionary<string, string> States { get; } = [];

        public string? Problem { get; set; }

        public string? BinaryProblem(string executable) => Problem;

        public void GrantTraverse(string path, IReadOnlyCollection<string> slotSids) => Steps.Add($"traverse {path}");

        public void RevokeServiceRights(string name) => Steps.Add($"revoke {name}");

        public string InstallService(string name, string displayName, string description, string executable, IReadOnlyList<string> arguments)
        {
            Steps.Add($"service {name} {executable} | {string.Join(' ', arguments)}");
            Services[name] = CommandLine.Format([executable, .. arguments]);
            return ServiceSid(name);
        }

        public void SecureFolder(string path, string serviceSid) => Steps.Add($"secure {path} for {serviceSid}");

        public bool PrepareVaultKey(string keyName, string serviceSid) => false;

        public void GrantRights(string sid, IReadOnlyCollection<string> rights) => Steps.Add($"rights {sid}");

        public void AuditBlockedConnections(string agentSid) => Steps.Add("audit blocked");

        public void AllowInbound(string ruleName, string description, string executable, IReadOnlyCollection<int> ports) =>
            Steps.Add($"inbound {ruleName} {string.Join(',', ports)}");

        public string ProvisionSlot(string name)
        {
            Steps.Add($"slot {name}");
            return "S-1-5-21-" + name;
        }

        public void ApplySlotFirewall(IReadOnlyCollection<string> slotSids, IReadOnlyCollection<IPAddress> allowed) => Steps.Add("slot firewall");

        public void Start(string name) => Steps.Add($"start {name}");

        public void Uninstall(string name)
        {
            Steps.Add($"uninstall {name}");
            Services.Remove(name);
        }

        public void RemoveInbound(string ruleName) => Steps.Add($"remove inbound {ruleName}");

        public void RemoveSlotFirewall() => Steps.Add("remove slot firewall");

        public void RemoveSlot(string name) => Steps.Add($"remove slot {name}");

        public void ReplaceBinary(string name, string executable) => Steps.Add($"replace {name} {executable}");

        public void SetMaintenance(string name, bool enabled) => Steps.Add($"maintenance {name}");

        public IReadOnlyCollection<int>? InboundPorts(string ruleName) =>
            Services.TryGetValue("AutomatRpaCore", out var line) && CommandLine.Parse(line) is var parsed && parsed.Port("--api-endpoint") is { } api
                ? [int.Parse(api, System.Globalization.CultureInfo.InvariantCulture), int.Parse(parsed.Port("--agent-endpoint")!, System.Globalization.CultureInfo.InvariantCulture)]
                : null;

        public int RotateSlotPassword(string slot, TextWriter output, TextWriter errors)
        {
            Steps.Add($"rotate {slot}");
            return 0;
        }

        public string? ServiceCommandLine(string name) => Services.GetValueOrDefault(name);

        public string? ServiceState(string name) => Services.ContainsKey(name) ? States.GetValueOrDefault(name, "stopped") : null;

        public string ServiceSid(string name) => "S-1-5-80-" + name;

        public void StopService(string name) => Steps.Add($"stop {name}");

        public void SetServiceCommandLine(string name, string commandLine)
        {
            Steps.Add($"command line {name} {commandLine}");
            Services[name] = commandLine;
        }
    }
}
