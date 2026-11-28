using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AutomatRpa.Platform.Windows;

/// <summary>One slot of the agent (ADR-006, rules 1 and 2): a local account the agent logged on once, as a batch
/// logon (never a service logon, F-1 of PoC-04), whose token it duplicates and lowers to Low integrity for each
/// attempt.</summary>
public sealed class SlotAccount : IDisposable
{
    private const int LogonBatch = 4;
    private const int ProviderDefault = 0;
    private const uint MaximumAllowed = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenIntegrityLevelClass = 25;
    private const uint SeGroupIntegrity = 0x20;

    private static readonly SecurityIdentifier LowLabel = new("S-1-16-4096");

    private readonly SafeAccessTokenHandle token;

    private SlotAccount(string name, SecurityIdentifier sid, SafeAccessTokenHandle token)
    {
        Name = name;
        Sid = sid;
        this.token = token;
    }

    /// <summary>The account's name on this server.</summary>
    public string Name { get; }

    /// <summary>The account's SID.</summary>
    public SecurityIdentifier Sid { get; }

    /// <summary>Logs the slot on as a batch logon. The password is read from <paramref name="password"/> only: the
    /// caller zeroes it, and the unmanaged copy is zeroed here (F-11).</summary>
    /// <exception cref="Win32Exception">The logon was refused.</exception>
    public static SlotAccount LogOn(string name, ReadOnlySpan<char> password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier));
        using var secret = new UnmanagedSecret(password);
        if (!LogonUserW(name, ".", secret.Pointer, LogonBatch, ProviderDefault, out var token))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var account = new SlotAccount(name, sid, token);
        // Ends what a previous run of the agent left under the slot; also runs the sweep once, so its code is
        // ready before an attempt ends (F-14).
        account.EndProcesses();
        return account;
    }

    /// <summary>Ends every process running under the slot account (ADR-006, rule 6). The agent calls it once the
    /// attempt's Job is ended, so any process left is one that ran outside the Job. It opens the processes while
    /// impersonating the slot, whose own processes grant it access, and returns how many it ended.</summary>
    /// <exception cref="InvalidOperationException">A process of the slot was still running after the sweep.</exception>
    public int EndProcesses()
    {
        var sid = new byte[Sid.BinaryLength];
        Sid.GetBinaryForm(sid, 0);
        var ended = 0;
        var left = new List<string>();
        WindowsIdentity.RunImpersonated(token, () =>
        {
            // A process's console host (conhost.exe) runs under the slot too and can outlive the terminate of the
            // first pass for a moment: sweep again until nothing is left, a few times at most.
            for (var pass = 0; pass < 5; pass++)
            {
                left.Clear();
                ended += SlotProcesses.Sweep(sid, terminate: true, left);
                if (SlotProcesses.Sweep(sid, terminate: false, left) == 0 && left.Count == 0)
                {
                    break;
                }

                Thread.Sleep(200);
            }
        });
        return left.Count == 0 ? ended
            : throw new InvalidOperationException($"processes of slot {Name} still run after the sweep: {string.Join(", ", left)}");
    }

    /// <summary>A new primary token of the slot, lowered to Low integrity (ADR-006, rule 2): the step writes only to
    /// objects labelled Low, its attempt directory.</summary>
    internal SafeAccessTokenHandle LowIntegrityToken()
    {
        if (!DuplicateTokenEx(token, MaximumAllowed, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out var lowered))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var sid = new byte[LowLabel.BinaryLength];
        LowLabel.GetBinaryForm(sid, 0);
        var size = (IntPtr.Size * 2) + sid.Length;
        var label = Marshal.AllocHGlobal(size);
        try
        {
            // TOKEN_MANDATORY_LABEL { SID_AND_ATTRIBUTES { PSID Sid; DWORD Attributes; } } followed by the SID.
            var sidAt = label + (IntPtr.Size * 2);
            Marshal.Copy(sid, 0, sidAt, sid.Length);
            Marshal.WriteIntPtr(label, sidAt);
            Marshal.WriteInt32(label + IntPtr.Size, (int)SeGroupIntegrity);
            if (!SetTokenInformation(lowered, TokenIntegrityLevelClass, label, size))
            {
                var error = Marshal.GetLastPInvokeError();
                lowered.Dispose();
                throw new Win32Exception(error);
            }

            return lowered;
        }
        finally
        {
            Marshal.FreeHGlobal(label);
        }
    }

    /// <inheritdoc />
    public void Dispose() => token.Dispose();

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUserW(string user, string domain, IntPtr password, int logonType, int provider, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, IntPtr attributes, int impersonation, int type, out SafeAccessTokenHandle duplicate);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr information, int length);
}

