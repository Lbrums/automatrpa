using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Poc.Admin;

/// <summary>The few Win32 calls the channel needs that .NET does not wrap: pipe client and server process ids,
/// token elevation and integrity, and the SCM process id of a service.</summary>
public static unsafe class Win32
{
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeClientSessionId(SafeHandle pipe, out uint session);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetNamedPipeClientComputerNameW(SafeHandle pipe, StringBuilder name, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr info, int length, out int returned);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenSCManagerW(string? machine, string? db, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool CloseServiceHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool QueryServiceStatusEx(IntPtr svc, int level, byte* buffer, int size, out int needed);
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x0008;
    const int TokenUser = 1, TokenElevationType = 18, TokenIntegrityLevel = 25;

    public static uint ClientPid(SafeHandle pipe) => GetNamedPipeClientProcessId(pipe, out var pid) ? pid : 0;
    public static uint ClientSession(SafeHandle pipe) => GetNamedPipeClientSessionId(pipe, out var s) ? s : uint.MaxValue;
    public static uint ServerPid(SafeHandle pipe) => GetNamedPipeServerProcessId(pipe, out var pid) ? pid : throw new Win32Exception();

    /// <summary>Null when the client is local; the computer name when it connected over SMB.</summary>
    public static string? ClientComputer(SafeHandle pipe)
    {
        var sb = new StringBuilder(256);
        return GetNamedPipeClientComputerNameW(pipe, sb, 256) ? sb.ToString() : null;
    }

    public static string ProcessImage(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return $"(open failed: {Marshal.GetLastWin32Error()})";
        try
        {
            var sb = new StringBuilder(1024); var n = sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref n) ? sb.ToString() : $"(query failed: {Marshal.GetLastWin32Error()})";
        }
        finally { CloseHandle(h); }
    }

    /// <summary>User SID of a process, or an error text (a service's token may not be readable by others).</summary>
    public static string ProcessUserSid(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return $"error:OpenProcess:{Marshal.GetLastWin32Error()}";
        try
        {
            if (!OpenProcessToken(h, TOKEN_QUERY, out var tok)) return $"error:OpenProcessToken:{Marshal.GetLastWin32Error()}";
            try { return TokenUserSid(tok); } finally { CloseHandle(tok); }
        }
        finally { CloseHandle(h); }
    }

    static string TokenUserSid(IntPtr token)
    {
        var buf = TokenInfo(token, TokenUser);
        try { return new SecurityIdentifier(Marshal.ReadIntPtr(buf)).Value; } finally { Marshal.FreeHGlobal(buf); }
    }

    static IntPtr TokenInfo(IntPtr token, int cls)
    {
        GetTokenInformation(token, cls, IntPtr.Zero, 0, out var n);
        var buf = Marshal.AllocHGlobal(n);
        if (!GetTokenInformation(token, cls, buf, n, out _)) { Marshal.FreeHGlobal(buf); throw new Win32Exception(); }
        return buf;
    }

    public static string Elevation(IntPtr token)
    {
        var buf = TokenInfo(token, TokenElevationType);
        try { return Marshal.ReadInt32(buf) switch { 1 => "default", 2 => "full", 3 => "limited", var v => $"?{v}" }; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public static string Integrity(IntPtr token)
    {
        var buf = TokenInfo(token, TokenIntegrityLevel);
        try
        {
            var sid = new SecurityIdentifier(Marshal.ReadIntPtr(buf));
            var rid = int.Parse(sid.Value[(sid.Value.LastIndexOf('-') + 1)..]);
            return rid switch { < 0x2000 => "low", < 0x3000 => "medium", < 0x4000 => "high", _ => "system" };
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>Process id the SCM reports for a running service, 0 when it is not running.</summary>
    public static uint ServicePid(string service)
    {
        var scm = OpenSCManagerW(null, null, 0x0001 /* SC_MANAGER_CONNECT */);
        if (scm == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var svc = OpenServiceW(scm, service, 0x0004 /* SERVICE_QUERY_STATUS */);
            if (svc == IntPtr.Zero) throw new Win32Exception();
            try
            {
                var b = stackalloc byte[36];
                if (!QueryServiceStatusEx(svc, 0, b, 36, out _)) throw new Win32Exception();
                return *(uint*)(b + 28); // SERVICE_STATUS_PROCESS.dwProcessId
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }
}
