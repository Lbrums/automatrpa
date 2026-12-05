using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using AutomatRpa.Abstractions.Keys;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Agent.Admin;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Agent.Credentials;
using AutomatRpa.Agent.Hosting;
using AutomatRpa.Protocol.Agent.V1;
using AutomatRpa.Platform.Windows;

namespace AutomatRpa.Agent;

/// <summary>Entry point of the agent.</summary>
public static class Program
{
    /// <summary>Success.</summary>
    public const int Ok = 0;

    /// <summary>The core refused, or the agent is already enrolled.</summary>
    public const int Failed = 1;

    /// <summary>The command line is wrong (sysexits EX_USAGE).</summary>
    public const int Usage = 64;

    /// <summary>This platform cannot run the command (sysexits EX_UNAVAILABLE).</summary>
    public const int Unavailable = 69;

    private const string Help = """
        usage:
          automatrpa-agent --version
          automatrpa-agent enroll --core <https://host:port> --name <agent name> [--state <folder>]
            (the enrollment token is read from the standard input, never from the command line)
          automatrpa-agent run [--state <folder>] [--slots <n>] [--slot-account <name>]... [--python <interpreter>] [--admin-pipe <name>] [--service]
            (--admin-pipe: the name of the agent's local channel pipe, for a second agent on one server in
             development and tests; --service: started by the Windows service control manager as the service AutomatRpaAgent;
             connects to the core it enrolled with, renews its credential and runs the attempts the core
             dispatches, each under a slot account; --python names the interpreter of python step types;
             stops on Ctrl+C or SIGTERM)
                               [--attempt-disk-quota-mib <n>] [--disk-quota-gib <n>] [--min-free-gib <n>]
            (disk quotas, RF-010: one attempt directory, 4096 MiB by default; all the attempts of the agent,
             50 GiB; the free space kept on the volume, 2 GiB; 0 turns one off)
        """;

