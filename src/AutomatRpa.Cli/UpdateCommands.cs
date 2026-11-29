using System.ComponentModel;
using System.Security.Principal;

namespace AutomatRpa.Cli;

/// <summary>The update of an installed core or agent (RNF-010, provisional DEC-149), on its server, in an elevated
/// terminal. The core: a backup through its own channel to a new file first (DEC-145), then the service points at
/// the new binary and starts again, and the new core migrates its databases forward on start; the way back is that
/// backup's restore. The agent: a local drain first, so no attempt is cut (its attempts finish and their results
/// reach the core), then the same swap; the steps waiting meanwhile run after the restart. The data, the keys, the
/// arguments and the account of each service stay as they are.</summary>
public static class UpdateCommands
{
    /// <summary>The help lines.</summary>
    public const string Help = """
          automatrpa update core --binary <new automatrpa-core.exe> --backup-out <new file>
            (a backup of the installation first, then the new binary; the core migrates on start, forward only; the
             way back is that backup's restore)
          automatrpa update agent --binary <new automatrpa-agent.exe> [--drain-wait-min <n>]
            (drains the agent first, 60 minutes at most by default; if attempts remain, nothing is changed)
          automatrpa maintenance on | off
            (restarts the core service in maintenance mode, for a restore or the TLS certificate of a restored
             installation, or back to normal operation, which applies a staged restore)
        """;

    private const uint DefaultDrainMinutes = 60;

    /// <summary>Runs <paramref name="args"/> when it is an update command; null otherwise.</summary>
    /// <param name="args">The command line.</param>
    /// <param name="input">The standard input.</param>
    /// <param name="output">The standard output.</param>
    /// <param name="error">The standard error.</param>
    /// <param name="installer">The services and firewall; null takes Windows'.</param>
    /// <param name="admin">Runs a command of the core's channel; null takes <see cref="AdminCommands"/>.</param>
    /// <param name="agent">Runs a command of the agent's channel; null takes <see cref="AgentAdminCommands"/>.</param>
    public static int? TryRun(string[] args, TextReader? input, TextWriter output, TextWriter error, IServerInstaller? installer = null,
        Func<string[], int>? admin = null, Func<string[], int>? agent = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args is ["maintenance", ..])
        {
            return Maintenance(args, input, output, error, installer, admin);
        }

        if (args is not ["update", ..])
        {
            return null;
        }

