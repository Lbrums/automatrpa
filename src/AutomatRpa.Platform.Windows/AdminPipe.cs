using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AutomatRpa.Platform.Windows;

/// <summary>The client of a pipe of the local administration channel, as its token says (ADR-013, rules 3 and
/// 4). Nothing here comes from a message.</summary>
/// <param name="User">DOMAIN\user.</param>
/// <param name="Sid">The user's SID.</param>
/// <param name="Logon">The logon kind from the token's logon groups: <c>service</c>, <c>batch</c>,
/// <c>network</c>, <c>remote_interactive</c>, <c>interactive</c>, or <c>unknown</c>.</param>
/// <param name="ProcessId">The client process, as the pipe reports it.</param>
/// <param name="SessionId">The client's Windows session, as the pipe reports it.</param>
/// <param name="AdministratorsEnabled">Administrators (S-1-5-32-544) is in the token, enabled and not only for
/// deny: an elevated administrator, not a token filtered by UAC (F-2 of PoC-09).</param>
/// <param name="HighIntegrity">The token's mandatory label is high or system.</param>
/// <param name="System">The user is LOCAL SYSTEM.</param>
/// <param name="Remote">The pipe reports a client computer other than this one. The pipe already refuses remote
/// clients; this is the second check of F-3 of PoC-09.</param>
public sealed record PipeClient(
    string User, string Sid, string Logon, uint ProcessId, uint SessionId, bool AdministratorsEnabled, bool HighIntegrity, bool System, bool Remote);

/// <summary>The pipe's server is not the process it must be (ADR-013, rule 5): the connection was closed before
/// anything was sent.</summary>
public sealed class AdminPipeServerException(uint server, uint expected)
    : IOException($"the pipe is served by process {server}, not by process {expected}")
{
    /// <summary>The process that serves the pipe.</summary>
    public uint Server { get; } = server;
}

/// <summary>The Windows side of the local administration channel (ADR-013): the pipe's name and security, who
/// its client is, and the CLI's check that the pipe's server is the core's service (rule 5).</summary>
public static class AdminPipe
{
    /// <summary>The prefix of the channel's pipe; the core's pipe is this plus the installation id (rule 1).</summary>
    public const string NamePrefix = "automatrpa-admin-";

    private const uint TokenQuery = 0x0008;
    private const int TokenGroupsClass = 2;
    private const int TokenIntegrityLevelClass = 25;
    private const uint GroupEnabled = 0x4;
    private const uint GroupUseForDenyOnly = 0x10;
    private const int HighMandatoryRid = 0x3000;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ScStatusProcessInfo = 0;
    private const uint ServiceRunning = 4;
    private const int ErrorServiceDoesNotExist = 1060;

    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    /// <summary>The pipe of the installation <paramref name="installationId"/>.</summary>
    public static string Name(string installationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        return NamePrefix + installationId;
    }

