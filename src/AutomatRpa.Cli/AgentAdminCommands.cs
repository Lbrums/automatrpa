using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using AutomatRpa.Platform.Windows;
using AutomatRpa.Protocol.Admin.V1;
using Grpc.Core;
using Grpc.Net.Client;

namespace AutomatRpa.Cli;

/// <summary>Sets the password of an existing slot account on this server.</summary>
public delegate void SetSlotAccountPassword(string slot, ReadOnlySpan<char> password);

/// <summary>What the slot commands use besides the agent's channel; the tests replace them.</summary>
/// <param name="NewPassword">A new random slot password; the command zeroes it.</param>
/// <param name="SetAccountPassword">Sets it on the Windows account.</param>
/// <param name="AgentProcess">The process the agent's pipe server must be, in place of the agent service's
/// process from the service control manager.</param>
public sealed record SlotCommandServices(Func<char[]> NewPassword, SetSlotAccountPassword SetAccountPassword, Func<uint?>? AgentProcess = null);

/// <summary>The agent's local administration commands (ADR-013, item 9; RF-018): calls of the <c>AgentAdmin</c>
/// service of the agent on the same server, over the agent's pipe, whose server must be the agent service's
/// process. The slot password rotation of DEC-97: the CLI generates the password, the agent stages it, the CLI sets
/// it on the account, and the agent commits after a test logon. The password never appears on a command line, in
/// the environment or in the output.</summary>
public static class AgentAdminCommands
{
    /// <summary>The agent's socket on Linux when <c>--agent-socket</c> is not given.</summary>
    public const string DefaultSocket = "/run/automatrpa/agent-admin.sock";

    /// <summary>The agent's Windows service when <c>--agent-service</c> is not given (registered by the installer,
    /// M3).</summary>
    public const string DefaultAgentService = "AutomatRpaAgent";

    /// <summary>The agent's pipe on Windows when <c>--agent-pipe</c> is not given.</summary>
    public const string DefaultPipe = "automatrpa-agent-admin";

    /// <summary>The help lines.</summary>
    public const string Help = """
          automatrpa slot status
          automatrpa slot rotate-password <slot>
          automatrpa agent enroll --core <https://host:port> --name <agent name>
            (the one-time enrollment code is read from the standard input; the agent service enrolls itself)
          (the agent's channel; on Windows: [--agent-pipe <name>] [--agent-service <name>], an elevated terminal;
           on Linux, for development: [--agent-socket <path>])
        """;

    /// <summary>Runs <paramref name="args"/> when it is a slot command; null otherwise.</summary>
    public static int? TryRun(string[] args, TextWriter output, TextWriter error, SlotCommandServices? services = null, TextReader? input = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args is not ["slot", ..] and not ["agent", "enroll", ..])
        {
            return null;
        }

