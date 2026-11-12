using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using AutomatRpa.Abstractions.Keys;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Agent.Admin;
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
          automatrpa-agent run [--state <folder>] [--slots <n>] [--slot-account <name>]...
            (connects to the core it enrolled with and renews its credential; stops on Ctrl+C or SIGTERM)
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

    /// <summary><c>run</c>: the agent connects with its enrolled credential and renews it (RF-012, DEC-94). Until the
    /// step-type catalog reaches the agent (RF-024), this build refuses every dispatch before any process starts
    /// (ADR-007 rule 9), so the core places the step elsewhere.</summary>
    private static int RunAgent(string[] args, TextWriter error, IMachineKeyStore? keys, TimeProvider clock, CancellationToken stop)
    {
        var state = DefaultStateDirectory();
        uint slots = 1;
        var slotAccounts = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--state" when i + 1 < args.Length:
                    state = args[++i];
                    break;
                case "--slot-account" when i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]):
                    slotAccounts.Add(args[++i]);
                    break;
                case "--slots" when i + 1 < args.Length && uint.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out slots) && slots > 0:
                    i++;
                    break;
                default:
                    error.WriteLine(Help);
                    return Usage;
            }
        }

        if (keys is null)
        {
            error.WriteLine("the agent needs Windows: its key is a CNG machine key (DEC-94)");
            return Unavailable;
        }

        if (slotAccounts.Count > 0)
        {
            slots = (uint)slotAccounts.Count;
        }

        // The agent's local administration channel (ADR-013 item 9): slot password rotation (DEC-97), each call
        // audited to the core over the agent protocol.
        var audit = new CoreAgentAdminAudit(state, clock, error);
        Microsoft.AspNetCore.Builder.WebApplication? admin = null;
        if (OperatingSystem.IsWindows())
        {
            var passwords = new StoredSlotPasswords(new SlotPasswordStore(Path.Combine(state, "slots.json")), slotAccounts);
            admin = AgentAdminHost.StartNamedPipeAsync(new AgentAdminOptions(ProductVersion(), passwords), audit, cancellation: stop).GetAwaiter().GetResult();
        }

        using var service = new AgentService(new AgentCredentialManager(state, keys, clock), new AuditingWork(new RefusingWork(), audit),
            new AgentServiceOptions(ProductVersion(), slots, []), error, clock);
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
            admin?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
