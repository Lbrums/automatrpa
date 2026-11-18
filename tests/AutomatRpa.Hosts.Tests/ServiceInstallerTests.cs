extern alias CliHost;

using System.Security.AccessControl;
using System.Security.Principal;
using AutomatRpa.Platform.Windows;
using InstallCommands = CliHost::AutomatRpa.Cli.InstallCommands;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The minimal installer of M3 on a real Windows Server (RNF-010, part; DEC-115; ADR-006 rules 1, 2 and
/// 8; ADR-012 rule 8; DEC-96, DEC-97): <c>automatrpa install core</c> and <c>install agent</c> register the real
/// hosts as services under their virtual accounts, the services start and serve their channels, the folders and
/// rules are as the ADRs say, the agent's copy of each slot password goes through the agent's own pipe, and
/// <c>uninstall</c> removes them. The hosts are copied under Program Files, where a virtual account can read
/// them. Windows Server as an elevated administrator (the CI runners are); it changes the machine, so it runs
/// only there, with <c>ARP_INSTALL_TESTS=required</c> or on a CI runner.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ServiceInstallerTests : IDisposable
{
    private readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AutomatRpaTest-" + Guid.NewGuid().ToString("N")[..8]);

    private bool installed;

    public void Dispose()
    {
        if (OperatingSystem.IsWindows() && installed)
        {
            using var sink = new StringWriter();
            InstallCommands.TryRun(["uninstall", "agent", "--remove-slots", "--slots", "1", "--slot-prefix", "arpi-"], sink, sink);
            InstallCommands.TryRun(["uninstall", "core"], sink, sink);
        }

        // The service's process may hold its files for a moment after it reported STOPPED.
        for (var attempt = 0; Directory.Exists(root); attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception e) when ((e is UnauthorizedAccessException or IOException) && attempt < 60)
            {
                Thread.Sleep(500);
            }
        }
    }

    /// <summary>On a CI runner, or on a disposable server with ARP_INSTALL_TESTS=required; never over an
    /// installation that is already there, which the cleanup would remove.</summary>
    private bool Enabled()
    {
        if (!OperatingSystem.IsWindows()
            || (Environment.GetEnvironmentVariable("ARP_INSTALL_TESTS") != "required" && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"))
        {
            return false;
        }

        Assert.SkipWhen(ServiceInstaller.State(InstallCommands.CoreService) is not null || ServiceInstaller.State(InstallCommands.AgentService) is not null,
            "an AutomatRPA service is installed on this server: the test does not touch it");
        installed = true;
        return true;
    }

    private string Install()
    {
        // The hosts and their dependencies, as the test output holds them.
        var bin = Path.Combine(root, "bin");
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(bin, Path.GetRelativePath(AppContext.BaseDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return bin;
    }

    private static (int Code, string Output, string Error) Cli(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = InstallCommands.TryRun(args, output, error) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task DEC_115_the_core_runs_as_a_service_under_its_virtual_account_with_a_protected_data_folder()
    {
        if (!Enabled())
        {
            Assert.Skip("installs Windows services: Windows CI runners, or ARP_INSTALL_TESTS=required on a disposable Windows Server");
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var bin = Install();
        var data = Path.Combine(root, "core data");
        var (code, output, error) = Cli("install", "core", "--binary", Path.Combine(bin, "AutomatRpa.Core.Host.exe"), "--data", data);

        Assert.True(code == 0, $"install core: {code}\n{output}\n{error}");
        Assert.Equal("running", ServiceInstaller.State(InstallCommands.CoreService));
        var sid = ServiceInstaller.Sid(InstallCommands.CoreService);
        Assert.StartsWith("S-1-5-80-", sid.Value, StringComparison.Ordinal);

        // The core serves its local administration channel from the service's process (ADR-013, rule 5) and
        // writes its data, which only SYSTEM, the administrators and its own account can reach (ADR-012 rule 8).
        var process = WaitFor(() => File.Exists(@"\\.\pipe\" + AdminPipe.Name("setup")) ? AdminPipe.ServiceProcessId(InstallCommands.CoreService) : null);
        Assert.NotNull(process);
        using (var pipe = await AdminPipe.ConnectAsync(AdminPipe.Name("setup"), process.Value, TestContext.Current.CancellationToken))
        {
            Assert.True(pipe.IsConnected, "the pipe's server is the service's process");
        }

        Assert.True(File.Exists(Path.Combine(data, "logs", "core.log")), "the service writes its log in the data folder");
        Assert.NotEmpty(WaitFor(() => Directory.EnumerateFileSystemEntries(data).Any() ? "written" : null) ?? string.Empty);
        var (rules, isProtected) = InstallationFolders.Read(data);
        Assert.True(isProtected);
        Assert.Equal(
            new HashSet<string> { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value, sid.Value },
            rules.Select(r => r.Account.Value).ToHashSet());
        Assert.Contains(rules, r => r.Account == sid && r.Rights.HasFlag(FileSystemRights.Modify) && !r.Rights.HasFlag(FileSystemRights.ChangePermissions));
        Assert.Equal("7443,8443", InboundFirewall.Ports(InstallCommands.CoreRule));

        Assert.Equal(0, Cli("uninstall", "core").Code);
        Assert.Null(ServiceInstaller.State(InstallCommands.CoreService));
        Assert.Null(InboundFirewall.Ports(InstallCommands.CoreRule));
        Assert.True(Directory.Exists(data));
    }

    [Fact]
    public void DEC_115_the_agent_service_takes_its_slot_passwords_through_its_pipe_and_waits_for_the_enrollment()
    {
        if (!Enabled())
        {
            Assert.Skip("installs Windows services: Windows CI runners, or ARP_INSTALL_TESTS=required on a disposable Windows Server");
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var bin = Install();
        var state = Path.Combine(root, "agent state");
        var (code, output, error) = Cli("install", "agent", "--binary", Path.Combine(bin, "AutomatRpa.Agent.exe"), "--slots", "1", "--slot-prefix", "arpi-",
            "--state", state, "--allow", "192.0.2.10");

        Assert.True(code == 0, $"install agent: {code}\n{output}\n{error}");
        Assert.Contains("slot 'arpi-1': password rotated", output, StringComparison.Ordinal);
        // Not enrolled: the service keeps running, serving its channel, and runs no attempt (DEC-115).
        Assert.Equal("running", ServiceInstaller.State(InstallCommands.AgentService));
        var status = Cli2("slot", "status");
        Assert.True(status.Code == 0, status.Error);
        Assert.Contains("slot arpi-1: ok", status.Output, StringComparison.Ordinal);
        // The slot egress rule names the slot (DEC-96).
        var slot = (SecurityIdentifier)new NTAccount(Environment.MachineName, "arpi-1").Translate(typeof(SecurityIdentifier));
        Assert.Null(SlotFirewall.Verify([slot]));
        Assert.True(InstallationFolders.Read(state).Protected);
        Assert.Contains("the agent is not enrolled", WaitFor(() => ReadShared(Path.Combine(state, "logs", "agent.log")) is { } text && text.Contains("not enrolled", StringComparison.Ordinal) ? text : null) ?? string.Empty,
            StringComparison.Ordinal);

        // Installing again over the same state (an upgrade, a new --allow) keeps the agent working: the service is
        // stopped, reconfigured and started, and the slots get a new password through the agent again.
        var again = Cli("install", "agent", "--binary", Path.Combine(bin, "AutomatRpa.Agent.exe"), "--slots", "1", "--slot-prefix", "arpi-",
            "--state", state, "--allow", "192.0.2.11");
        Assert.True(again.Code == 0, $"install agent again: {again.Code}\n{again.Output}\n{again.Error}");
        Assert.Equal("running", ServiceInstaller.State(InstallCommands.AgentService));
        Assert.Contains("slot arpi-1: ok", Cli2("slot", "status").Output, StringComparison.Ordinal);

        Assert.Equal(0, Cli("uninstall", "agent", "--remove-slots", "--slots", "1", "--slot-prefix", "arpi-").Code);
        Assert.Null(ServiceInstaller.State(InstallCommands.AgentService));
        Assert.Throws<IdentityNotMappedException>(() => new NTAccount(Environment.MachineName, "arpi-1").Translate(typeof(SecurityIdentifier)));
    }

    private static (int Code, string Output, string Error) Cli2(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = CliHost::AutomatRpa.Cli.AgentAdminCommands.TryRun(args, output, error) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    private static string? ReadShared(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return new StreamReader(stream).ReadToEnd();
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static T? WaitFor<T>(Func<T?> probe)
    {
        var until = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            if (probe() is { } value)
            {
                return value;
            }

            if (DateTime.UtcNow > until)
            {
                return default;
            }

            Thread.Sleep(250);
        }
    }
}
