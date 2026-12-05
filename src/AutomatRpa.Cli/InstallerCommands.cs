using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutomatRpa.Cli;

/// <summary>The steps the Windows Installer packages run on the server (RNF-010, ADR-014): <c>installer configure</c>
/// registers a service for the first time, repairs it, or upgrades it from the binary it runs to the one the package
/// installed; <c>installer rollback</c> undoes the last configure when the package's transaction fails;
/// <c>installer commit</c> ends it; <c>installer remove</c> removes the service when the product is uninstalled. The
/// service's own registration is the source of truth: an upgrade keeps its data folder, ports, run limit, slots and
/// interpreter unless the package names new ones. Before the core moves to a new binary, its data folder is copied,
/// with the service stopped, so a failed upgrade goes back to the same data and the previous binary. The agent is
/// drained first, as <c>update agent</c> does (DEC-149). No secret is taken or shown.</summary>
public static class InstallerCommands
{
    /// <summary>The help lines.</summary>
    public const string Help = """
          automatrpa installer configure core --binary <automatrpa-core.exe> [--data <folder>] [--api-port <n>] [--agent-port <n>] [--run-limit <n>]
          automatrpa installer configure agent --binary <automatrpa-agent.exe> [--slots <n>] [--state <folder>] [--python <interpreter>]
                                               [--drain-wait-min <n>]
          automatrpa installer rollback | commit core | agent
          automatrpa installer remove core | agent
            (run by the AutomatRPA Windows Installer packages; an empty value is an option not given, and a folder
             never ends with a backslash; an upgrade keeps the service's settings and data, and a failed one goes back
             to the previous binary and data)
        """;

    /// <summary>The slots of a new agent when the package names none.</summary>
    public const uint DefaultSlots = 2;

    /// <summary>How long the core may take to answer on its channel after it starts.</summary>
    public static readonly TimeSpan DefaultHealthTimeout = TimeSpan.FromMinutes(3);

    private const uint DefaultDrainMinutes = 30;
    private const string Journal = "journal.json";
    private const string Snapshot = "data-before-upgrade";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Runs <paramref name="args"/> when it is an <c>installer</c> command; null otherwise.</summary>
    /// <param name="args">The command line.</param>
    /// <param name="output">The standard output.</param>
    /// <param name="error">The standard error.</param>
    /// <param name="context">The server; null takes Windows'.</param>
    public static int? TryRun(string[] args, TextWriter output, TextWriter error, InstallerContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args is not ["installer", ..])
        {
            return null;
        }

        if (args is not ["installer", "configure" or "rollback" or "commit" or "remove", "core" or "agent", ..])
        {
            error.WriteLine(Help);
            return Program.Usage;
        }

        context ??= OperatingSystem.IsWindows() ? InstallerContext.Windows(output, error) : null;
        if (context is null)
        {
            error.WriteLine("the installer configures Windows services: it runs on the Windows server only");
            return AdminCommands.Unavailable;
        }

        var core = args[2] == "core";
        var options = args[3..];
        if (args[1] != "configure" && options.Length > 0)
        {
            error.WriteLine(Help);
            return Program.Usage;
        }