/// <summary>The processes of one account, found and ended with the impersonated slot's own access (ADR-006, rule
/// 6). Only native calls and types already loaded run while impersonating: the slot cannot read the agent's files
/// (F-14).</summary>
internal static class SlotProcesses
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint Terminate = 0x1;
    private const uint Synchronize = 0x100000;
    private const uint TokenQuery = 0x8;
    private const int TokenUser = 1;
    private const uint WaitObject0 = 0;

    /// <summary>Counts the processes whose user is <paramref name="sid"/> and, when <paramref name="terminate"/>,
    /// ends each one and waits for it.</summary>
    internal static int Sweep(byte[] sid, bool terminate, List<string>? running = null)
    {
        var pids = new uint[4096];
        if (!K32EnumProcesses(pids, (uint)(pids.Length * sizeof(uint)), out var bytes))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var found = 0;
        var buffer = new byte[256];
        for (var i = 0; i < bytes / sizeof(uint); i++)
        {
            var process = OpenProcess(QueryLimitedInformation | Terminate | Synchronize, false, pids[i]);
            if (process == IntPtr.Zero)
            {
                // Not the slot's, or already gone.
                continue;
            }

            try
            {
                // An ended process stays open while someone holds a handle to it (the attempt's host does): it is
                // not running, so it does not count.
                if (WaitForSingleObject(process, 0) == WaitObject0 || !RunsAs(process, sid, buffer))
                {
                    continue;
                }

                found++;
                if (terminate)
                {
                    if (TerminateProcess(process, 1))
                    {
                        _ = WaitForSingleObject(process, 5000);
                    }
                    else
                    {
                        running?.Add($"{pids[i]} (terminate refused, error {Marshal.GetLastPInvokeError()})");
                    }
                }
                else
                {
                    running?.Add($"{pids[i]} {ImageName(process)}");
                }
            }
            finally
            {
                _ = CloseHandle(process);
            }
        }

        return found;
    }

    private static string ImageName(IntPtr process)
    {
        var name = new char[1024];
        var length = name.Length;
        return QueryFullProcessImageNameW(process, 0, name, ref length) ? Path.GetFileName(new string(name, 0, length)) : "?";
    }

    private static bool RunsAs(IntPtr process, byte[] sid, byte[] buffer)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token))
        {
            return false;
        }

        try
        {
            // TOKEN_USER { SID_AND_ATTRIBUTES { PSID Sid; DWORD Attributes; } } with the SID after it.
            var info = Marshal.AllocHGlobal(buffer.Length);
            try
            {
                if (!GetTokenInformation(token, TokenUser, info, buffer.Length, out _))
                {
                    return false;
                }

                var user = Marshal.ReadIntPtr(info);
                if (GetLengthSid(user) != sid.Length)
                {
                    return false;
                }

                Marshal.Copy(user, buffer, 0, sid.Length);
                return buffer.AsSpan(0, sid.Length).SequenceEqual(sid);
            }
            finally
            {
                Marshal.FreeHGlobal(info);
            }
        }
        finally
        {
            _ = CloseHandle(token);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EnumProcesses([Out] uint[] processIds, uint size, out uint returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr information, int length, out int returned);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetLengthSid(IntPtr sid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] name, ref int size);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Creates, updates and removes the slot accounts and their rights (ADR-006, rule 1): a local user with
/// no group beyond the default, a long random password that never expires, the right to log on as a batch job, and
/// denied interactive, network and remote desktop logon. The installer and the local CLI use it; it needs an
/// administrator.</summary>
public static class SlotProvisioning
{
    private const int UserPrivUser = 1;
    private const uint FlagScript = 0x1;
    private const uint FlagPasswordCantChange = 0x40;
    private const uint FlagDontExpirePassword = 0x10000;
    private const int UserExists = 2224;
    private const int UserNotFound = 2221;
    private const uint PolicyCreateAccount = 0x10;
    private const uint PolicyLookupNames = 0x800;

    private static readonly string[] Rights =
        ["SeBatchLogonRight", "SeDenyInteractiveLogonRight", "SeDenyNetworkLogonRight", "SeDenyRemoteInteractiveLogonRight"];

    private const string Lower = "abcdefghijkmnopqrstuvwxyz";
    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Digits = "23456789";
    private const string Symbols = "!#%+-.:=?@_~";