    /// <summary>The pipe's security (rule 2, Q-13.1, the narrow DACL): the account this process runs as (the
    /// core's service account) owns it and has full control, as SYSTEM has; Administrators may read and write but
    /// not create instances; no one else is in it, and nothing is inherited. The default mandatory label (medium,
    /// no write up) keeps Low integrity processes out, the slot accounts' included (ADR-006).</summary>
    public static PipeSecurity Security()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(identity.User!);
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(LocalSystem, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(Administrators, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    /// <summary>The client of <paramref name="pipe"/>, read from its token while the server impersonates it. The
    /// CLI connects at the identification level, so the token can be read but not used to act as the client.</summary>
    /// <exception cref="Win32Exception">The token or the pipe's client cannot be read.</exception>
    public static PipeClient ReadClient(NamedPipeServerStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        var handle = pipe.SafePipeHandle;
        Check(GetNamedPipeClientProcessId(handle, out var processId));
        Check(GetNamedPipeClientSessionId(handle, out var sessionId));
        var remote = ClientComputer(handle) is { } computer && !string.Equals(computer, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        PipeClient? client = null;
        Exception? failure = null;
        // On a thread of its own: impersonating the client must never be left on a pool thread, which would then
        // act with the client's identification-level token (ERROR_BAD_IMPERSONATION_LEVEL on the next file).
        var reader = new Thread(() =>
        {
            try
            {
                pipe.RunAsClient(ReadToken);
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        reader.Start();
        reader.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }

        return client!;

        void ReadToken()
        {
            Check(OpenThreadToken(GetCurrentThread(), TokenQuery, openAsSelf: true, out var token));
            using (token)
            {
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                var groups = Groups(token);
                var user = identity.User!;
                client = new PipeClient(identity.Name, user.Value, Logon(groups), processId, sessionId,
                    groups.Any(g => g.Sid == Administrators && (g.Attributes & GroupEnabled) != 0 && (g.Attributes & GroupUseForDenyOnly) == 0),
                    IntegrityRid(token) >= HighMandatoryRid, user == LocalSystem, remote);
            }
        }
    }

    /// <summary>Connects to the pipe <paramref name="name"/> as the CLI must (rule 5): at the identification
    /// impersonation level, so the core reads the token but cannot act as the administrator, and keeping the
    /// connection only when the pipe's server is <paramref name="expectedServer"/>.</summary>
    /// <exception cref="AdminPipeServerException">Another process serves the pipe.</exception>
    public static async Task<NamedPipeClientStream> ConnectAsync(string name, uint expectedServer, CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await client.ConnectAsync(cancellation).ConfigureAwait(false);
            var server = ServerProcessId(client);
            return server == expectedServer ? client : throw new AdminPipeServerException(server, expectedServer);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The process that serves <paramref name="pipe"/>, as the pipe reports it (rule 5).</summary>
    public static uint ServerProcessId(NamedPipeClientStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        Check(GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId));
        return processId;
    }

    /// <summary>The process of the running service <paramref name="service"/> as the service control manager
    /// reports it, or null when the service does not exist or is not running (rule 5).</summary>
    public static uint? ServiceProcessId(string service)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        using var handle = OpenServiceW(manager, service, ServiceQueryStatus);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            return error == ErrorServiceDoesNotExist ? null : throw new Win32Exception(error);
        }

        // SERVICE_STATUS_PROCESS: dwCurrentState at offset 4, dwProcessId at offset 28.
        var status = new byte[36];
        Check(QueryServiceStatusEx(handle, ScStatusProcessInfo, status, status.Length, out _));
        return BitConverter.ToUInt32(status, 4) == ServiceRunning ? BitConverter.ToUInt32(status, 28) : null;
    }

    /// <summary>The channel's pipes served on this computer now, by name.</summary>
    public static IReadOnlyList<string> Served() =>
        [.. Directory.GetFiles(@"\\.\pipe\").Select(Path.GetFileName).OfType<string>()
            .Where(n => n.StartsWith(NamePrefix, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase)];

    private static string Logon(IReadOnlyList<(SecurityIdentifier Sid, uint Attributes)> groups)
    {
        (WellKnownSidType Type, string Name)[] kinds =
        [
            (WellKnownSidType.ServiceSid, "service"),
            (WellKnownSidType.BatchSid, "batch"),
            (WellKnownSidType.NetworkSid, "network"),
            (WellKnownSidType.RemoteLogonIdSid, "remote_interactive"),
            (WellKnownSidType.InteractiveSid, "interactive"),
        ];
        foreach (var (type, name) in kinds)
        {
            if (groups.Any(g => g.Sid.IsWellKnown(type)))
            {
                return name;
            }
        }

        return "unknown";
    }

    private static List<(SecurityIdentifier Sid, uint Attributes)> Groups(SafeAccessTokenHandle token)
    {
        var buffer = TokenInformation(token, TokenGroupsClass);
        try
        {
            // TOKEN_GROUPS: a DWORD count, padding to the pointer size, then SID_AND_ATTRIBUTES { PSID; DWORD }.
            var count = Marshal.ReadInt32(buffer);
            var entry = IntPtr.Size;
            var size = IntPtr.Size * 2;
            var groups = new List<(SecurityIdentifier, uint)>(count);
            for (var i = 0; i < count; i++)
            {
                var at = buffer + entry + (i * size);
                groups.Add((new SecurityIdentifier(Marshal.ReadIntPtr(at)), (uint)Marshal.ReadInt32(at + IntPtr.Size)));
            }

            return groups;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int IntegrityRid(SafeAccessTokenHandle token)
    {
        var buffer = TokenInformation(token, TokenIntegrityLevelClass);
        try
        {
            // TOKEN_MANDATORY_LABEL: SID_AND_ATTRIBUTES; the label's RID is the integrity level.
            var label = new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
            return int.Parse(label[(label.LastIndexOf('-') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static IntPtr TokenInformation(SafeAccessTokenHandle token, int kind)
    {
        GetTokenInformation(token, kind, IntPtr.Zero, 0, out var length);
        var buffer = Marshal.AllocHGlobal(length);
        if (!GetTokenInformation(token, kind, buffer, length, out _))
        {
            var error = Marshal.GetLastPInvokeError();
            Marshal.FreeHGlobal(buffer);
            throw new Win32Exception(error);
        }

        return buffer;
    }

    private static string? ClientComputer(SafePipeHandle handle)
    {
        // A local client has no computer name: the call fails (ERROR_PIPE_LOCAL).
        var name = new char[256];
        return GetNamedPipeClientComputerNameW(handle, name, (uint)(name.Length * sizeof(char)))
            ? new string(name, 0, Array.IndexOf(name, '\0') is var end and >= 0 ? end : name.Length)
            : null;
    }

    private static void Check(bool ok)
    {
        if (!ok)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientComputerNameW(SafePipeHandle pipe, [Out] char[] name, uint size);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentThread();

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr buffer, int length, out int returned);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ServiceHandle OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string service, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, int level, [Out] byte[] buffer, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    /// <summary>A service control manager or service handle.</summary>
    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
}