        try
        {
            return args[1] switch
            {
                "configure" when core => ConfigureCore(options, context, output, error),
                "configure" => ConfigureAgent(options, context, output, error),
                "rollback" => Rollback(core, context, output, error),
                "commit" => Commit(core, context, output),
                _ => Remove(core, context, output, error),
            };
        }
        catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or IOException or TimeoutException or InvalidOperationException
            or System.Runtime.InteropServices.COMException or IdentityNotMappedException or JsonException)
        {
            error.WriteLine($"the installer step stopped: {e.Message}");
            return AdminCommands.Failed;
        }
    }

    private static int ConfigureCore(string[] args, InstallerContext context, TextWriter output, TextWriter error)
    {
        if (ParseOptions(args, ["--binary", "--data", "--api-port", "--agent-port", "--run-limit"]) is not { } options || !options.TryGetValue("--binary", out var binary))
        {
            error.WriteLine(Help);
            return Program.Usage;
        }

        var server = context.Server;
        var service = InstallCommands.CoreService;
        var work = context.WorkFolder("core");
        if (Recover(core: true, work, context, output, error) is { } recovered)
        {
            return recovered;
        }

        var current = server.ServiceCommandLine(service);
        var previous = current is null ? null : ServiceCommandLine.Parse(current);
        var install = new List<string> { "install", "core", "--binary", binary };
        AddOption(install, "--data", options, previous?.Value("--data"));
        AddOption(install, "--api-port", options, previous?.Port("--api-endpoint"));
        AddOption(install, "--agent-port", options, previous?.Port("--agent-endpoint"));
        AddOption(install, "--run-limit", options, previous?.Value("--run-limit"));
        var data = install.IndexOf("--data") is var at && at >= 0 ? install[at + 1] : InstallerContext.DefaultData("core");

        var kind = previous is null ? "install" : SamePath(previous.Program, binary) ? "repair" : "upgrade";
        var ports = new[] { Option(install, "--api-port", InstallCommands.DefaultApiPort), Option(install, "--agent-port", InstallCommands.DefaultAgentPort) };
        var journal = new InstallerJournal(kind, current, previous?.Program, null);
        if (kind == "install")
        {
            // A port another program holds would leave a core that cannot open its API after the initial setup: the
            // installation stops here, before anything changes (RNF-010).
            if (BusyPorts(ports, context, error))
            {
                return AdminCommands.Failed;
            }

            WriteJournal(work, journal);
            output.WriteLine($"installing the core service: {binary}");
        }
        else
        {
            if (previous!.Arguments.Contains("--maintenance"))
            {
                error.WriteLine("the core runs in maintenance mode: finish the restore and run 'automatrpa maintenance off' before installing over it");
                return AdminCommands.Failed;
            }

            // Written before the service stops: whatever fails from here, the rollback starts it again as it was.
            WriteJournal(work, journal);
            output.WriteLine($"stopping {service} ({kind} of {previous.Program})");
            server.StopService(service);
            if (BusyPorts(ports, context, error))
            {
                return AdminCommands.Failed;
            }

            if (kind == "upgrade")
            {
                var snapshot = Path.Combine(work, Snapshot);
                output.WriteLine($"copying the data folder {data} to {snapshot}");
                CopyFolder(data, snapshot, context);
                journal = journal with { Snapshot = snapshot, Data = data };
                WriteJournal(work, journal);
            }
        }

        var installed = InstallCommands.TryRun([.. install], output, error, server) ?? Program.Usage;
        if (installed != Program.Ok)
        {
            error.WriteLine("the core service was not configured: the package goes back to what was installed");
            return installed;
        }

        // The core answers its local channel in every state (ADR-013): the sign that it opened and migrated its data.
        if (!context.WaitHealthy(output, error))
        {
            error.WriteLine($"the core did not answer on its local channel within {context.HealthTimeout.TotalMinutes:0} minutes; see logs\\core.log in {data}");
            return AdminCommands.Failed;
        }

        output.WriteLine(kind switch
        {
            "upgrade" => $"the core was upgraded from {previous!.Program}; its data as it was before stays in {journal.Snapshot}",
            "repair" => "the core service was repaired",
            _ => "the core service runs; next: the initial setup ('automatrpa setup')",
        });
        return Program.Ok;
    }

    private static int Option(List<string> install, string name, int fallback) =>
        install.IndexOf(name) is var at && at >= 0 && int.TryParse(install[at + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : fallback;

    private static bool BusyPorts(int[] ports, InstallerContext context, TextWriter error)
    {
        var busy = ports.Where(port => !context.PortFree(port)).ToArray();
        if (busy.Length == 0)
        {
            return false;
        }

        error.WriteLine($"the port {string.Join(", ", busy)} is in use by another program: free it, or choose another port (--api-port, --agent-port), then install again");
        return true;
    }

    /// <summary>The interpreter the installed agent runs with, unless it is the private Python of the version the
    /// package replaces (<c>&lt;version&gt;\python\python.exe</c> next to its <c>agent</c> folder), which goes away
    /// with that version: then the package's own interpreter is taken.</summary>
    private static string? PreviousPython(ServiceCommandLine? previous)
    {
        if (previous?.Value("--python") is not { Length: > 0 } python)
        {
            return null;
        }

        // The service's paths are Windows paths whatever the platform the tests run on.
        var agent = previous.Program.LastIndexOfAny(['\\', '/']) is var a and > 0 ? previous.Program[..a] : null;
        var version = agent?.LastIndexOfAny(['\\', '/']) is int v and > 0 ? agent[..v] : null;
        return version is not null && string.Equals(python, version + @"\python\python.exe", StringComparison.OrdinalIgnoreCase) ? null : python;
    }

    private static int ConfigureAgent(string[] args, InstallerContext context, TextWriter output, TextWriter error)
    {
        if (ParseOptions(args, ["--binary", "--slots", "--state", "--python", "--drain-wait-min"]) is not { } options || !options.TryGetValue("--binary", out var binary))
        {
            error.WriteLine(Help);
            return Program.Usage;
        }

        var drainMinutes = DefaultDrainMinutes;
        if (options.TryGetValue("--drain-wait-min", out var drain)
            && !(uint.TryParse(drain, NumberStyles.None, CultureInfo.InvariantCulture, out drainMinutes) && drainMinutes is > 0 and <= 24 * 60))
        {
            error.WriteLine(Help);
            return Program.Usage;
        }

        var server = context.Server;
        var service = InstallCommands.AgentService;
        var work = context.WorkFolder("agent");
        if (Recover(core: false, work, context, output, error) is { } recovered)
        {
            return recovered;
        }

        var current = server.ServiceCommandLine(service);
        var previous = current is null ? null : ServiceCommandLine.Parse(current);
        var install = new List<string> { "install", "agent", "--binary", binary };
        AddOption(install, "--state", options, previous?.Value("--state"));
        AddOption(install, "--python", options, PreviousPython(previous));
        var slots = previous?.Values("--slot-account") ?? [];
        if (slots.Count == 0 && options.TryGetValue("--slots", out var count) && count.Length > 0)
        {
            install.AddRange(["--slots", count]);
        }
        else if (slots.Count > 0)
        {
            // The slots stay as they were, names and number (ADR-014 item 4); 'automatrpa install agent' changes them.
            if (SlotPrefix(slots) is not { } prefix)
            {
                error.WriteLine($"the agent's slots ({string.Join(", ", slots)}) are not <prefix>1..<prefix>n: install it again with 'automatrpa install agent'");
                return AdminCommands.Failed;
            }

            install.AddRange(["--slots", slots.Count.ToString(CultureInfo.InvariantCulture), "--slot-prefix", prefix]);
        }
        else
        {
            install.AddRange(["--slots", DefaultSlots.ToString(CultureInfo.InvariantCulture)]);
        }

        var kind = previous is null ? "install" : SamePath(previous.Program, binary) ? "repair" : "upgrade";
        if (kind == "upgrade" && server.ServiceState(service) == "running")
        {
            // DEC-149: the attempts in flight finish and their results reach the core before the binary changes.
            output.WriteLine($"draining the agent ({drainMinutes} minutes at most)");
            var drained = context.Agent(["agent", "drain", "start", "--wait-min", drainMinutes.ToString(CultureInfo.InvariantCulture)]);
            if (drained != Program.Ok)
            {
                error.WriteLine("the agent was not drained: nothing was changed");
                return drained;
            }
        }

        var slotCount = int.Parse(install[install.IndexOf("--slots") + 1], CultureInfo.InvariantCulture);
        var prefixAt = install.IndexOf("--slot-prefix");
        var names = Enumerable.Range(1, slotCount)
            .Select(i => string.Create(CultureInfo.InvariantCulture, $"{(prefixAt >= 0 ? install[prefixAt + 1] : InstallCommands.DefaultSlotPrefix)}{i}")).ToList();
        WriteJournal(work, new InstallerJournal(kind, current, previous?.Program, null, NewSlots: [.. names.Except(slots, StringComparer.OrdinalIgnoreCase)]));
        if (previous is not null)
        {
            output.WriteLine($"stopping {service} ({kind} of {previous.Program})");
            server.StopService(service);
        }

        var installed = InstallCommands.TryRun([.. install], output, error, server) ?? Program.Usage;
        if (installed != Program.Ok)
        {
            error.WriteLine("the agent service was not configured: the package goes back to what was installed");
            return installed;
        }

        output.WriteLine(kind switch
        {
            "upgrade" => $"the agent was upgraded from {previous!.Program} and takes work again",
            "repair" => "the agent service was repaired",
            _ => "the agent service runs; next: 'automatrpa agent enroll' with a one-time code from the core",
        });
        return Program.Ok;
    }

    private static int Rollback(bool core, InstallerContext context, TextWriter output, TextWriter error)
    {
        var work = context.WorkFolder(core ? "core" : "agent");
        if (ReadJournal(work) is not { } journal)
        {
            output.WriteLine("nothing to roll back");
            return Program.Ok;
        }

        var server = context.Server;
        var service = core ? InstallCommands.CoreService : InstallCommands.AgentService;
        var failures = 0;
        void Try(string step, Action action)
        {
            try
            {
                action();
                output.WriteLine($"rollback: {step}");
            }
            catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or IOException or TimeoutException or InvalidOperationException
                or System.Runtime.InteropServices.COMException or IdentityNotMappedException)
            {
                failures++;
                error.WriteLine($"rollback: {step} failed: {e.Message}");
            }
        }

        if (journal.Kind == "install" || journal.CommandLine is null)
        {
            Try($"service {service} removed", () =>
            {
                server.RevokeServiceRights(service);
                server.Uninstall(service);
            });
            if (core)
            {
                Try("inbound rule removed", () => server.RemoveInbound(InstallCommands.CoreRule));
            }
            else
            {
                Try("slot egress rule removed", server.RemoveSlotFirewall);
            }
        }
        else
        {
            Try($"service {service} stopped", () => server.StopService(service));
            if (journal.Snapshot is { } snapshot && journal.Data is { } data && Directory.Exists(snapshot))
            {
                Try($"data folder {data} restored from {snapshot}", () =>
                {
                    if (Directory.Exists(data))
                    {
                        Directory.Delete(data, recursive: true);
                    }

                    if (string.Equals(Path.GetPathRoot(Path.GetFullPath(snapshot)), Path.GetPathRoot(Path.GetFullPath(data)), StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.Move(snapshot, data);
                    }
                    else
                    {
                        CopyFolder(snapshot, data, context);
                    }

                    server.SecureFolder(data, server.ServiceSid(service));
                });
            }

            Try($"service {service} runs {journal.Program} again", () => server.SetServiceCommandLine(service, journal.CommandLine));
            if (core && journal.Program is { } program && server.InboundPorts(InstallCommands.CoreRule) is { Count: > 0 } ports)
            {
                Try("inbound rule follows the previous binary", () => server.AllowInbound(InstallCommands.CoreRule, "AutomatRPA core: public API and agent channel (DEC-115).", program, ports));
            }

            Try($"service {service} started", () => server.Start(service));
        }

        foreach (var slot in journal.NewSlots ?? [])
        {
            Try($"slot account {slot} removed", () => server.RemoveSlot(slot));
        }

        DeleteJournal(work);
        return failures == 0 ? Program.Ok : AdminCommands.Failed;
    }

    // A journal left by an installer step that never finished (a power loss, a killed process): its rollback runs
    // first, so the data copied before an interrupted upgrade comes back before anything else changes. Null when
    // there was nothing to put back or it was put back; otherwise the failed rollback's exit code.
    private static int? Recover(bool core, string work, InstallerContext context, TextWriter output, TextWriter error)
    {
        if (ReadJournal(work) is null)
        {
            return null;
        }

        output.WriteLine($"an earlier installer step on the {(core ? "core" : "agent")} did not finish: putting it back first");
        var code = Rollback(core, context, output, error);
        return code == Program.Ok ? null : code;
    }

    private static int Commit(bool core, InstallerContext context, TextWriter output)
    {
        var work = context.WorkFolder(core ? "core" : "agent");
        // The new version runs on its migrated data: the copy taken before the upgrade is no longer needed.
        if (ReadJournal(work) is { Snapshot: { } snapshot } && Directory.Exists(snapshot))
        {
            Directory.Delete(snapshot, recursive: true);
            output.WriteLine($"deleted the copy of the data taken before the upgrade ({snapshot})");
        }

        DeleteJournal(work);
        output.WriteLine("installer step committed");
        return Program.Ok;
    }

    private static int Remove(bool core, InstallerContext context, TextWriter output, TextWriter error)
    {
        var server = context.Server;
        if (core)
        {
            return InstallCommands.TryRun(["uninstall", "core"], output, error, server) ?? Program.Usage;
        }

        // The slot accounts are the agent's: they go with it. Their names come from the service's own registration.
        var slots = server.ServiceCommandLine(InstallCommands.AgentService) is { } line ? ServiceCommandLine.Parse(line).Values("--slot-account") : [];
        var code = InstallCommands.TryRun(["uninstall", "agent"], output, error, server) ?? Program.Usage;
        if (code != Program.Ok)
        {
            return code;
        }

        foreach (var slot in slots)
        {
            server.RemoveSlot(slot);
            output.WriteLine($"slot account {slot} removed");
        }

        return Program.Ok;
    }

    /// <summary>The options, or null when one is unknown, repeated or has no value. The packages pass every option
    /// from a property: an empty value is an option not given. A path never holds a quote: one there is the closing
    /// quote of a value that ended with a backslash, which the command line turned into a literal quote.</summary>
    private static Dictionary<string, string>? ParseOptions(string[] args, string[] known)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || !known.Contains(args[i], StringComparer.Ordinal) || args[i + 1].Contains('"', StringComparison.Ordinal)
                || (args[i + 1].Length > 0 && !options.TryAdd(args[i], args[i + 1])))
            {
                return null;
            }
        }

        return options;
    }

    /// <summary>The package's value, else the one the service runs with, else nothing (the CLI's default).</summary>
    private static void AddOption(List<string> install, string option, Dictionary<string, string> options, string? current)
    {
        // ADR-014 item 4: what the installed service runs with wins over the package's value, which only a first
        // installation takes; an empty value is a property the package left unset.
        if ((current is { Length: > 0 } ? current : options.GetValueOrDefault(option)) is { Length: > 0 } value)
        {
            install.AddRange([option, value]);
        }
    }

    private static string? SlotPrefix(IReadOnlyList<string> slots)
    {
        var first = slots[0];
        var prefix = first.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        for (var i = 0; i < slots.Count; i++)
        {
            if (!string.Equals(slots[i], string.Create(CultureInfo.InvariantCulture, $"{prefix}{i + 1}"), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return prefix.Length > 0 ? prefix : null;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Copies <paramref name="from"/> to a new <paramref name="to"/>, protected like the data folder, after
    /// checking that its volume has room for it.</summary>
    private static void CopyFolder(string from, string to, InstallerContext context)
    {
        if (!Directory.Exists(from))
        {
            throw new IOException($"the folder {from} does not exist");
        }

        if (Directory.Exists(to))
        {
            Directory.Delete(to, recursive: true);
        }

        var files = Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)).ToList();
        var bytes = files.Sum(f => f.Length);
        if (context.FreeBytes(to) is { } free && free < bytes + (bytes / 10) + (256L << 20))
        {
            throw new IOException(string.Create(CultureInfo.InvariantCulture,
                $"the volume of {to} has {free >> 20} MiB free; the copy of the data folder needs {(bytes >> 20) + 256} MiB"));
        }

        Directory.CreateDirectory(to);
        context.Protect(to);
        foreach (var directory in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
        }

        foreach (var file in files)
        {
            File.Copy(file.FullName, Path.Combine(to, Path.GetRelativePath(from, file.FullName)), overwrite: false);
        }
    }

    private static InstallerJournal? ReadJournal(string work)
    {
        var path = Path.Combine(work, Journal);
        return File.Exists(path) ? JsonSerializer.Deserialize<InstallerJournal>(File.ReadAllText(path), JsonOptions) : null;
    }

    private static void WriteJournal(string work, InstallerJournal journal) =>
        File.WriteAllText(Path.Combine(work, Journal), JsonSerializer.Serialize(journal, JsonOptions));

    private static void DeleteJournal(string work) => File.Delete(Path.Combine(work, Journal));

    /// <summary>What the last <c>configure</c> changed, for its rollback.</summary>
    /// <param name="Kind"><c>install</c>, <c>repair</c> or <c>upgrade</c>.</param>
    /// <param name="CommandLine">The service's command line before, or null when it did not exist.</param>
    /// <param name="Program">The binary the service ran before.</param>
    /// <param name="Snapshot">The copy of the data folder before an upgrade.</param>
    /// <param name="Data">The data folder.</param>
    /// <param name="NewSlots">The slot accounts the configure may have created.</param>
    internal sealed record InstallerJournal(string Kind, string? CommandLine, string? Program, string? Snapshot, string? Data = null, IReadOnlyList<string>? NewSlots = null);
}

/// <summary>The server the <c>installer</c> commands act on: the services and firewall, the core's and the agent's
/// channels, and the folders; the tests replace each part.</summary>
/// <param name="Server">The services, rights, folders and firewall.</param>
/// <param name="Root">The folder of the installer's journals and copies (<c>%ProgramData%\AutomatRpa\installer</c>).</param>
/// <param name="Admin">Runs a command of the core's local channel.</param>
/// <param name="Agent">Runs a command of the agent's local channel.</param>
public sealed record InstallerContext(IServerInstaller Server, string Root, Func<string[], int> Admin, Func<string[], int> Agent)
{
    /// <summary>How long the core may take to answer after it starts.</summary>
    public TimeSpan HealthTimeout { get; init; } = InstallerCommands.DefaultHealthTimeout;

    /// <summary>The pause between two health checks.</summary>
    public TimeSpan HealthInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The free bytes of the volume of a path, or null when unknown.</summary>
    public Func<string, long?> FreeBytes { get; init; } = path =>
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    };

    /// <summary>Whether a TCP port can be opened on every address, as the core opens it.</summary>
    public Func<int, bool> PortFree { get; init; } = port =>
    {
        var listener = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            listener.Stop();
        }
    };

    /// <summary>Protects a folder of the installer like a data folder (SYSTEM and Administrators).</summary>
    public Action<string> Protect { get; init; } = _ => { };

    /// <summary>The default data folder of the core or state folder of the agent.</summary>
    public static string DefaultData(string part) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutomatRpa", part);

    /// <summary>The installer's folder for the core or the agent, created and protected.</summary>
    public string WorkFolder(string part)
    {
        var folder = Path.Combine(Root, part);
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(Root);
            Protect(Root);
            Directory.CreateDirectory(folder);
        }

        return folder;
    }

    /// <summary>Waits until the core answers <c>admin status</c>.</summary>
    public bool WaitHealthy(TextWriter output, TextWriter error)
    {
        var until = DateTime.UtcNow + HealthTimeout;
        while (true)
        {
            if (Admin(["admin", "status"]) == Program.Ok)
            {
                return true;
            }

            if (DateTime.UtcNow >= until)
            {
                return false;
            }

            output.WriteLine("waiting for the core to answer");
            Thread.Sleep(HealthInterval);
        }
    }

    /// <summary>The installer on this Windows server.</summary>
    internal static InstallerContext Windows(TextWriter output, TextWriter error) =>
        new(new InstallCommands.WindowsServerInstaller(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutomatRpa", "installer"),
            command => AdminCommands.TryRun(command, null, output, error, null) ?? Program.Usage,
            command => AgentAdminCommands.TryRun(command, output, error) ?? Program.Usage)
        {
            Protect = path =>
            {
                if (OperatingSystem.IsWindows())
                {
                    AutomatRpa.Platform.Windows.InstallationFolders.SecureForAdministrators(path);
                }
            },
        };
}

