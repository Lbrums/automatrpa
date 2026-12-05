using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Security.Principal;
using AutomatRpa.Platform.Windows;

namespace AutomatRpa.Cli;

/// <summary>What the installer does on the server; the Windows implementation calls the platform module and the
/// tests replace it, to check the order and the arguments.</summary>
public interface IServerInstaller
{
    /// <summary>Why <paramref name="executable"/> must not be a service's binary (its folder chain is writable by
    /// an account that is not an administrator), or null.</summary>
    string? BinaryProblem(string executable);

    /// <summary>Lets the slot accounts traverse the folder (ADR-006 rule 5).</summary>
    void GrantTraverse(string path, IReadOnlyCollection<string> slotSids);

    /// <summary>Removes the rights granted to the service's account, before the service goes.</summary>
    void RevokeServiceRights(string name);

    /// <summary>Registers the service and returns its account's SID (as text).</summary>
    string InstallService(string name, string displayName, string description, string executable, IReadOnlyList<string> arguments);

    /// <summary>Sets the folder's DACL for the service account.</summary>
    void SecureFolder(string path, string serviceSid);

    /// <summary>Creates the vault's CNG machine key <paramref name="keyName"/> for the service account, or keeps it
    /// when it exists (DEC-118). Returns whether it was created.</summary>
    bool PrepareVaultKey(string keyName, string serviceSid);

    /// <summary>Grants Windows account rights.</summary>
    void GrantRights(string sid, IReadOnlyCollection<string> rights);

    /// <summary>Lets the agent's account read the connections the slot rule blocks: the account joins Event Log
    /// Readers and the Windows Filtering Platform records blocked connections (CA-029.1, DEC-143).</summary>
    void AuditBlockedConnections(string agentSid);

    /// <summary>Creates the inbound rule for the executable.</summary>
    void AllowInbound(string ruleName, string description, string executable, IReadOnlyCollection<int> ports);

    /// <summary>Creates the slot account with a throwaway password, or keeps it when it exists, and returns its SID.</summary>
    string ProvisionSlot(string name);

    /// <summary>Applies the slot egress rule (DEC-96).</summary>
    void ApplySlotFirewall(IReadOnlyCollection<string> slotSids, IReadOnlyCollection<IPAddress> allowed);

    /// <summary>Starts the service and waits until it runs.</summary>
    void Start(string name);

    /// <summary>Stops and deletes the service; nothing when it does not exist.</summary>
    void Uninstall(string name);

    /// <summary>Removes the inbound rule.</summary>
    void RemoveInbound(string ruleName);

    /// <summary>Removes the slot egress rule.</summary>
    void RemoveSlotFirewall();

    /// <summary>Removes the slot account.</summary>
    void RemoveSlot(string name);

    /// <summary>Stops the service and points it at <paramref name="executable"/>, keeping its arguments, account
    /// and settings (RNF-010, provisional DEC-149). The service is not started.</summary>
    void ReplaceBinary(string name, string executable);

    /// <summary>Stops the service and adds <c>--maintenance</c> to its arguments, or removes it (ADR-013 rule 7,
    /// DEC-159). The service is not started.</summary>
    void SetMaintenance(string name, bool enabled);

    /// <summary>The local ports of the inbound rule, or null when it does not exist.</summary>
    IReadOnlyCollection<int>? InboundPorts(string ruleName);

    /// <summary>The service's command line, or null when it does not exist.</summary>
    string? ServiceCommandLine(string name);

    /// <summary>The service's state (<c>running</c>, <c>stopped</c>, ...), or null when it does not exist.</summary>
    string? ServiceState(string name);

    /// <summary>The SID of the service's virtual account (as text).</summary>
    string ServiceSid(string name);

    /// <summary>Stops the service; nothing when it does not run or does not exist.</summary>
    void StopService(string name);

    /// <summary>Stops the service and sets its whole command line back (the installer's rollback, ADR-014). The
    /// service is not started.</summary>
    void SetServiceCommandLine(string name, string commandLine);

    /// <summary>Hands the slot's password to the agent and sets it on the account (DEC-97): the rotation of
    /// <c>automatrpa slot rotate-password</c>, which also creates the agent's copy.</summary>
    int RotateSlotPassword(string slot, TextWriter output, TextWriter errors);
}

