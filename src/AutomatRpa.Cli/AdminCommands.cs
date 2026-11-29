using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using AutomatRpa.Platform.Windows;
using AutomatRpa.Protocol.Admin.V1;
using Grpc.Core;
using Grpc.Net.Client;

namespace AutomatRpa.Cli;

/// <summary>The local administration commands (RF-018, ADR-013): each one is a call of the <c>LocalAdmin</c>
/// service of the core on the same server. The CLI never opens the core's files (AP-04, ADR-013 rule 7): when the
/// core does not answer it says so and stops. Who may run a command is decided by the core from the caller's
/// operating-system identity; the CLI only shows the refusal.</summary>
/// <remarks>Transport: on Windows the core's named pipe (rules 1 and 5), reached at the identification
/// impersonation level and used only when the process serving it is the core's service as the service control
/// manager reports it; on Linux the Unix socket, for development (rule 8).</remarks>
public static class AdminCommands
{
    /// <summary>The core's socket on Linux when <c>--admin-socket</c> is not given.</summary>
    public const string DefaultSocket = "/run/automatrpa/admin.sock";

    /// <summary>The core's Windows service when <c>--core-service</c> is not given. The installer (M3) registers it
    /// under this name.</summary>
    public const string DefaultCoreService = "AutomatRpaCore";

    /// <summary>The core refused or could not do the command.</summary>
    public const int Failed = 1;

    /// <summary>The core is not running or its channel is not reachable (sysexits EX_UNAVAILABLE).</summary>
    public const int Unavailable = 69;

    /// <summary>The caller is not an elevated administrator or SYSTEM (sysexits EX_NOPERM).</summary>
    public const int NoPermission = 77;

    /// <summary>The help lines of the local administration commands.</summary>
    public const string Help = """
          automatrpa admin status
          automatrpa vault rotate-master-key
          automatrpa agent enrollment-code --environment <name>
          automatrpa agent revoke <agent id>
          automatrpa mode set mixed --admin <user name>
          automatrpa audit retention [--days <30 or more> | --keep-all]
          automatrpa promotion self-approval [--allow | --refuse]
          automatrpa directory show | clear
          automatrpa directory set --host <domain controller>... [--port 636] --base-dn <DN> --domain <UPN suffix>
        """ + "\n" + SetupCommands.Help + BackupCommands.Help + CatalogCommands.Help + PromotionCommands.Help + """
          (on Windows: [--admin-pipe <name>] [--core-service <name>], an elevated terminal;
           on Linux, for development: [--admin-socket <path>])
        """;

    /// <summary>Runs <paramref name="args"/> when it is a local administration command.</summary>
    /// <returns>The exit code, or null when <paramref name="args"/> is not one of these commands.</returns>
    public static int? TryRun(string[] args, TextWriter output, TextWriter error) => TryRun(args, output, error, null);

    /// <summary>Runs <paramref name="args"/> when it is a local administration command.</summary>
    /// <param name="args">The command line.</param>
    /// <param name="output">The standard output.</param>
    /// <param name="error">The standard error.</param>
    /// <param name="coreProcess">On Windows, gives the process the pipe's server must be, in place of the core
    /// service's process from the service control manager; for the tests, which serve the pipe themselves.</param>
    /// <returns>The exit code, or null when <paramref name="args"/> is not one of these commands.</returns>
    public static int? TryRun(string[] args, TextWriter output, TextWriter error, Func<uint?>? coreProcess) => TryRun(args, null, output, error, coreProcess);