    /// <summary>A new random slot password of 40 characters, with each class of the Windows complexity rule. The
    /// caller zeroes the array once the password is stored and used (F-11).</summary>
    public static char[] NewPassword()
    {
        const string all = Lower + Upper + Digits + Symbols;
        var password = System.Security.Cryptography.RandomNumberGenerator.GetItems<char>(all, 40);
        // One of each class at random distinct places, so the complexity rule always holds.
        var places = Enumerable.Range(0, 40).ToArray();
        System.Security.Cryptography.RandomNumberGenerator.Shuffle(places.AsSpan());
        string[] classes = [Lower, Upper, Digits, Symbols];
        for (var i = 0; i < classes.Length; i++)
        {
            password[places[i]] = System.Security.Cryptography.RandomNumberGenerator.GetItems<char>(classes[i], 1)[0];
        }

        return password;
    }

    /// <summary>Creates the slot <paramref name="name"/>, or sets its password when it exists, and grants its
    /// rights.</summary>
    /// <exception cref="Win32Exception">Windows refused (the caller is not an administrator, for example).</exception>
    public static SecurityIdentifier Provision(string name, ReadOnlySpan<char> password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using (var secret = new UnmanagedSecret(password))
        {
            var info = new UserInfo1
            {
                Name = name,
                Password = secret.Pointer,
                Privilege = UserPrivUser,
                Comment = "AutomatRPA agent slot (ADR-006)",
                Flags = FlagScript | FlagPasswordCantChange | FlagDontExpirePassword,
            };
            var status = NetUserAdd(null, 1, ref info, out _);
            if (status == UserExists)
            {
                var update = new UserInfo1003 { Password = secret.Pointer };
                status = NetUserSetInfo(null, name, 1003, ref update, out _);
            }

            if (status != 0)
            {
                throw new Win32Exception(status);
            }
        }

        var sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier));
        GrantRights(sid, Rights);
        return sid;
    }

    /// <summary>Grants <paramref name="rights"/> (Windows names, such as <c>SeBatchLogonRight</c>) to
    /// <paramref name="sid"/>; the installer gives the agent's account those of <see cref="SlotProcessRights"/>.</summary>
    /// <exception cref="Win32Exception">Windows refused (the caller is not an administrator, for example).</exception>
    public static void GrantRights(SecurityIdentifier sid, IReadOnlyCollection<string> rights)
    {
        ArgumentNullException.ThrowIfNull(sid);
        ArgumentNullException.ThrowIfNull(rights);
        WithPolicy(sid, (policy, account) =>
        {
            var strings = rights.Select(LsaString.Create).ToArray();
            try
            {
                return LsaAddAccountRights(policy, account, [.. strings.Select(s => s.Value)], strings.Length);
            }
            finally
            {
                foreach (var s in strings)
                {
                    s.Dispose();
                }
            }
        });
    }

    /// <summary>Sets the password of the existing slot <paramref name="name"/> (the rotation of DEC-97); unlike
    /// <see cref="Provision"/>, never creates an account.</summary>
    /// <exception cref="Win32Exception">The account does not exist (2221), or Windows refused (the caller is not an
    /// administrator, for example).</exception>
    public static void SetPassword(string name, ReadOnlySpan<char> password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var secret = new UnmanagedSecret(password);
        var update = new UserInfo1003 { Password = secret.Pointer };
        var status = NetUserSetInfo(null, name, 1003, ref update, out _);
        if (status != 0)
        {
            throw new Win32Exception(status);
        }
    }

    /// <summary>Creates the slot <paramref name="name"/> with a throwaway password when it does not exist, and
    /// grants its rights; an existing account keeps its password, the one the agent holds (DEC-97: the installer
    /// sets the real one by a rotation right after). Returns its SID.</summary>
    /// <exception cref="Win32Exception">Windows refused (the caller is not an administrator, for example).</exception>
    public static SecurityIdentifier Ensure(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier));
            GrantRights(sid, Rights);
            return sid;
        }
        catch (IdentityNotMappedException)
        {
            var password = NewPassword();
            try
            {
                return Provision(name, password);
            }
            finally
            {
                Array.Clear(password);
            }
        }
    }

    /// <summary>Removes every right granted to <paramref name="sid"/>; nothing happens when it holds none (the
    /// uninstaller, for the agent's service account, whose SID comes back with a service of the same name).</summary>
    public static void RevokeAllRights(SecurityIdentifier sid)
    {
        ArgumentNullException.ThrowIfNull(sid);
        WithPolicy(sid, (policy, account) => LsaRemoveAccountRights(policy, account, allRights: true, null, 0));
    }

    /// <summary>The local group Event Log Readers, whose members read the Security log: the agent's account
    /// joins it to read the connections the slot rule blocked (CA-029.1, DEC-143).</summary>
    public static readonly SecurityIdentifier EventLogReaders = new("S-1-5-32-573");

    /// <summary>Makes <paramref name="sid"/> a member of the local group <paramref name="group"/>; nothing happens
    /// when it is one already.</summary>
    public static void JoinGroup(SecurityIdentifier sid, SecurityIdentifier group)
    {
        var status = Members(sid, group, add: true);
        if (status is not 0 and not MemberInAlias)
        {
            throw new Win32Exception(status);
        }
    }

    /// <summary>Takes <paramref name="sid"/> out of the local group <paramref name="group"/>; nothing happens when
    /// it is not a member.</summary>
    public static void LeaveGroup(SecurityIdentifier sid, SecurityIdentifier group)
    {
        var status = Members(sid, group, add: false);
        if (status is not 0 and not MemberNotInAlias)
        {
            throw new Win32Exception(status);
        }
    }

    private static int Members(SecurityIdentifier sid, SecurityIdentifier group, bool add)
    {
        ArgumentNullException.ThrowIfNull(sid);
        ArgumentNullException.ThrowIfNull(group);
        // The API names the group, whose name is localized (Leitores de Log de Eventos): it comes from its SID.
        var name = ((NTAccount)group.Translate(typeof(NTAccount))).Value;
        name = name[(name.IndexOf('\\', StringComparison.Ordinal) + 1)..];
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
            var member = new LocalGroupMember { Sid = pointer };
            return add ? NetLocalGroupAddMembers(null, name, 0, ref member, 1) : NetLocalGroupDelMembers(null, name, 0, ref member, 1);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    private const int MemberNotInAlias = 1377;
    private const int MemberInAlias = 1378;

    [StructLayout(LayoutKind.Sequential)]
    private struct LocalGroupMember
    {
        public IntPtr Sid;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetLocalGroupAddMembers(string? server, string group, int level, ref LocalGroupMember members, int count);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetLocalGroupDelMembers(string? server, string group, int level, ref LocalGroupMember members, int count);

    /// <summary>Removes the slot's rights and the account; nothing happens when it does not exist.</summary>
    public static void Remove(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        SecurityIdentifier sid;
        try
        {
            sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException)
        {
            return;
        }

        WithPolicy(sid, (policy, account) => LsaRemoveAccountRights(policy, account, allRights: true, null, 0));
        var status = NetUserDel(null, name);
        if (status is not 0 and not UserNotFound)
        {
            throw new Win32Exception(status);
        }
    }

    private static void WithPolicy(SecurityIdentifier sid, Func<IntPtr, IntPtr, uint> action)
    {
        var attributes = new LsaObjectAttributes { Length = Marshal.SizeOf<LsaObjectAttributes>() };
        var status = LsaOpenPolicy(IntPtr.Zero, ref attributes, PolicyCreateAccount | PolicyLookupNames, out var policy);
        if (status != 0)
        {
            throw new Win32Exception(LsaNtStatusToWinError(status));
        }

        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        var account = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, account, bytes.Length);
            status = action(policy, account);
            // STATUS_OBJECT_NAME_NOT_FOUND: the account holds no right to remove.
            if (status is not 0 and not 0xC0000034)
            {
                throw new Win32Exception(LsaNtStatusToWinError(status));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(account);
            _ = LsaClose(policy);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1
    {
        public string Name;
        public IntPtr Password;
        public int PasswordAge;
        public int Privilege;
        public string? HomeDirectory;
        public string Comment;
        public uint Flags;
        public string? ScriptPath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UserInfo1003
    {
        public IntPtr Password;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaUnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    private sealed class LsaString : IDisposable
    {
        private LsaString(LsaUnicodeString value) => Value = value;

        public LsaUnicodeString Value { get; }

        public static LsaString Create(string text) => new(new LsaUnicodeString
        {
            Length = (ushort)(text.Length * 2),
            MaximumLength = (ushort)((text.Length + 1) * 2),
            Buffer = Marshal.StringToHGlobalUni(text),
        });

        public void Dispose() => Marshal.FreeHGlobal(Value.Buffer);
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetUserAdd(string? server, int level, ref UserInfo1 info, out int parameterError);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetUserSetInfo(string? server, string user, int level, ref UserInfo1003 info, out int parameterError);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetUserDel(string? server, string user);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint LsaOpenPolicy(IntPtr system, ref LsaObjectAttributes attributes, uint access, out IntPtr policy);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint LsaAddAccountRights(IntPtr policy, IntPtr sid, LsaUnicodeString[] rights, int count);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint LsaRemoveAccountRights(IntPtr policy, IntPtr sid, [MarshalAs(UnmanagedType.U1)] bool allRights, LsaUnicodeString[]? rights, int count);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint LsaClose(IntPtr policy);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int LsaNtStatusToWinError(uint status);
}

/// <summary>The two rights the agent's account needs to start a process with a slot's token (ADR-006, rule 2;
/// F-2 of PoC-04): replace a process level token and adjust memory quotas. The installer grants them; the agent
/// enables them in its own token before the first attempt.</summary>
public static class SlotProcessRights
{
    private const uint TokenAdjustPrivileges = 0x20;
    private const uint TokenQuery = 0x8;
    private const uint PrivilegeEnabled = 0x2;
    private const int NotAllAssigned = 1300;

    /// <summary>The rights, by their Windows names.</summary>
    public static IReadOnlyList<string> Names { get; } = ["SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege"];

    /// <summary>Enables both rights in the agent's process token; false when its account does not hold one of
    /// them, and attempts under a slot cannot start.</summary>
    public static bool Enable() => Enable(Names);

    /// <summary>Enables the rights <paramref name="names"/> in the process token; false when its account does not
    /// hold one of them.</summary>
    public static bool Enable(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        using (token)
        {
            foreach (var name in names)
            {
                if (!LookupPrivilegeValueW(null, name, out var luid))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }

                var privileges = new TokenPrivileges { Count = 1, Luid = luid, Attributes = PrivilegeEnabled };
                if (!AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }

                // The call succeeds without the right and says so only through the last error.
                if (Marshal.GetLastPInvokeError() == NotAllAssigned)
                {
                    return false;
                }
            }
        }

        return true;
    }

    // TOKEN_PRIVILEGES with one LUID_AND_ATTRIBUTES: the LUID is two DWORDs, so it starts at offset 4, not 8.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public int Count;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges state, int length, IntPtr previous, IntPtr returned);
}

/// <summary>A password copied to unmanaged memory for one call and zeroed after it (F-11 of PoC-04).</summary>
internal sealed class UnmanagedSecret : IDisposable
{
    private readonly int bytes;

    internal UnmanagedSecret(ReadOnlySpan<char> value)
    {
        bytes = (value.Length + 1) * sizeof(char);
        Pointer = Marshal.AllocHGlobal(bytes);
        var chars = new char[value.Length + 1];
        try
        {
            value.CopyTo(chars);
            Marshal.Copy(chars, 0, Pointer, chars.Length);
        }
        finally
        {
            Array.Clear(chars);
        }
    }

    internal IntPtr Pointer { get; }

    public void Dispose()
    {
        for (var i = 0; i < bytes; i++)
        {
            Marshal.WriteByte(Pointer, i, 0);
        }

        Marshal.FreeHGlobal(Pointer);
    }
}

/// <summary>The attempt directory's security (ADR-006, rule 5; F-3 and F-4 of PoC-04): a protected descriptor given
/// at creation, since it replaces inheritance. Full control for the agent, SYSTEM and Administrators; Modify for the
/// slot and for OWNER RIGHTS, so a step cannot lock the agent out of the files it creates; the Low integrity label,
/// inherited, so the Low token can write there and nowhere else.</summary>
internal static class AttemptDirectorySecurity
{
    private const uint SddlRevision = 1;

    internal static void Create(string path, SecurityIdentifier slot)
    {
        using var agent = WindowsIdentity.GetCurrent();
        var sddl = $"D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;{agent.User!.Value})(A;OICI;0x1301bf;;;{slot.Value})(A;OICI;0x1301bf;;;OW)S:(ML;OICI;NW;;;LW)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision, out var descriptor, out _))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), SecurityDescriptor = descriptor };
            if (!CreateDirectoryW(path, ref attributes))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            _ = LocalFree(descriptor);
        }
    }

    /// <summary>The descriptor of <paramref name="path"/>, as a check of what Windows applied.</summary>
    internal static DirectorySecurity Read(string path) => new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr descriptor, out uint size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, ref SecurityAttributes attributes);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