    /// <summary>Runs the program and returns the process exit code.</summary>
    public static int Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Cancel();
        }

        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        return Run(args, Console.In, Console.Out, Console.Error, OperatingSystem.IsWindows() ? new CngMachineKeyStore() : null, TimeProvider.System, stop.Token);
    }

    /// <summary>Runs a command with the given streams and key store; <paramref name="keys"/> is null where the
    /// platform has no machine key store.</summary>
    /// <param name="args">The command line.</param>
    /// <param name="input">The standard input.</param>
    /// <param name="output">The standard output.</param>
    /// <param name="error">The standard error, also the log of <c>run</c>.</param>
    /// <param name="keys">The machine key store.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="stop">Stops <c>run</c>.</param>
    public static int Run(string[] args, TextReader input, TextWriter output, TextWriter error, IMachineKeyStore? keys, TimeProvider clock, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (SecretArguments.Find(args) is { } secret)
        {
            error.WriteLine($"'{secret}' is refused: {SecretArguments.Guidance}");
            return Usage;
        }

        switch (args)
        {
            case ["--version"]:
                output.WriteLine(ProductVersion());
                return Ok;
            case ["enroll", .. var rest]:
                return Enroll(rest, input, output, error, keys, clock);
            case ["run", .. var rest]:
                return RunAgent(rest, error, keys, clock, stop);
            default:
                error.WriteLine(Help);
                return Usage;
        }
    }

    /// <summary>The informational version of this assembly.</summary>
    public static string ProductVersion() =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>The agent's state folder when <c>--state</c> is not given.</summary>
    public static string DefaultStateDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutomatRpa", "agent");

    /// <summary>The work of the agent: the attempts of the dispatches, with their logs.</summary>
    /// <param name="state">The agent's state folder.</param>
    /// <param name="slots">How many attempts run at once.</param>
    /// <param name="slotAccounts">The slot accounts, on Windows.</param>
    /// <param name="python">The interpreter of python step types, or null.</param>
    /// <param name="credentials">The agent's credential, for the step type files.</param>
    /// <param name="logs">Where the attempts' log lines go.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="log">The agent's log.</param>
    /// <param name="source">Overrides where the step type files come from; tests only.</param>
    /// <param name="network">Keeps the allowed destinations of the dispatches for the local CLI (RF-029).</param>
    /// <param name="processes">Keeps the processes of the attempts, for their blocked connections (DEC-143).</param>
    /// <param name="disk">The agent's disk quota (RF-010, DEC-147); null takes the defaults.</param>
    /// <param name="attemptDiskBytes">The disk quota of one attempt directory; null takes the default.</param>
    /// <param name="drain">The agent's local drain for an update (RNF-010, DEC-149); null drains never.</param>
    public static IAgentWork Attempts(
        string state, uint slots, IReadOnlyList<string> slotAccounts, string? python, AgentCredentialManager credentials, AttemptLogShipper logs, TimeProvider clock, TextWriter log,
        IStepTypeSource? source = null, NetworkAllowlistCache? network = null, Network.AttemptProcesses? processes = null, AgentDiskLimits? disk = null,
        long? attemptDiskBytes = null, AgentDrain? drain = null)
    {
        ArgumentNullException.ThrowIfNull(slotAccounts);
        ArgumentNullException.ThrowIfNull(log);
        AutomatRpa.Abstractions.Isolation.IStepHost host;
        Func<string, string?>? readiness = null;
        var stepTypes = Directory.CreateDirectory(Path.Combine(state, "step-types")).FullName;
        if (OperatingSystem.IsWindows())
        {
            if (slotAccounts.Count == 0)
            {
                log.WriteLine("no slot account was given (--slot-account): every dispatch is refused, because an attempt never runs under the agent's own account (ADR-006)");
                return new LogShippingWork(new RefusingWork(), logs);
            }

            try
            {
                (host, readiness) = SlotStepHosts.Create(Path.Combine(state, "slots.json"), slotAccounts, stepTypes);
            }
            catch (UnauthorizedAccessException)
            {
                // Installing the agent again over its state (a repair, an upgrade) gives every folder in it to the
                // Administrators (DEC-115), so the agent may no longer grant the slots read access to its step type
                // cache. The cache is the agent's to rebuild: it is made anew, owned by the agent, and the step types
                // come again from the core.
                log.WriteLine("the step type cache is no longer the agent's own (the agent was installed again over its state): it is made anew");
                Directory.Delete(stepTypes, recursive: true);
                stepTypes = Directory.CreateDirectory(stepTypes).FullName;
                (host, readiness) = SlotStepHosts.Create(Path.Combine(state, "slots.json"), slotAccounts, stepTypes);
            }
        }
        else
        {
            log.WriteLine("this platform has no isolation of attempts (ADR-006 is Windows only): development use only (DEC-45)");
            host = new PlainStepHost();
        }

        var cache = new StepTypeCache(stepTypes, source ?? new CoreStepTypeSource(credentials), python);
        var limits = AutomatRpa.Abstractions.Isolation.AttemptLimits.Default;
        limits = limits with { DiskBytes = attemptDiskBytes ?? limits.DiskBytes };
        var launcher = new StepTypeFetchingLauncher(cache, new StepProcessLauncher(cache, Path.Combine(state, "attempts"), logs, clock, host, limits, processes: processes));
        var runner = new AttemptRunner(launcher, new AgentStateStore(state), slots, clock, readiness, new CoreAttemptFileUploader(credentials), network,
            new AgentDiskQuota(state, disk ?? new AgentDiskLimits(), clock), drain);
        drain?.Count(() => runner.InFlight.Count);
        return new LogShippingWork(runner, logs);
    }

    /// <summary><c>enroll</c> (DEC-94, rules 1 to 3): the token comes on the standard input, as a secret must
    /// (RF-011, RNF-003), and the key is created in the machine key store of this server.</summary>
    private static int Enroll(string[] args, TextReader input, TextWriter output, TextWriter error, IMachineKeyStore? keys, TimeProvider clock)
    {
        string? core = null;
        string? name = null;
        var state = DefaultStateDirectory();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--core" when i + 1 < args.Length:
                    core = args[++i];
                    break;
                case "--name" when i + 1 < args.Length:
                    name = args[++i];
                    break;
                case "--state" when i + 1 < args.Length:
                    state = args[++i];
                    break;
                default:
                    error.WriteLine(Help);
                    return Usage;
            }
        }

        if (core is null || name is null || !Uri.TryCreate(core, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
        {
            error.WriteLine(Help);
            return Usage;
        }

        if (keys is null)
        {
            error.WriteLine("enrollment needs Windows: the agent's key is a CNG machine key (DEC-94)");
            return Unavailable;
        }

        var token = input.ReadLine() ?? string.Empty;
        try
        {
            var enrolled = new AgentCredentialManager(state, keys, clock).EnrollAsync(endpoint, token, name, ProductVersion()).GetAwaiter().GetResult();
            output.WriteLine($"enrolled as {enrolled.AgentId} in the {enrolled.Environment} environment");
            return Ok;
        }
        catch (CredentialException e)
        {
            error.WriteLine(e.Message);
            return Failed;
        }
    }

    /// <summary><c>run</c>: the agent connects with its enrolled credential and renews it (RF-012, DEC-94), and
    /// runs the attempts the core dispatches: the step type files come from the core over the agent channel and
    /// are checked against the content hash of the dispatch (Q-AG.3, CA-024.4); each attempt runs under a slot
    /// account in its Job Object (ADR-006), and none starts while the slot firewall rule is not in place (DEC-96,
    /// DEC-98). On Windows without slot accounts every dispatch is refused before any process starts (ADR-007
    /// rule 9): an attempt never runs under the agent's own account there.</summary>
    /// <summary>The log of a service: <paramref name="file"/> in <paramref name="folder"/>, appended, safe to share
    /// between threads.</summary>
    public static TextWriter ServiceLog(string folder, string file)
    {
        Directory.CreateDirectory(folder);
        var stream = new FileStream(Path.Combine(folder, file), FileMode.Append, FileAccess.Write, FileShare.Read);
        return TextWriter.Synchronized(new StreamWriter(stream, new System.Text.UTF8Encoding(false)) { AutoFlush = true });
    }

    /// <summary>Name of the agent's Windows service (the minimal installer of M3).</summary>
    public const string ServiceName = "AutomatRpaAgent";

    private static int RunAgent(string[] args, TextWriter error, IMachineKeyStore? keys, TimeProvider clock, CancellationToken stop)
    {
        if (!args.Contains("--service"))
        {
            return Serve(args, error, keys, clock, asService: false, stop);
        }

        if (!OperatingSystem.IsWindows())
        {
            error.WriteLine("--service runs only under the Windows service control manager");
            return Usage;
        }

        var rest = args.Where(a => a != "--service").ToArray();
        try
        {
            return AutomatRpa.Platform.Windows.WindowsService.Run(ServiceName, token =>
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(token, stop);
                // Under the service manager the standard error goes nowhere: the log is a file of the state folder (RNF-006).
                var stateIndex = Array.IndexOf(rest, "--state");
                var stateFolder = stateIndex >= 0 && stateIndex + 1 < rest.Length ? rest[stateIndex + 1] : DefaultStateDirectory();
                using var log = ServiceLog(Path.Combine(stateFolder, "logs"), "agent.log");
                try
                {
                    return Task.FromResult(Serve(rest, log, keys, clock, asService: true, both.Token));
                }
                catch (Exception e)
                {
                    log.WriteLine($"the agent stopped on an unexpected error: {e}");
                    throw;
                }
            });
        }
        catch (InvalidOperationException e)
        {
            error.WriteLine(e.Message);
            return Failed;
        }
    }

    private static int Serve(string[] args, TextWriter error, IMachineKeyStore? keys, TimeProvider clock, bool asService, CancellationToken stop)
    {
        var state = DefaultStateDirectory();
        uint slots = 1;
        var slotAccounts = new List<string>();
        string? python = null;
        var adminPipe = AgentAdminHost.PipeName;
        var disk = new AgentDiskLimits();
        long? attemptDisk = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--state" when i + 1 < args.Length:
                    state = args[++i];
                    break;
                case "--admin-pipe" when i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]):
                    adminPipe = args[++i];
                    break;
                case "--python" when i + 1 < args.Length:
                    python = args[++i];
                    break;
                case "--slot-account" when i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]):
                    slotAccounts.Add(args[++i]);
                    break;
                case "--slots" when i + 1 < args.Length && uint.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out slots) && slots > 0:
                    i++;
                    break;
                case "--attempt-disk-quota-mib" when i + 1 < args.Length && long.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var attemptMib):
                    attemptDisk = attemptMib << 20;
                    i++;
                    break;
                case "--disk-quota-gib" when i + 1 < args.Length && long.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var workGib):
                    disk = disk with { WorkBytes = workGib << 30 };
                    i++;
                    break;
                case "--min-free-gib" when i + 1 < args.Length && long.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var freeGib):
                    disk = disk with { MinFreeBytes = freeGib << 30 };
                    i++;
                    break;
                default:
                    error.WriteLine(Help);
                    return Usage;
            }
        }

        if (keys is null)
        {
            error.WriteLine("the agent needs Windows: its key is a non-exportable CNG key (DEC-94, DEC-119)");
            return Unavailable;
        }

        if (slotAccounts.Count > 0)
        {
            slots = (uint)slotAccounts.Count;
        }

        // The agent's local administration channel (ADR-013 item 9): slot password rotation (DEC-97), each call
        // audited to the core over the agent protocol.
        var audit = new CoreAgentAdminAudit(state, clock, error);
        var credentials = new AgentCredentialManager(state, keys, clock);
        var network = new NetworkAllowlistCache(clock);
        var drain = new AgentDrain();
        // The connections the slot rule blocks, from the Security log, audited by the core (CA-029.1, DEC-143).
        var processes = new Network.AttemptProcesses(clock);
        var blocked = OperatingSystem.IsWindows() && slotAccounts.Count > 0
            ? new Network.BlockedConnectionAudit(state, new BlockedConnectionLog(), processes, clock, error)
            : null;
        Microsoft.AspNetCore.Builder.WebApplication? admin = null;
        StoredSlotPasswords? passwords = null;
        if (OperatingSystem.IsWindows())
        {
            passwords = new StoredSlotPasswords(new SlotPasswordStore(Path.Combine(state, "slots.json")), slotAccounts);
            var options = new AgentAdminOptions(ProductVersion(), passwords, new ChannelEnrollment(credentials)) { Log = error.WriteLine, Network = network, Drain = drain };
            admin = AgentAdminHost.StartNamedPipeAsync(options, audit, adminPipe, stop).GetAwaiter().GetResult();
        }

        // As a service, the agent is enrolled and gets its slot passwords through its own channel (DEC-115,
        // DEC-97): it waits for both, serving the channel, instead of stopping, and so it does when the slots do not
        // log on yet (a rotation pending). No attempt runs meanwhile (fail closed).
        string? unready = null;
        bool Ready()
        {
            string? reason;
            try
            {
                reason = credentials.State is null ? "the agent is not enrolled: run 'automatrpa agent enroll' on this server"
                    : passwords?.Slots.FirstOrDefault(slot => !passwords.State(slot).HasPassword) is { } missing
                        ? $"the slot {missing} has no password: run 'automatrpa slot rotate-password {missing}' on this server"
                        : null;
            }
            catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException or CredentialException)
            {
                reason = $"the agent's state cannot be read ({e.GetType().Name}: {e.Message})";
            }

            if (reason is not null && reason != unready)
            {
                error.WriteLine($"{reason}; the agent waits and runs no attempt");
            }

            unready = reason;
            return reason is null;
        }

        using var logs = new AttemptLogShipper(clock);
        IAgentWork? attempts = null;
        while (attempts is null)
        {
            if (asService)
            {
                while (!Ready() && !stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(2)))
                {
                }

                if (stop.IsCancellationRequested)
                {
                    admin?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    return Ok;
                }
            }

            try
            {
                attempts = Attempts(state, slots, slotAccounts, python, credentials, logs, clock, error, network: network, processes: processes, disk: disk,
                    attemptDiskBytes: attemptDisk, drain: drain);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException
                or System.Security.Cryptography.CryptographicException)
            {
                error.WriteLine($"the agent cannot run attempts: {e.Message}");
                if (!asService)
                {
                    admin?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    return Failed;
                }

                // Keep serving the channel, so an administrator can fix the slots, and try again.
                if (stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)))
                {
                    admin?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    return Ok;
                }
            }
        }

        using var flushing = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var flush = logs.RunAsync(TimeSpan.FromMilliseconds(500), flushing.Token);
        var watch = blocked?.RunAsync(TimeSpan.FromSeconds(2), flushing.Token) ?? Task.CompletedTask;
        using var service = new AgentService(credentials, new AuditingWork(attempts, audit, blocked), new AgentServiceOptions(ProductVersion(), slots, []) { Network = network }, error, clock);
        try
        {
            var stopped = service.RunAsync(stop).GetAwaiter().GetResult();
            return stopped.Reason == RejectReason.Unspecified ? Ok : Failed;
        }
        catch (CredentialException e)
        {
            error.WriteLine(e.Message);
            return Failed;
        }
        finally
        {
            flushing.Cancel();
            flush.GetAwaiter().GetResult();
            watch.GetAwaiter().GetResult();
            admin?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>The enrollment of the agent's channel (DEC-115), with this process's credential manager.</summary>
    private sealed class ChannelEnrollment(AgentCredentialManager credentials) : IAgentEnrollment
    {
        public bool Enrolled => credentials.State is not null;

        public async Task<(string AgentId, string Environment)> EnrollAsync(Uri core, string token, string name, CancellationToken cancellation)
        {
            var enrolled = await credentials.EnrollAsync(core, token, name, ProductVersion(), cancellation).ConfigureAwait(false);
            return (enrolled.AgentId, enrolled.Environment);
        }
    }
}