    /// <summary>Runs <paramref name="args"/> when it is a local administration command.</summary>
    /// <param name="args">The command line.</param>
    /// <param name="input">Where the secrets of the setup commands come from; null for the standard input.</param>
    /// <param name="output">The standard output.</param>
    /// <param name="error">The standard error.</param>
    /// <param name="coreProcess">As in the overload without <paramref name="input"/>.</param>
    /// <returns>The exit code, or null when <paramref name="args"/> is not one of these commands.</returns>
    public static int? TryRun(string[] args, TextReader? input, TextWriter output, TextWriter error, Func<uint?>? coreProcess)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        var socket = DefaultSocket;
        string? pipe = null;
        var service = DefaultCoreService;
        var rest = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--admin-socket" when i + 1 < args.Length:
                    socket = args[++i];
                    break;
                case "--admin-pipe" when i + 1 < args.Length:
                    pipe = args[++i];
                    break;
                case "--core-service" when i + 1 < args.Length:
                    service = args[++i];
                    break;
                default:
                    rest.Add(args[i]);
                    break;
            }
        }

        Func<LocalAdmin.LocalAdminClient, Task<int>>? command = rest.ToArray() switch
        {
            ["admin", "status"] => client => Status(client, output),
            ["vault", "rotate-master-key"] => client => RotateMasterKey(client, output),
            ["agent", "enrollment-code", "--environment", var environment] => client => EnrollmentCode(client, environment, output, error),
            ["agent", "revoke", var agentId] when !agentId.StartsWith("--", StringComparison.Ordinal) => client => Revoke(client, agentId, output),
            ["mode", "set", var mode, "--admin", var administrator] => client => ChangeMode(client, mode, administrator, output),
            ["audit", "retention"] => client => AuditRetention(client, null, output),
            ["audit", "retention", "--days", var days] when uint.TryParse(days, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) =>
                client => AuditRetention(client, parsed, output),
            ["audit", "retention", "--keep-all"] => client => AuditRetention(client, 0, output),
            ["promotion", "self-approval"] => client => SelfApproval(client, null, output),
            ["promotion", "self-approval", "--allow"] => client => SelfApproval(client, true, output),
            ["promotion", "self-approval", "--refuse"] => client => SelfApproval(client, false, output),
            ["directory", "show"] => client => Directory(client, null, output),
            ["directory", "clear"] => client => Directory(client, new DirectorySettings(), output),
            ["directory", "set", .. var options] when DirectoryOptions(options) is { } settings => client => Directory(client, settings, output),
            ["mode", "set", "--admin", var administrator, var mode] => client => ChangeMode(client, mode, administrator, output),
            var other => SetupCommands.TryParse(other, input, output, error) ?? BackupCommands.TryParse(other, input, output, error) ?? CatalogCommands.TryParse(other, output, error)
                ?? PromotionCommands.TryParse(other, service, output, error),
        };
        if (command is null)
        {
            return args is ["admin" or "vault" or "agent" or "mode" or "audit" or "directory" or "promotion", ..] ? Program.Usage : null;
        }

        return OperatingSystem.IsWindows()
            ? RunOnPipe(command, pipe, service, coreProcess, error)
            : Run(command, SocketChannel(socket), socket, error);
    }

    private static int Run(Func<LocalAdmin.LocalAdminClient, Task<int>> command, GrpcChannel channel, string endpoint, TextWriter error)
    {
        using (channel)
        {
            try
            {
                return command(new LocalAdmin.LocalAdminClient(channel)).GetAwaiter().GetResult();
            }
            catch (RpcException refused)
            {
                return Refused(refused, endpoint, error);
            }
        }
    }

    /// <summary>The command over the core's named pipe (ADR-013, rules 1 and 5). Without <c>--admin-pipe</c>,
    /// the one channel pipe served on this server. The pipe's server must be the process of the running core
    /// service; otherwise nothing is sent (F-5 of PoC-09: another process could take the pipe's name while the
    /// core is stopped).</summary>
    private static int RunOnPipe(Func<LocalAdmin.LocalAdminClient, Task<int>> command, string? pipe, string service, Func<uint?>? coreProcess, TextWriter error)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        if (pipe is null)
        {
            var served = AdminPipe.Served();
            if (served.Count != 1)
            {
                error.WriteLine(served.Count == 0
                    ? "the core is not running: no local administration pipe is served on this server"
                    : $"several local administration pipes are served on this server ({string.Join(", ", served)}); choose one with --admin-pipe");
                return served.Count == 0 ? Unavailable : Program.Usage;
            }

            pipe = served[0];
        }
        else if (!AdminPipe.Served().Contains(pipe, StringComparer.OrdinalIgnoreCase))
        {
            // Connecting to a pipe that does not exist would wait for the whole connect timeout.
            error.WriteLine($"the core is not running: the pipe '{pipe}' is not served on this server");
            return Unavailable;
        }

        uint? expected;
        try
        {
            expected = coreProcess is null ? AdminPipe.ServiceProcessId(service) : coreProcess();
        }
        catch (Win32Exception)
        {
            error.WriteLine($"the core service '{service}' cannot be queried: local administration needs an administrator of this server with an elevated token, or SYSTEM (run the terminal as administrator)");
            return NoPermission;
        }

        if (expected is null)
        {
            error.WriteLine($"the core is not running: the service '{service}' is not running on this server");
            return Unavailable;
        }

        var check = new ServerCheck(expected.Value);
        using var refusal = new StringWriter(CultureInfo.InvariantCulture);
        var code = Run(command, PipeChannel(pipe, check), pipe, refusal);
        if (check.Mismatch is { } server)
        {
            error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"the pipe '{pipe}' is served by process {server}, not by the core service '{service}' (process {expected}): nothing was sent"));
            return Unavailable;
        }

        error.Write(refusal.ToString());
        return code;
    }

    private static async Task<int> Status(LocalAdmin.LocalAdminClient client, TextWriter output)
    {
        var status = await client.GetStatusAsync(new GetStatusRequest(), Deadline()).ConfigureAwait(false);
        output.WriteLine($"version: {status.ProductVersion}");
        output.WriteLine($"vault open: {(status.VaultOpen ? "yes" : "no")}");
        output.WriteLine($"maintenance: {(status.Maintenance ? "yes" : "no")}");
        output.WriteLine($"configured: {(status.Configured ? $"yes, {status.InstallationMode} ({status.InstallationId})" : "no")}");
        if (status.TlsKeyFingerprint.Length > 0)
        {
            output.WriteLine($"tls key fingerprint: {status.TlsKeyFingerprint}");
        }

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

    /// <summary>Changes the installation's mode (RF-026, DEC-35, DEC-134), audited with the operating-system user.</summary>
    private static async Task<int> ChangeMode(LocalAdmin.LocalAdminClient client, string mode, string administrator, TextWriter output)
    {
        var changed = await client.ChangeModeAsync(new ChangeModeRequest { Mode = mode, Administrator = administrator }, Deadline()).ConfigureAwait(false);
        output.WriteLine($"the installation is now in {changed.Mode} mode; environment '{changed.AddedEnvironment}' added, administered by {administrator}");
        return Program.Ok;
    }

    /// <summary>Shows or sets the audit trail's retention (RF-020, DEC-135); 0 keeps every record.</summary>
    private static async Task<int> AuditRetention(LocalAdmin.LocalAdminClient client, uint? days, TextWriter output)
    {
        var retention = days is null
            ? await client.GetAuditRetentionAsync(new GetAuditRetentionRequest(), Deadline()).ConfigureAwait(false)
            : await client.SetAuditRetentionAsync(new AuditRetention { Days = days.Value }, Deadline()).ConfigureAwait(false);
        output.WriteLine(retention.Days == 0
            ? "the audit trail keeps every record"
            : string.Create(CultureInfo.InvariantCulture, $"the audit trail keeps each record for {retention.Days} days"));
        return Program.Ok;
    }

    /// <summary>Shows, allows or refuses self-approval of a promotion (RF-027, DEC-27, DEC-53).</summary>
    private static async Task<int> SelfApproval(LocalAdmin.LocalAdminClient client, bool? allowed, TextWriter output)
    {
        var setting = allowed is null
            ? await client.GetSelfApprovalAsync(new GetSelfApprovalRequest(), Deadline()).ConfigureAwait(false)
            : await client.SetSelfApprovalAsync(new SelfApproval { Allowed = allowed.Value }, Deadline()).ConfigureAwait(false);
        output.WriteLine(setting.Allowed
            ? "the requester of a promotion may approve it (recorded and flagged); refusing it is recommended in production"
            : "the requester of a promotion may not approve it");
        return Program.Ok;
    }

    /// <summary>The settings of <c>directory set</c>, or null when an option is missing, repeated or unknown.</summary>
    private static DirectorySettings? DirectoryOptions(string[] options)
    {
        if (options.Length % 2 != 0)
        {
            return null;
        }

        var settings = new DirectorySettings();
        for (var i = 0; i < options.Length; i += 2)
        {
            var value = options[i + 1];
            switch (options[i])
            {
                case "--host":
                    settings.Hosts.Add(value);
                    break;
                case "--port" when settings.Port == 0 && uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535:
                    settings.Port = port;
                    break;
                case "--base-dn" when settings.BaseDn.Length == 0:
                    settings.BaseDn = value;
                    break;
                case "--domain" when settings.Domain.Length == 0:
                    settings.Domain = value;
                    break;
                default:
                    return null;
            }
        }

        return Complete(settings);

        static DirectorySettings? Complete(DirectorySettings settings) =>
            settings.Hosts.Count > 0 && settings.BaseDn.Length > 0 && settings.Domain.Length > 0 ? settings : null;
    }

    /// <summary>Shows, sets or clears the Active Directory people log in with (RF-019, DEC-137).</summary>
    private static async Task<int> Directory(LocalAdmin.LocalAdminClient client, DirectorySettings? settings, TextWriter output)
    {
        var current = settings is null
            ? await client.GetDirectoryAsync(new GetDirectoryRequest(), Deadline()).ConfigureAwait(false)
            : await client.SetDirectoryAsync(settings, Deadline()).ConfigureAwait(false);
        output.WriteLine(current.Hosts.Count == 0
            ? "no directory: people log in with local accounts only"
            : string.Create(CultureInfo.InvariantCulture, $"directory {string.Join(", ", current.Hosts)} port {current.Port} base {current.BaseDn} domain {current.Domain} (LDAPS)"));
        return Program.Ok;
    }

    private static int Refused(RpcException refused, string endpoint, TextWriter error)
    {
        switch (refused.StatusCode)
        {
            case StatusCode.Unavailable or StatusCode.DeadlineExceeded:
                error.WriteLine($"the core is not running or does not answer on '{endpoint}'");
                return Unavailable;
            case StatusCode.PermissionDenied:
                error.WriteLine(refused.Status.Detail);
                return NoPermission;
            default:
                error.WriteLine(refused.Status.Detail);
                return Failed;
        }
    }

    internal static CallOptions Deadline() => new(deadline: DateTime.UtcNow.AddSeconds(30));

    /// <summary>A channel whose connections go to the pipe <paramref name="pipe"/> only when its server is the
    /// expected process (<see cref="AdminPipe.ConnectAsync"/>).</summary>
    private static GrpcChannel PipeChannel(string pipe, ServerCheck check)
    {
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
                    return await AdminPipe.ConnectAsync(pipe, check.Expected, cancellation).ConfigureAwait(false);
                }
                catch (AdminPipeServerException e)
                {
                    check.Mismatch = e.Server;
                    throw new IOException(e.Message, e);
                }
            },
        };
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
    }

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

    /// <summary>The process the pipe's server must be, and the one found when it was another.</summary>
    private sealed class ServerCheck(uint expected)
    {
        public uint Expected => expected;

        public uint? Mismatch { get; set; }
    }
}
