using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace AutomatRpa.Poc.Isolation;

// The four mechanisms compared by PoC-04 (ADR-006).
public enum Mode
{
    JobOnly,           // M0: Job Object only, step runs as the agent account
    SlotAccount,       // M1: Job Object + one low-privilege local account per slot
    SlotLowIntegrity,  // M2: M1 + Low integrity level token
    SlotAppContainer,  // M3: M1 + per-slot AppContainer (lowbox token)
    AppContainerOnly,  // M4: Job Object + per-slot AppContainer on the agent account's token
}

public static class Modes
{
    public static readonly Mode[] All = [Mode.JobOnly, Mode.SlotAccount, Mode.SlotLowIntegrity, Mode.SlotAppContainer, Mode.AppContainerOnly];
    public static string Id(this Mode m) => m switch
    {
        Mode.JobOnly => "m0-job",
        Mode.SlotAccount => "m1-slot",
        Mode.SlotLowIntegrity => "m2-slot-low",
        Mode.SlotAppContainer => "m3-slot-appcontainer",
        _ => "m4-appcontainer",
    };
    public static bool UsesSlotAccount(this Mode m) => m is Mode.SlotAccount or Mode.SlotLowIntegrity or Mode.SlotAppContainer;
    public static bool UsesAppContainer(this Mode m) => m is Mode.SlotAppContainer or Mode.AppContainerOnly;
    public static Mode Parse(string s) => All.First(m => m.Id() == s || m.Id().StartsWith(s + "-", StringComparison.Ordinal));
}

// Fixed layout of the disposable test machine.
public static class Layout
{
    public static string Root => Environment.GetEnvironmentVariable("ARP_ROOT") ?? @"C:\arp";
    public static string AgentDir => Path.Combine(Root, "agent");
    public static string CoreDir => Path.Combine(Root, "core");
    public static string AttemptsDir => Path.Combine(Root, "work", "attempts");
    public static string VenvDir => Path.Combine(Root, "python", "venv");
    public static string Python => Path.Combine(VenvDir, "Scripts", "python.exe");
    public static string BrowsersDir => Path.Combine(Root, "browsers");
    public static string StepsDir => Path.Combine(Root, "steps");
    public static string SlotSecrets => Path.Combine(AgentDir, "slots.dat");
    public const string AgentUser = "arpagent";
    public static string SlotUser(int i) => $"arpslot{i}";
    public static string AppContainerName(int i) => $"automatrpa.poc04.slot{i}";
    // Obviously fake entropy for the PoC; a product would keep the slot passwords under the agent
    // account's own DPAPI scope (see FINDINGS.md).
    public static readonly byte[] Entropy = Encoding.ASCII.GetBytes("automatrpa-poc04-not-a-secret");
}

// One agent slot: its local account, cached logon token and AppContainer SID.
public sealed class Slot : IDisposable
{
    public int Index { get; }
    public string User => Layout.SlotUser(Index);
    public SecurityIdentifier Sid { get; }
    public SecurityIdentifier AppContainerSid { get; }
    public IntPtr Token { get; }       // primary token from a batch logon (Medium integrity)
    public IntPtr ServiceToken { get; } // same account from a service logon, kept only to record its identity
    public IntPtr LowToken { get; }    // duplicate lowered to Low integrity
    public double LogonMs { get; }

    private Slot(int index, IntPtr token, IntPtr serviceToken, double logonMs)
    {
        Index = index;
        Token = token;
        ServiceToken = serviceToken;
        LogonMs = logonMs;
        using (var id = new WindowsIdentity(token)) Sid = id.User!;
        AppContainerSid = DeriveAppContainerSid(Layout.AppContainerName(index));
        LowToken = Lower(token);
    }

    // AppContainer processes need a profile registered in the creating user's hive. Returns the HRESULT
    // (0x800700B7 = already exists).
    public static int CreateAppContainerProfile(int index)
    {
        var hr = Native.CreateAppContainerProfile(Layout.AppContainerName(index), $"AutomatRPA PoC-04 slot {index}", "PoC-04", IntPtr.Zero, 0, out var sid);
        if (hr == 0) Native.FreeSid(sid);
        return hr;
    }

    public static SecurityIdentifier DeriveAppContainerSid(string name)
    {
        var hr = Native.DeriveAppContainerSidFromAppContainerName(name, out var p);
        if (hr != 0) throw new InvalidOperationException($"DeriveAppContainerSidFromAppContainerName 0x{hr:x}");
        try { return new SecurityIdentifier(Native.SidToString(p)); } finally { Native.FreeSid(p); }
    }