/// <summary>The minimal installer of M3 (RNF-010, part; DEC-115): <c>install core</c> and <c>install agent</c>
/// register the services under their virtual accounts, protect their folders, open the inbound ports and, for the
/// agent, create the slot accounts, apply the slot egress rule (DEC-96) and hand each slot password to the agent
/// through its channel (DEC-97); <c>uninstall</c> undoes it and keeps the data. An elevated terminal on the
/// server. No secret is taken or shown.</summary>
public static class InstallCommands
{
    /// <summary>The core's service name (as the core's <c>Program.ServiceName</c>).</summary>
    public const string CoreService = "AutomatRpaCore";

    /// <summary>The agent's service name (as the agent's <c>Program.ServiceName</c>).</summary>
    public const string AgentService = "AutomatRpaAgent";

    /// <summary>The core's inbound rule.</summary>
    public const string CoreRule = "AutomatRPA core";

    /// <summary>The prefix of the slot accounts the installer creates.</summary>
    public const string DefaultSlotPrefix = "arp-slot-";

    /// <summary>The help lines.</summary>
    public const string Help = """
          automatrpa install core --binary <automatrpa-core.exe> [--data <folder>] [--api-port <n>] [--agent-port <n>] [--run-limit <n>]
          automatrpa install agent --binary <automatrpa-agent.exe> --slots <n> [--state <folder>] [--slot-prefix <prefix>]
                                   [--python <interpreter>] [--allow <address>]...
          automatrpa uninstall core | agent [--remove-slots --slots <n> [--slot-prefix <prefix>]]
          (Windows services under virtual accounts; an elevated terminal on the server; the data stays)
        """;

    internal const int DefaultApiPort = 8443;
    internal const int DefaultAgentPort = 7443;

    /// <summary>Runs <paramref name="args"/> when it is an install command; null otherwise.</summary>
    public static int? TryRun(string[] args, TextWriter output, TextWriter error, IServerInstaller? installer = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args is not ["install" or "uninstall", "core" or "agent", ..])
        {
            return null;
        }

        installer ??= OperatingSystem.IsWindows() ? new WindowsServerInstaller() : null;
        if (installer is null)
        {
            error.WriteLine("the installer registers Windows services: it runs on the Windows server only");
            return AdminCommands.Unavailable;
        }

        if (Options.Parse(args[2..]) is not { } options)
        {
            return Program.Usage;
        }