        var socket = DefaultSocket;
        var pipe = DefaultPipe;
        var service = DefaultAgentService;
        var rest = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--agent-socket" when i + 1 < args.Length:
                    socket = args[++i];
                    break;
                case "--agent-pipe" when i + 1 < args.Length:
                    pipe = args[++i];
                    break;
                case "--agent-service" when i + 1 < args.Length:
                    service = args[++i];
                    break;
                default:
                    rest.Add(args[i]);
                    break;
            }
        }

        services ??= WindowsServices();
        Func<AgentAdmin.AgentAdminClient, Task<int>>? command = rest.ToArray() switch
        {
            ["slot", "status"] => client => Status(client, output),
            ["agent", "enroll", "--core", var core, "--name", var name] => client => Enroll(client, core, name, input ?? Console.In, output, error),
            ["agent", "enroll", "--name", var name, "--core", var core] => client => Enroll(client, core, name, input ?? Console.In, output, error),
            ["slot", "rotate-password", var slot] when !slot.StartsWith("--", StringComparison.Ordinal) && services is not null =>
                client => Rotate(client, slot, services, output, error),
            _ => null,
        };
        if (command is null)
        {
            if (rest is ["slot", "rotate-password", _] && services is null)
            {
                error.WriteLine("rotating a slot password sets a Windows account's password: it runs on the agent's Windows server only");
                return AdminCommands.Unavailable;
            }

            return Program.Usage;
        }

        return OperatingSystem.IsWindows()
            ? RunOnPipe(command, pipe, service, services?.AgentProcess, error)
            : Run(command, SocketChannel(socket), socket, error);
    }

    /// <summary>DEC-97, in order: stage on the agent, set on the account, commit on the agent. A failure after the
    /// stage leaves the slot logging on with its previous password.</summary>
    private static async Task<int> Rotate(AgentAdmin.AgentAdminClient client, string slot, SlotCommandServices services, TextWriter output, TextWriter error)
    {
        var password = services.NewPassword();
        try
        {
            await client.StageSlotPasswordAsync(new StageSlotPasswordRequest { Slot = slot, Password = new string(password) }, Deadline()).ConfigureAwait(false);
            try
            {
                services.SetAccountPassword(slot, password);
            }
            catch (Win32Exception e)
            {
                error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"the account '{slot}' did not take the new password ({e.NativeErrorCode}: {e.Message}); it keeps the previous one, with which the agent still logs it on"));
                return AdminCommands.Failed;
            }
        }
        finally
        {
            Array.Clear(password);
        }

        await client.CommitSlotPasswordAsync(new CommitSlotPasswordRequest { Slot = slot }, Deadline()).ConfigureAwait(false);
        output.WriteLine($"slot '{slot}': password rotated");
        return Program.Ok;
    }

    /// <summary>DEC-115: the agent service enrolls itself with the code read here, so its key belongs to the
    /// service's account. The code travels only over the local pipe.</summary>
    private static async Task<int> Enroll(AgentAdmin.AgentAdminClient client, string core, string name, TextReader input, TextWriter output, TextWriter error)
    {
        var code = DomainCommands.ReadSecret(input, error, "one-time enrollment code");
        if (code.Length == 0)
        {
            error.WriteLine("no enrollment code was given on the standard input");
            return Program.Usage;
        }

        var enrolled = await client.EnrollAgentAsync(new EnrollAgentRequest { CoreUrl = core, Name = name, Token = code }, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(90))).ConfigureAwait(false);
        output.WriteLine($"enrolled as {enrolled.AgentId} in the {enrolled.Environment} environment");
        return Program.Ok;
    }

    private static async Task<int> Status(AgentAdmin.AgentAdminClient client, TextWriter output)
    {
        var status = await client.GetAgentStatusAsync(new GetAgentStatusRequest(), Deadline()).ConfigureAwait(false);
        output.WriteLine($"agent version: {status.ProductVersion}");
        foreach (var slot in status.Slots)
        {
            var state = !slot.HasPassword ? "no password stored" : slot.RotationPending ? "rotation pending" : "ok";
            output.WriteLine($"slot {slot.Name}: {state}");
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"caller: {status.Caller.User} ({status.Caller.Sid}), logon {status.Caller.Logon}, process {status.Caller.ProcessId}"));
        return Program.Ok;
    }

    private static SlotCommandServices? WindowsServices() =>
        OperatingSystem.IsWindows() ? new SlotCommandServices(SlotProvisioning.NewPassword, SetPassword) : null;

    private static void SetPassword(string slot, ReadOnlySpan<char> password)
    {
        if (OperatingSystem.IsWindows())
        {
            SlotProvisioning.SetPassword(slot, password);
        }
    }

    private static int Run(Func<AgentAdmin.AgentAdminClient, Task<int>> command, GrpcChannel channel, string endpoint, TextWriter error)
    {
        using (channel)
        {
            try
            {
                return command(new AgentAdmin.AgentAdminClient(channel)).GetAwaiter().GetResult();
            }
            catch (RpcException refused)
            {
                switch (refused.StatusCode)
                {
                    case StatusCode.Unavailable or StatusCode.DeadlineExceeded:
                        error.WriteLine($"the agent is not running or does not answer on '{endpoint}'");
                        return AdminCommands.Unavailable;
                    case StatusCode.PermissionDenied:
                        error.WriteLine(refused.Status.Detail);
                        return AdminCommands.NoPermission;
                    default:
                        error.WriteLine(refused.Status.Detail);
                        return AdminCommands.Failed;
                }
            }
        }
    }

    /// <summary>The command over the agent's pipe, sent only when its server is the agent service's process
    /// (ADR-013, rule 5).</summary>
    private static int RunOnPipe(Func<AgentAdmin.AgentAdminClient, Task<int>> command, string pipe, string service, Func<uint?>? agentProcess, TextWriter error)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        if (!File.Exists(@"\\.\pipe\" + pipe))
        {
            error.WriteLine($"the agent is not running: the pipe '{pipe}' is not served on this server");
            return AdminCommands.Unavailable;
        }

        uint? expected;
        try
        {
            expected = agentProcess is null ? AdminPipe.ServiceProcessId(service) : agentProcess();
        }
        catch (Win32Exception)
        {
            error.WriteLine($"the agent service '{service}' cannot be queried: run the terminal as administrator");
            return AdminCommands.NoPermission;
        }

        if (expected is null)
        {
            error.WriteLine($"the agent is not running: the service '{service}' is not running on this server");
            return AdminCommands.Unavailable;
        }

        uint? mismatch = null;
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = async (_, cancellation) =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    throw new PlatformNotSupportedException();
                }

                try
                {
                    return await AdminPipe.ConnectAsync(pipe, expected.Value, cancellation).ConfigureAwait(false);
                }
                catch (AdminPipeServerException e)
                {
                    mismatch = e.Server;
                    throw new IOException(e.Message, e);
                }
            },
        };
        using var refusal = new StringWriter(CultureInfo.InvariantCulture);
        var code = Run(command, GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true }), pipe, refusal);
        if (mismatch is { } server)
        {
            error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"the pipe '{pipe}' is served by process {server}, not by the agent service '{service}' (process {expected}): nothing was sent"));
            return AdminCommands.Unavailable;
        }

        error.Write(refusal.ToString());
        return code;
    }

    private static CallOptions Deadline() => new(deadline: DateTime.UtcNow.AddSeconds(30));

    private static GrpcChannel SocketChannel(string socket)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = async (_, cancellation) =>
            {
                var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await client.ConnectAsync(new UnixDomainSocketEndPoint(socket), cancellation).ConfigureAwait(false);
                    return new NetworkStream(client, ownsSocket: true);
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            },
        };
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
    }
}
