using System.Globalization;
using System.Net.Sockets;
using AutomatRpa.Protocol.Admin.V1;
using Grpc.Core;
using Grpc.Net.Client;

namespace AutomatRpa.Cli;

/// <summary>The local administration commands (RF-018, ADR-013): each one is a call of the <c>LocalAdmin</c>
/// service of the core on the same server. The CLI never opens the core's files (AP-04, ADR-013 rule 7): when the
/// core does not answer it says so and stops. Who may run a command is decided by the core from the caller's
/// operating-system identity; the CLI only shows the refusal.</summary>
/// <remarks>Transport: the Unix socket on Linux, for development (rule 8). The Windows named pipe, with the check
/// that the pipe's server is the core's service (rule 5), comes with the Windows platform module.</remarks>
public static class AdminCommands
{
    /// <summary>The core's socket on Linux when <c>--admin-socket</c> is not given.</summary>
    public const string DefaultSocket = "/run/automatrpa/admin.sock";

    /// <summary>The core refused or could not do the command.</summary>
    public const int Failed = 1;

    /// <summary>The core is not running or its channel is not reachable (sysexits EX_UNAVAILABLE).</summary>
    public const int Unavailable = 69;

    /// <summary>The caller is not an elevated administrator or SYSTEM (sysexits EX_NOPERM).</summary>
    public const int NoPermission = 77;

    /// <summary>The help lines of the local administration commands.</summary>
    public const string Help = """
          automatrpa admin status [--admin-socket <path>]
          automatrpa vault rotate-master-key [--admin-socket <path>]
          automatrpa agent enrollment-code --environment <name> [--admin-socket <path>]
          automatrpa agent revoke <agent id> [--admin-socket <path>]
        """;

    /// <summary>Runs <paramref name="args"/> when it is a local administration command.</summary>
    /// <returns>The exit code, or null when <paramref name="args"/> is not one of these commands.</returns>
    public static int? TryRun(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        var socket = DefaultSocket;
        var rest = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--admin-socket" && i + 1 < args.Length)
            {
                socket = args[++i];
            }
            else
            {
                rest.Add(args[i]);
            }
        }

        Func<LocalAdmin.LocalAdminClient, Task<int>>? command = rest.ToArray() switch
        {
            ["admin", "status"] => client => Status(client, output),
            ["vault", "rotate-master-key"] => client => RotateMasterKey(client, output),
            ["agent", "enrollment-code", "--environment", var environment] => client => EnrollmentCode(client, environment, output, error),
            ["agent", "revoke", var agentId] when !agentId.StartsWith("--", StringComparison.Ordinal) => client => Revoke(client, agentId, output),
            _ => null,
        };
        if (command is null)
        {
            return args is ["admin" or "vault" or "agent", ..] ? Program.Usage : null;
        }

        if (OperatingSystem.IsWindows())
        {
            error.WriteLine("the local administration channel on Windows (named pipe) is not available in this build yet");
            return Unavailable;
        }

        using var channel = Channel(socket);
        try
        {
            return command(new LocalAdmin.LocalAdminClient(channel)).GetAwaiter().GetResult();
        }
        catch (RpcException refused)
        {
            return Refused(refused, socket, error);
        }
    }

    private static async Task<int> Status(LocalAdmin.LocalAdminClient client, TextWriter output)
    {
        var status = await client.GetStatusAsync(new GetStatusRequest(), Deadline()).ConfigureAwait(false);
        output.WriteLine($"version: {status.ProductVersion}");
        output.WriteLine($"vault open: {(status.VaultOpen ? "yes" : "no")}");
        output.WriteLine($"maintenance: {(status.Maintenance ? "yes" : "no")}");
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"caller: {status.Caller.User} ({status.Caller.Sid}), logon {status.Caller.Logon}, process {status.Caller.ProcessId}"));
        return Program.Ok;
    }

    private static async Task<int> RotateMasterKey(LocalAdmin.LocalAdminClient client, TextWriter output)
    {
        // No deadline: the rotation is one transaction the core never cancels half way (ADR-012, decision 4).
        using var call = client.RotateMasterKey(new RotateMasterKeyRequest());
        await foreach (var progress in call.ResponseStream.ReadAllAsync().ConfigureAwait(false))
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{progress.Stage} {progress.Percent}%"));
            if (progress.Done)
            {
                output.WriteLine($"new master key: {progress.Result}");
            }
        }

        return Program.Ok;
    }

    /// <summary>Writes the token alone on the standard output, so it can be piped to the agent's server, and its
    /// expiry on the standard error (DEC-94, rule 1). The token is never an argument of any command.</summary>
    private static async Task<int> EnrollmentCode(LocalAdmin.LocalAdminClient client, string environment, TextWriter output, TextWriter error)
    {
        var code = await client.CreateEnrollmentCodeAsync(new CreateEnrollmentCodeRequest { Environment = environment }, Deadline()).ConfigureAwait(false);
        output.WriteLine(code.Token);
        error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"one-time enrollment code for '{environment}', valid until {DateTimeOffset.FromUnixTimeMilliseconds(code.ExpiresAtUnixMs):yyyy-MM-ddTHH:mm:ssZ}"));
        return Program.Ok;
    }

    private static async Task<int> Revoke(LocalAdmin.LocalAdminClient client, string agentId, TextWriter output)
    {
        await client.RevokeAgentAsync(new RevokeAgentRequest { AgentId = agentId }, Deadline()).ConfigureAwait(false);
        output.WriteLine($"agent {agentId} revoked");
        return Program.Ok;
    }

    private static int Refused(RpcException refused, string socket, TextWriter error)
    {
        switch (refused.StatusCode)
        {
            case StatusCode.Unavailable or StatusCode.DeadlineExceeded:
                error.WriteLine($"the core is not running or does not answer on '{socket}'");
                return Unavailable;
            case StatusCode.PermissionDenied:
                error.WriteLine(refused.Status.Detail);
                return NoPermission;
            default:
                error.WriteLine(refused.Status.Detail);
                return Failed;
        }
    }

    private static CallOptions Deadline() => new(deadline: DateTime.UtcNow.AddSeconds(30));

    private static GrpcChannel Channel(string socket)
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