        try
        {
            return (args[0], args[1]) switch
            {
                ("install", "core") => InstallCore(options, installer, output, error),
                ("install", "agent") => InstallAgent(options, installer, output, error),
                ("uninstall", "core") when options.IsEmpty => UninstallCore(installer, output),
                ("uninstall", "agent") when options.Binary is null && options.RemoveSlots == options.Slots.HasValue => UninstallAgent(options, installer, output),
                _ => Program.Usage,
            };
        }
        catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or IOException or TimeoutException or InvalidOperationException
            or System.Runtime.InteropServices.COMException or IdentityNotMappedException)
        {
            error.WriteLine($"the installation stopped: {e.Message} (run the terminal as administrator)");
            return AdminCommands.Failed;
        }
    }

    private static int InstallCore(Options options, IServerInstaller installer, TextWriter output, TextWriter error)
    {
        if (options.Binary is null || options.Slots is not null || options.Allowed.Count > 0)
        {
            error.WriteLine("install core needs --binary and takes no agent option");
            return Program.Usage;
        }

        if (options.FolderOption == "--state" || options.SlotPrefix is not null || options.Python is not null || options.RemoveSlots)
        {
            error.WriteLine("install core takes --data, not an agent option");
            return Program.Usage;
        }

        if (installer.BinaryProblem(options.Binary) is { } problem)
        {
            error.WriteLine($"the core's binary must be in a folder only administrators can change, such as Program Files: {problem}");
            return AdminCommands.Failed;
        }

        var data = options.Folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutomatRpa", "core");
        var apiPort = options.ApiPort ?? DefaultApiPort;
        var agentPort = options.AgentPort ?? DefaultAgentPort;
        // The run limit stays the core's default (1.25 per vCPU, at most 20) unless the administrator sets it
        // (provisional DEC-151).
        string[] arguments = ["run", "--service", "--data", data,
            "--api-endpoint", string.Create(CultureInfo.InvariantCulture, $"0.0.0.0:{apiPort}"),
            "--agent-endpoint", string.Create(CultureInfo.InvariantCulture, $"0.0.0.0:{agentPort}"),
            .. options.RunLimit is { } limit ? ["--run-limit", limit.ToString(CultureInfo.InvariantCulture)] : Array.Empty<string>()];
        var sid = installer.InstallService(CoreService, "AutomatRPA core", "AutomatRPA core: public API, web UI, agent channel and queue (RNF-010).",
            options.Binary, arguments);
        installer.SecureFolder(data, sid);
        // The core's virtual account may open a machine key but not create one: the vault's protector key is
        // made here, for that account and SYSTEM only (ADR-012 decision 2, DEC-118).
        var vaultKey = AutomatRpa.Abstractions.Keys.VaultKeyNames.Protector(data);
        var created = installer.PrepareVaultKey(vaultKey, sid);
        installer.AllowInbound(CoreRule, "AutomatRPA core: public API and agent channel (DEC-115).", options.Binary, [apiPort, agentPort]);
        installer.Start(CoreService);
        output.WriteLine($"service {CoreService} running as {ServiceAccount(CoreService)}, data in {data}");
        output.WriteLine(created ? $"vault key {vaultKey} created for {ServiceAccount(CoreService)} and SYSTEM" : $"vault key {vaultKey} kept");
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"inbound TCP {apiPort} (API) and {agentPort} (agents) open for the core"));
        output.WriteLine("next: automatrpa setup --name <name> --mode <mode> --admin <user> (--tls-pfx <file> | --tls-self-signed <names>) --recovery-key-out <file>");
        return Program.Ok;
    }

    private static int InstallAgent(Options options, IServerInstaller installer, TextWriter output, TextWriter error)
    {
        if (options.Binary is null || options.Slots is not { } slots || options.ApiPort is not null || options.AgentPort is not null || options.RunLimit is not null)
        {
            error.WriteLine("install agent needs --binary and --slots and takes no core option");
            return Program.Usage;
        }

        if (options.FolderOption == "--data" || options.RemoveSlots)
        {
            error.WriteLine("install agent takes --state, not a core option");
            return Program.Usage;
        }

        if (installer.BinaryProblem(options.Binary) is { } problem)
        {
            error.WriteLine($"the agent's binary must be in a folder only administrators can change, such as Program Files: {problem}");
            return AdminCommands.Failed;
        }

        var state = options.Folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutomatRpa", "agent");
        var names = SlotNames(options.SlotPrefix, slots);
        var arguments = new List<string> { "run", "--service", "--state", state };
        foreach (var name in names)
        {
            arguments.AddRange(["--slot-account", name]);
        }

        if (options.Python is { } python)
        {
            arguments.AddRange(["--python", python]);
        }

        var sid = installer.InstallService(AgentService, "AutomatRPA agent", "AutomatRPA agent: runs the attempts the core dispatches, each under a slot account (ADR-006).",
            options.Binary, arguments);
        // ADR-006 rule 2: the two rights to start a process with a slot's token; never the administrator role.
        installer.GrantRights(sid, SlotProcessRightsNames);
        // DEC-143: reading the Security log, for the audit of blocked connections, is its only other right.
        installer.AuditBlockedConnections(sid);
        installer.SecureFolder(state, sid);
        var slotSids = names.Select(installer.ProvisionSlot).ToList();
        // ADR-006 rule 5: each slot resolves the path of its attempt folder through these two.
        installer.GrantTraverse(state, slotSids);
        installer.GrantTraverse(Path.Combine(state, "attempts"), slotSids);
        installer.ApplySlotFirewall(slotSids, options.Allowed);
        installer.Start(AgentService);
        foreach (var name in names)
        {
            var code = installer.RotateSlotPassword(name, output, error);
            if (code != Program.Ok)
            {
                error.WriteLine($"the slot {name} has no password in the agent yet: run 'automatrpa slot rotate-password {name}' again");
                return code;
            }
        }

        output.WriteLine($"service {AgentService} running as {ServiceAccount(AgentService)}, state in {state}, {names.Count} slots");
        output.WriteLine(options.Allowed.Count == 0
            ? "the slots reach no network destination (DEC-96); allow some with --allow when installing again"
            : $"the slots reach only: {string.Join(", ", options.Allowed)}");
        output.WriteLine("next: automatrpa agent enrollment-code --environment <name> on the core's server, then here:");
        output.WriteLine("      automatrpa agent enroll --core https://<core>:7443 --name <agent name>   (the code on the standard input)");
        return Program.Ok;
    }

    private static int UninstallCore(IServerInstaller installer, TextWriter output)
    {
        installer.RevokeServiceRights(CoreService);
        installer.Uninstall(CoreService);
        installer.RemoveInbound(CoreRule);
        output.WriteLine($"service {CoreService} removed; the data folder stays");
        return Program.Ok;
    }

    private static int UninstallAgent(Options options, IServerInstaller installer, TextWriter output)
    {
        installer.RevokeServiceRights(AgentService);
        installer.Uninstall(AgentService);
        installer.RemoveSlotFirewall();
        if (options.RemoveSlots)
        {
            foreach (var name in SlotNames(options.SlotPrefix, options.Slots ?? 0))
            {
                installer.RemoveSlot(name);
            }
        }

        output.WriteLine($"service {AgentService} removed; the state folder stays");
        return Program.Ok;
    }

    private static List<string> SlotNames(string? prefix, uint count) =>
        [.. Enumerable.Range(1, (int)count).Select(i => string.Create(CultureInfo.InvariantCulture, $"{prefix ?? DefaultSlotPrefix}{i}"))];

    private static string ServiceAccount(string name) => @"NT SERVICE\" + name;

    // ADR-006 rule 2 (SlotProcessRights.Names), here so the order of the steps is testable off Windows.
    private static readonly string[] SlotProcessRightsNames = ["SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege"];

    private sealed record Options(string? Binary, string? Folder, int? ApiPort, int? AgentPort, uint? Slots, string? SlotPrefix, string? Python,
        List<IPAddress> Allowed, bool RemoveSlots, string? FolderOption = null, int? RunLimit = null)
    {
        public bool IsEmpty => Binary is null && Folder is null && ApiPort is null && AgentPort is null && Slots is null && SlotPrefix is null && Python is null
            && Allowed.Count == 0 && !RemoveSlots && RunLimit is null;

        public static Options? Parse(string[] args)
        {
            var options = new Options(null, null, null, null, null, null, null, [], false);
            var allowed = new List<IPAddress>();
            for (var i = 0; i < args.Length; i++)
            {
                var value = i + 1 < args.Length ? args[i + 1] : null;
                switch (args[i])
                {
                    case "--binary" when value is not null:
                        options = options with { Binary = value };
                        break;
                    case "--data" or "--state" when value is not null && options.Folder is null:
                        options = options with { Folder = value, FolderOption = args[i] };
                        break;
                    case "--api-port" when Port(value) is { } api:
                        options = options with { ApiPort = api };
                        break;
                    case "--agent-port" when Port(value) is { } agent:
                        options = options with { AgentPort = agent };
                        break;
                    case "--run-limit" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var runLimit) && runLimit is >= 1 and <= 1000:
                        options = options with { RunLimit = runLimit };
                        break;
                    case "--slots" when uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var slots) && slots is > 0 and <= 64:
                        options = options with { Slots = slots };
                        break;
                    case "--slot-prefix" when value is { Length: > 0 and <= 15 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'):
                        options = options with { SlotPrefix = value };
                        break;
                    case "--python" when value is not null:
                        options = options with { Python = value };
                        break;
                    case "--allow" when IPAddress.TryParse(value, out var address):
                        allowed.Add(address);
                        break;
                    case "--remove-slots":
                        options = options with { RemoveSlots = true };
                        continue;
                    default:
                        return null;
                }

                i++;
            }

            return options with { Allowed = allowed };
        }

        private static int? Port(string? value) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535 ? port : null;
    }

    /// <summary>The installer on Windows: the platform module, and the slot rotation of the agent's CLI.</summary>
    internal sealed class WindowsServerInstaller : IServerInstaller
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

        public string? BinaryProblem(string executable) =>
            OperatingSystem.IsWindows() ? InstallationFolders.WritableByOthers(Path.GetDirectoryName(Path.GetFullPath(executable))!) : null;

        public void GrantTraverse(string path, IReadOnlyCollection<string> slotSids)
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(path);
                var sids = new List<SecurityIdentifier>();
                foreach (var sid in slotSids)
                {
                    sids.Add(new SecurityIdentifier(sid));
                }

                InstallationFolders.GrantTraverse(path, sids);
            }
        }

        public void RevokeServiceRights(string name)
        {
            if (OperatingSystem.IsWindows() && ServiceInstaller.State(name) is not null)
            {
                var sid = ServiceInstaller.Sid(name);
                SlotProvisioning.RevokeAllRights(sid);
                // The agent's account read the Security log (DEC-143); the core's never joined.
                SlotProvisioning.LeaveGroup(sid, SlotProvisioning.EventLogReaders);
            }
        }

        public string InstallService(string name, string displayName, string description, string executable, IReadOnlyList<string> arguments) =>
            OperatingSystem.IsWindows() ? ServiceInstaller.Install(name, displayName, description, executable, arguments).Value : throw new PlatformNotSupportedException();

        public void SecureFolder(string path, string serviceSid)
        {
            if (OperatingSystem.IsWindows())
            {
                InstallationFolders.Secure(path, new SecurityIdentifier(serviceSid));
            }
        }

        public bool PrepareVaultKey(string keyName, string serviceSid) =>
            OperatingSystem.IsWindows() && CngRsaKeys.CreateUnlessExists(keyName, new SecurityIdentifier(serviceSid));

        public void GrantRights(string sid, IReadOnlyCollection<string> rights)
        {
            if (OperatingSystem.IsWindows())
            {
                SlotProvisioning.GrantRights(new SecurityIdentifier(sid), rights);
            }
        }

        public void AuditBlockedConnections(string agentSid)
        {
            if (OperatingSystem.IsWindows())
            {
                SlotProvisioning.JoinGroup(new SecurityIdentifier(agentSid), SlotProvisioning.EventLogReaders);
                BlockedConnectionLog.EnableAudit();
            }
        }

        public void AllowInbound(string ruleName, string description, string executable, IReadOnlyCollection<int> ports)
        {
            if (OperatingSystem.IsWindows())
            {
                InboundFirewall.Apply(ruleName, description, executable, ports);
            }
        }

        public string ProvisionSlot(string name) =>
            OperatingSystem.IsWindows() ? SlotProvisioning.Ensure(name).Value : throw new PlatformNotSupportedException();

        public void ApplySlotFirewall(IReadOnlyCollection<string> slotSids, IReadOnlyCollection<IPAddress> allowed)
        {
            if (OperatingSystem.IsWindows())
            {
                var sids = new List<SecurityIdentifier>();
                foreach (var sid in slotSids)
                {
                    sids.Add(new SecurityIdentifier(sid));
                }

                SlotFirewall.Apply(sids, allowed);
            }
        }

        public void Start(string name)
        {
            if (OperatingSystem.IsWindows())
            {
                ServiceInstaller.Start(name, Timeout);
            }
        }

        public void Uninstall(string name)
        {
            if (OperatingSystem.IsWindows())
            {
                ServiceInstaller.Uninstall(name, Timeout);
            }
        }

        public void ReplaceBinary(string name, string executable)
        {
            if (OperatingSystem.IsWindows())
            {
                ServiceInstaller.ReplaceBinary(name, executable, Timeout);
            }
        }

        public void SetMaintenance(string name, bool enabled)
        {
            if (OperatingSystem.IsWindows())
            {
                ServiceInstaller.SetMaintenance(name, enabled, Timeout);
            }
        }

        public string? ServiceCommandLine(string name) => OperatingSystem.IsWindows() ? ServiceInstaller.CommandLineOf(name) : null;

        public string? ServiceState(string name) => OperatingSystem.IsWindows() ? ServiceInstaller.State(name) : null;

        public string ServiceSid(string name) => OperatingSystem.IsWindows() ? ServiceInstaller.Sid(name).Value : throw new PlatformNotSupportedException();

        public void StopService(string name)
        {
            if (OperatingSystem.IsWindows())
            {
                ServiceInstaller.Stop(name, Timeout);
            }
        }

        public void SetServiceCommandLine(string name, string commandLine)
        {
            if (OperatingSystem.IsWindows())
            {
                ServiceInstaller.SetCommandLine(name, commandLine, Timeout);
            }
        }

        public IReadOnlyCollection<int>? InboundPorts(string ruleName) =>
            OperatingSystem.IsWindows() && InboundFirewall.Ports(ruleName) is { } ports
                ? [.. ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => int.Parse(p, CultureInfo.InvariantCulture))]
                : null;

        public void RemoveInbound(string ruleName)
        {
            if (OperatingSystem.IsWindows())
            {
                InboundFirewall.Remove(ruleName);
            }
        }

        public void RemoveSlotFirewall()
        {
            if (OperatingSystem.IsWindows())
            {
                SlotFirewall.Remove();
            }
        }

        public void RemoveSlot(string name)
        {
            if (OperatingSystem.IsWindows())
            {
                SlotProvisioning.Remove(name);
            }
        }

        public int RotateSlotPassword(string slot, TextWriter output, TextWriter errors)
        {
            // The service reports RUNNING before its channel listens: wait for the pipe a little.
            var until = DateTime.UtcNow.AddSeconds(30);
            while (!File.Exists(@"\\.\pipe\" + AgentAdminCommands.DefaultPipe) && DateTime.UtcNow < until)
            {
                Thread.Sleep(250);
            }

            return AgentAdminCommands.TryRun(["slot", "rotate-password", slot], output, errors) ?? Program.Usage;
        }
    }
}