        string? binary = null;
        string? backup = null;
        uint? drain = null;
        var channel = new List<string>();
        for (var i = 2; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--binary" when value is not null && binary is null:
                    binary = value;
                    break;
                case "--backup-out" when value is not null && backup is null:
                    backup = value;
                    break;
                case "--drain-wait-min" when uint.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes)
                    && minutes is > 0 and <= 24 * 60 && drain is null:
                    drain = minutes;
                    break;
                case "--admin-socket" or "--admin-pipe" or "--core-service" or "--agent-socket" or "--agent-pipe" or "--agent-service" when value is not null:
                    channel.Add(args[i]);
                    channel.Add(value);
                    break;
                default:
                    return Program.Usage;
            }

            i++;
        }

        var target = args.Length > 1 ? args[1] : null;
        if (binary is null || (target == "core" ? backup is null || drain is not null : target != "agent" || backup is not null))
        {
            error.WriteLine(Help);
            return Program.Usage;
        }

        installer ??= OperatingSystem.IsWindows() ? new InstallCommands.WindowsServerInstaller() : null;
        if (installer is null)
        {
            error.WriteLine("an update replaces the binary of a Windows service: it runs on the Windows server only");
            return AdminCommands.Unavailable;
        }

        admin ??= command => AdminCommands.TryRun(command, input, output, error, null) ?? Program.Usage;
        agent ??= command => AgentAdminCommands.TryRun(command, output, error, input: input) ?? Program.Usage;
        try
        {
            return target == "core"
                ? UpdateCore(binary, backup!, channel, installer, admin, output, error)
                : UpdateAgent(binary, drain ?? DefaultDrainMinutes, channel, installer, agent, output, error);
        }
        catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or IOException or TimeoutException or InvalidOperationException
            or System.Runtime.InteropServices.COMException or IdentityNotMappedException)
        {
            error.WriteLine($"the update stopped: {e.Message} (run the terminal as administrator)");
            return AdminCommands.Failed;
        }
    }

    /// <summary><c>maintenance on | off</c> (ADR-013 rule 7, DEC-159): the core service restarts with or without
    /// <c>--maintenance</c>. The CLI talks only to the service's own process (rule 5), so this is how a restore,
    /// and the TLS certificate of a restored installation, reach a core in maintenance mode on Windows.</summary>
    private static int Maintenance(string[] args, TextReader? input, TextWriter output, TextWriter error, IServerInstaller? installer,
        Func<string[], int>? admin)
    {
        var channel = new List<string>();
        for (var i = 2; i < args.Length; i += 2)
        {
            if (args[i] is not ("--admin-socket" or "--admin-pipe" or "--core-service") || i + 1 >= args.Length)
            {
                error.WriteLine(Help);
                return Program.Usage;
            }

            channel.Add(args[i]);
            channel.Add(args[i + 1]);
        }

        if (args.Length < 2 || args[1] is not ("on" or "off"))
        {
            error.WriteLine(Help);
            return Program.Usage;
        }

        installer ??= OperatingSystem.IsWindows() ? new InstallCommands.WindowsServerInstaller() : null;
        if (installer is null)
        {
            error.WriteLine("maintenance restarts the core's Windows service: on Linux, start the core with --maintenance");
            return AdminCommands.Unavailable;
        }

        admin ??= command => AdminCommands.TryRun(command, input, output, error, null) ?? Program.Usage;
        var on = args[1] == "on";
        try
        {
            installer.SetMaintenance(InstallCommands.CoreService, on);
            installer.Start(InstallCommands.CoreService);
        }
        catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or TimeoutException or InvalidOperationException)
        {
            error.WriteLine($"the core service did not restart: {e.Message} (run the terminal as administrator)");
            return AdminCommands.Failed;
        }

        output.WriteLine(on
            ? $"service {InstallCommands.CoreService} runs in maintenance mode: it serves this channel only; 'automatrpa maintenance off' when done"
            : $"service {InstallCommands.CoreService} runs normally; a staged restore was applied as it started");
        return admin(["admin", "status", .. CoreChannel(channel)]);
    }

    private static int UpdateCore(string binary, string backup, List<string> channel, IServerInstaller installer, Func<string[], int> admin,
        TextWriter output, TextWriter error)
    {
        if (installer.BinaryProblem(binary) is { } problem)
        {
            error.WriteLine($"the core's new binary must be in a folder only administrators can change, such as Program Files: {problem}");
            return AdminCommands.Failed;
        }

        // RNF-010: no migration without a backup of what it migrates. The core must be running to make it.
        string[] coreChannel = [.. CoreChannel(channel)];
        if (admin(["backup", "create", "--out", backup, .. coreChannel]) is var made && made != Program.Ok)
        {
            error.WriteLine("no backup, no update: the core was left as it was");
            return made;
        }

        installer.ReplaceBinary(InstallCommands.CoreService, binary);
        // The inbound rule names the executable: it follows the new one, with its ports.
        if (installer.InboundPorts(InstallCommands.CoreRule) is { Count: > 0 } ports)
        {
            installer.AllowInbound(InstallCommands.CoreRule, "AutomatRPA core: public API and agent channel (DEC-115).", binary, ports);
        }

        installer.Start(InstallCommands.CoreService);
        output.WriteLine($"service {InstallCommands.CoreService} runs {Path.GetFullPath(binary)}; its databases migrated on start");
        output.WriteLine($"to go back: 'automatrpa maintenance on', restore {Path.GetFullPath(backup)}, then install the previous binary again (docs/operations/installation.md)");
        return admin(["admin", "status", .. coreChannel]);
    }

    private static int UpdateAgent(string binary, uint drainMinutes, List<string> channel, IServerInstaller installer, Func<string[], int> agent,
        TextWriter output, TextWriter error)
    {
        if (installer.BinaryProblem(binary) is { } problem)
        {
            error.WriteLine($"the agent's new binary must be in a folder only administrators can change, such as Program Files: {problem}");
            return AdminCommands.Failed;
        }

        string[] agentChannel = [.. AgentChannel(channel)];
        var drained = agent(["agent", "drain", "start", "--wait-min", drainMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture), .. agentChannel]);
        if (drained != Program.Ok)
        {
            error.WriteLine("the agent was not drained: it was left as it was");
            return drained;
        }

        installer.ReplaceBinary(InstallCommands.AgentService, binary);
        installer.Start(InstallCommands.AgentService);
        output.WriteLine($"service {InstallCommands.AgentService} runs {Path.GetFullPath(binary)} and takes work again");
        return Program.Ok;
    }

    private static IEnumerable<string> CoreChannel(List<string> channel) => Pairs(channel, "--admin-socket", "--admin-pipe", "--core-service");

    private static IEnumerable<string> AgentChannel(List<string> channel) => Pairs(channel, "--agent-socket", "--agent-pipe", "--agent-service");

    private static IEnumerable<string> Pairs(List<string> channel, params string[] names)
    {
        for (var i = 0; i + 1 < channel.Count; i += 2)
        {
            if (names.Contains(channel[i]))
            {
                yield return channel[i];
                yield return channel[i + 1];
            }
        }
    }
}