/// <summary>A service's command line split as <c>CommandLineToArgvW</c> splits it, for the settings an upgrade
/// keeps.</summary>
/// <param name="Program">The program, the first token.</param>
/// <param name="Arguments">The arguments.</param>
public sealed record ServiceCommandLine(string Program, IReadOnlyList<string> Arguments)
{
    /// <summary>The value after the first <paramref name="option"/>, or null.</summary>
    public string? Value(string option) => Values(option) is [var first, ..] ? first : null;

    /// <summary>Every value after <paramref name="option"/>, in order.</summary>
    public IReadOnlyList<string> Values(string option)
    {
        var values = new List<string>();
        for (var i = 0; i + 1 < Arguments.Count; i++)
        {
            if (Arguments[i] == option)
            {
                values.Add(Arguments[++i]);
            }
        }

        return values;
    }

    /// <summary>The port of an endpoint option (<c>address:port</c>), or null.</summary>
    public string? Port(string option) =>
        Value(option) is { } endpoint && endpoint.LastIndexOf(':') is var colon && colon > 0
            && int.TryParse(endpoint[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536
            ? port.ToString(CultureInfo.InvariantCulture)
            : null;

    /// <summary>The command line of <paramref name="arguments"/>, quoted as the platform module quotes a service's
    /// (<c>ServiceInstaller.CommandLine</c>), so that <see cref="Parse"/> gives them back.</summary>
    public static string Format(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return string.Join(' ', arguments.Select(argument =>
        {
            if (argument.Length > 0 && !argument.Any(c => c is ' ' or '\t' or '"'))
            {
                return argument;
            }

            var text = new System.Text.StringBuilder("\"");
            var slashes = 0;
            foreach (var c in argument)
            {
                if (c == '\\')
                {
                    slashes++;
                    continue;
                }

                text.Append('\\', c == '"' ? (slashes * 2) + 1 : slashes);
                slashes = 0;
                text.Append(c);
            }

            return text.Append('\\', slashes * 2).Append('"').ToString();
        }));
    }

    /// <summary>Splits <paramref name="commandLine"/> with the rules of <c>CommandLineToArgvW</c>: the program ends at
    /// its closing quote or at the first space; in the arguments, 2n backslashes before a quote are n backslashes
    /// and a quote toggles quoting, 2n+1 are n and a literal quote.</summary>
    public static ServiceCommandLine Parse(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var text = commandLine.TrimStart();
        string program;
        int at;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            program = end < 0 ? text[1..] : text[1..end];
            at = end < 0 ? text.Length : end + 1;
        }
        else
        {
            var end = text.IndexOfAny([' ', '\t']);
            program = end < 0 ? text : text[..end];
            at = end < 0 ? text.Length : end;
        }

        var arguments = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        var any = false;
        while (at < text.Length)
        {
            var c = text[at];
            if (c is ' ' or '\t' && !quoted)
            {
                if (any)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                    any = false;
                }

                at++;
                continue;
            }

            if (c == '\\')
            {
                var slashes = 0;
                while (at < text.Length && text[at] == '\\')
                {
                    slashes++;
                    at++;
                }

                if (at < text.Length && text[at] == '"')
                {
                    current.Append('\\', slashes / 2);
                    if (slashes % 2 == 1)
                    {
                        current.Append('"');
                        at++;
                    }
                }
                else
                {
                    current.Append('\\', slashes);
                }

                any = true;
                continue;
            }

            if (c == '"')
            {
                if (quoted && at + 1 < text.Length && text[at + 1] == '"')
                {
                    current.Append('"');
                    at += 2;
                }
                else
                {
                    quoted = !quoted;
                    at++;
                }

                any = true;
                continue;
            }

            current.Append(c);
            any = true;
            at++;
        }

        if (any)
        {
            arguments.Add(current.ToString());
        }

        return new ServiceCommandLine(program, arguments);
    }
}