    // Logs every slot account on once, as the agent would at start-up. The passwords live only in
    // unmanaged memory long enough for LogonUser and are then zeroed.
    public static List<Slot> LogonAll()
    {
        var secrets = SlotSecrets.Load();
        var slots = new List<Slot>();
        try
        {
            foreach (var (index, password) in secrets)
            {
                var p = Marshal.StringToHGlobalUni(password);
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    if (!Native.LogonUserW(Layout.SlotUser(index), ".", p, Native.LOGON32_LOGON_BATCH, Native.LOGON32_PROVIDER_DEFAULT, out var token))
                        throw Native.Win32($"LogonUser {Layout.SlotUser(index)}");
                    var ms = sw.Elapsed.TotalMilliseconds;
                    if (!Native.LogonUserW(Layout.SlotUser(index), ".", p, Native.LOGON32_LOGON_SERVICE, Native.LOGON32_PROVIDER_DEFAULT, out var service))
                        throw Native.Win32($"LogonUser(service) {Layout.SlotUser(index)}");
                    slots.Add(new Slot(index, token, service, ms));
                }
                finally { Marshal.ZeroFreeGlobalAllocUnicode(p); }
            }
        }
        finally { secrets.Clear(); }
        return slots;
    }

    // Measures LogonUser alone (cost of not caching the token).
    public static double MeasureLogon(int index)
    {
        var secrets = SlotSecrets.Load();
        var p = Marshal.StringToHGlobalUni(secrets[index]);
        secrets.Clear();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (!Native.LogonUserW(Layout.SlotUser(index), ".", p, Native.LOGON32_LOGON_BATCH, Native.LOGON32_PROVIDER_DEFAULT, out var token))
                throw Native.Win32("LogonUser");
            var ms = sw.Elapsed.TotalMilliseconds;
            Native.CloseHandle(token);
            return ms;
        }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(p); }
    }

    private static IntPtr Lower(IntPtr token)
    {
        if (!Native.DuplicateTokenEx(token, Native.MAXIMUM_ALLOWED, IntPtr.Zero, 2, 1, out var dup)) throw Native.Win32("DuplicateTokenEx");
        if (!Native.ConvertStringSidToSidW("S-1-16-4096", out var low)) throw Native.Win32("ConvertStringSidToSid");
        var tml = Marshal.AllocHGlobal(Marshal.SizeOf<Native.SID_AND_ATTRIBUTES>());
        try
        {
            Marshal.StructureToPtr(new Native.SID_AND_ATTRIBUTES { Sid = low, Attributes = Native.SE_GROUP_INTEGRITY }, tml, false);
            // TokenIntegrityLevel = 25; the size includes the SID that follows the structure.
            if (!Native.SetTokenInformation(dup, 25, tml, Marshal.SizeOf<Native.SID_AND_ATTRIBUTES>() + 12))
                throw Native.Win32("SetTokenInformation(TokenIntegrityLevel)");
        }
        finally { Marshal.FreeHGlobal(tml); Native.LocalFree(low); }
        return dup;
    }

    // Runs an action with the slot's identity: the agent uses it to sweep processes and files the
    // step left behind (its own token has no rights on them).
    public T Impersonate<T>(Func<T> action)
    {
        if (!Native.ImpersonateLoggedOnUser(Token)) throw Native.Win32("ImpersonateLoggedOnUser");
        try { return action(); } finally { Native.RevertToSelf(); }
    }

    public void Dispose()
    {
        Native.CloseHandle(Token);
        Native.CloseHandle(ServiceToken);
        Native.CloseHandle(LowToken);
    }
}

// Slot passwords: random, generated by setup (running as SYSTEM), protected with DPAPI and readable
// only by the agent account. Never on a command line, in an environment variable or in a log.
public static class SlotSecrets
{
    public static Dictionary<int, string> Load()
    {
        var blob = File.ReadAllBytes(Layout.SlotSecrets);
        var plain = Dpapi(blob, protect: false);
        try { return JsonSerializer.Deserialize<Dictionary<int, string>>(plain)!; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static void Save(Dictionary<int, string> secrets)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(secrets);
        try { File.WriteAllBytes(Layout.SlotSecrets, Dpapi(plain, protect: true)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static string NewPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        return "Aa1!" + RandomNumberGenerator.GetString(alphabet, 36);
    }

    private static byte[] Dpapi(byte[] data, bool protect)
    {
        var inH = GCHandle.Alloc(data, GCHandleType.Pinned);
        var enH = GCHandle.Alloc(Layout.Entropy, GCHandleType.Pinned);
        try
        {
            var input = new Native.DATA_BLOB { cbData = data.Length, pbData = inH.AddrOfPinnedObject() };
            var entropy = new Native.DATA_BLOB { cbData = Layout.Entropy.Length, pbData = enH.AddrOfPinnedObject() };
            const int CRYPTPROTECT_UI_FORBIDDEN = 0x1, CRYPTPROTECT_LOCAL_MACHINE = 0x4;
            var ok = protect
                ? Native.CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN | CRYPTPROTECT_LOCAL_MACHINE, out var output)
                : Native.CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out output);
            if (!ok) throw Native.Win32(protect ? "CryptProtectData" : "CryptUnprotectData");
            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            Native.LocalFree(output.pbData);
            return result;
        }
        finally { inH.Free(); enH.Free(); }
    }
}
