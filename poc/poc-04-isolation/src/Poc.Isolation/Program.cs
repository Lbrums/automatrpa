using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Poc.Isolation;

// PoC-04 launcher (ADR-006), disposable (DEC-50).
//   setup --slots N            as an administrator: slot accounts, logon rights, protected slot passwords
//   run --out DIR [--hello N] [--browser N] [--concurrent K] [--net HOST:PORT,HOST:PORT]
//                              as the agent account: function and start-up cost of each mechanism
//   suite --out DIR --profile m0|m2 [--cases 1,2,...] [--canary-agent P] [--canary-core P]
//                              as the agent account: the eleven containment cases of the Track A suite
var opts = ParseArgs(args.Skip(1).ToArray());
return args.FirstOrDefault() switch
{
    "setup" => Setup(int.Parse(opts.GetValueOrDefault("slots", "4"))),
    "run" => await RunAsync(opts),
    "suite" => await Suite.RunAsync(opts),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("usage: isolation setup --slots N | run --out DIR [--hello N] [--browser N] [--concurrent K] [--net A:P,B:P]");
    Console.Error.WriteLine("       isolation suite --out DIR --profile m0|m2 [--cases 1,2,...]");
    return 2;
}

static Dictionary<string, string> ParseArgs(string[] a)
{
    var d = new Dictionary<string, string>();
    for (var i = 0; i + 1 < a.Length; i += 2) d[a[i].TrimStart('-')] = a[i + 1];
    return d;
}

static int Setup(int slots)
{
    var secrets = new Dictionary<int, string>();
    for (var i = 1; i <= slots; i++)
    {
        var password = SlotSecrets.NewPassword();
        CreateOrResetUser(Layout.SlotUser(i), password);
        secrets[i] = password;
        var sid = Sid(Layout.SlotUser(i));
        // The agent logs slots on as batch; the service right is kept only to record what a service
        // logon would give. Interactive, network and remote desktop logons are denied.
        AddRights(sid, "SeBatchLogonRight", "SeServiceLogonRight", "SeDenyInteractiveLogonRight", "SeDenyNetworkLogonRight",
            "SeDenyRemoteInteractiveLogonRight");
        ChangeRights(sid, add: false, "SeDenyBatchLogonRight"); // set by an earlier version of this setup
        Console.WriteLine($"slot{i} user={sid.Value} appcontainer={Slot.DeriveAppContainerSid(Layout.AppContainerName(i)).Value}");
    }
    SlotSecrets.Save(secrets);
    secrets.Clear();
    // The agent needs the two privileges for CreateProcessAsUser; the PoC starts it as a scheduled task
    // (batch logon), where the product would install a service.
    AddRights(Sid(Layout.AgentUser), "SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege", "SeBatchLogonRight");
    Console.WriteLine($"agent user={Sid(Layout.AgentUser).Value}");
    return 0;
}

static SecurityIdentifier Sid(string user) => (SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier));

static void CreateOrResetUser(string name, string password)
{
    var p = Marshal.StringToHGlobalUni(password);
    try
    {
        var info = new Native.USER_INFO_1 { name = name, password = p, priv = 1, flags = 0x1 | 0x40 | 0x10000, comment = "AutomatRPA PoC-04 slot" };
        var rc = Native.NetUserAdd(null, 1, ref info, out _);
        if (rc == 2224)
        {
            var set = new Native.USER_INFO_1003 { password = p };
            rc = Native.NetUserSetInfo(null, name, 1003, ref set, out _);
        }
        if (rc != 0) throw new InvalidOperationException($"NetUserAdd/SetInfo {name}: {rc}");
    }
    finally { Marshal.ZeroFreeGlobalAllocUnicode(p); }
}

static void AddRights(SecurityIdentifier sid, params string[] rights) => ChangeRights(sid, add: true, rights);

static void ChangeRights(SecurityIdentifier sid, bool add, params string[] rights)
{
    var attrs = new Native.LSA_OBJECT_ATTRIBUTES { Length = Marshal.SizeOf<Native.LSA_OBJECT_ATTRIBUTES>() };
    var st = Native.LsaOpenPolicy(IntPtr.Zero, ref attrs, 0x810, out var policy);
    if (st != 0) throw new InvalidOperationException($"LsaOpenPolicy: {Native.LsaNtStatusToWinError(st)}");
    try
    {
        var bin = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bin, 0);
        foreach (var r in rights)
        {
            var buf = Marshal.StringToHGlobalUni(r);
            try
            {
                var us = new[] { new Native.LSA_UNICODE_STRING { Buffer = buf, Length = (ushort)(r.Length * 2), MaximumLength = (ushort)(r.Length * 2 + 2) } };
                st = add ? Native.LsaAddAccountRights(policy, bin, us, 1) : Native.LsaRemoveAccountRights(policy, bin, false, us, 1);
                if (st != 0 && add) throw new InvalidOperationException($"LsaAddAccountRights {r}: {Native.LsaNtStatusToWinError(st)}");
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }
    finally { Native.LsaClose(policy); }
}

static void EnablePrivilege(string name)
{
    if (!Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TOKEN_ADJUST_PRIVILEGES | Native.TOKEN_QUERY, out var tok)) throw Native.Win32("OpenProcessToken");
    try
    {
        if (!Native.LookupPrivilegeValueW(null, name, out var luid)) throw Native.Win32("LookupPrivilegeValue");
        var tp = new Native.TOKEN_PRIVILEGES_1 { PrivilegeCount = 1, Privilege = new Native.LUID_AND_ATTRIBUTES { Luid = luid, Attributes = 0x2 } };
        Native.AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        var err = Marshal.GetLastWin32Error();
        if (err != 0) throw new InvalidOperationException($"privilege {name} not held (error {err})");
    }
    finally { Native.CloseHandle(tok); }
}

static async Task<int> RunAsync(Dictionary<string, string> o)
{
    var outDir = o["out"];
    Directory.CreateDirectory(outDir);
    var hello = int.Parse(o.GetValueOrDefault("hello", "30"));
    var browser = int.Parse(o.GetValueOrDefault("browser", "10"));
    var concurrent = int.Parse(o.GetValueOrDefault("concurrent", "4"));
    var net = o.GetValueOrDefault("net", "");
    var log = new StreamWriter(Path.Combine(outDir, "run.log")) { AutoFlush = true };
    void Log(string s) { var line = $"{DateTime.UtcNow:O} {s}"; log.WriteLine(line); Console.WriteLine(line); }

    var notes = new JsonObject();
    foreach (var p in new[] { "SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege" })
    {
        try { EnablePrivilege(p); }
        catch (Exception e) { notes[p] = e.Message; Log(e.Message); }
    }
    var slots = Slot.LogonAll();
    Log($"logged on {slots.Count} slots: {string.Join(", ", slots.Select(s => $"{s.User} {s.LogonMs:F1} ms"))}");
    try { Acl.GrantWindowStation(slots.SelectMany(s => new[] { s.Sid, s.AppContainerSid })); }
    catch (Exception e) { notes["window_station"] = e.Message; Log("window station grant: " + e.Message); }

    foreach (var s in slots)
    {
        notes[$"appcontainer_profile_agent_slot{s.Index}"] = $"0x{Slot.CreateAppContainerProfile(s.Index):x8}";
        notes[$"appcontainer_profile_as_slot{s.Index}"] = $"0x{s.Impersonate(() => Slot.CreateAppContainerProfile(s.Index)):x8}";
    }
    Log("appcontainer profiles: " + notes.ToJsonString());

    var runs = new JsonArray();
    var seq = 0;
    async Task<AttemptReport> One(string phase, Mode mode, Slot? slot, string script, JsonObject input, int timeoutMs = 60_000, int memoryMb = 1024,
        uint uiRestrictions = Native.JOB_OBJECT_UILIMIT_ALL, bool serviceLogon = false)
    {
        var id = $"{mode.Id()}-{phase}-{Interlocked.Increment(ref seq):D4}";
        var report = await Attempt.RunAsync(new AttemptSpec
        {
            Id = id, Mode = mode, Slot = mode == Mode.JobOnly ? null : slot, Script = script, Input = input,
            TimeoutMs = timeoutMs, MemoryLimitMb = memoryMb, UiRestrictions = uiRestrictions, ServiceLogonToken = serviceLogon,
        });
        var node = JsonSerializer.SerializeToNode(report)!.AsObject();
        node["phase"] = phase;
        lock (runs) runs.Add(node);
        if (report.Outcome != "exited" || report.Result?["ok"]?.GetValue<bool>() != true)
            Log($"{id}: outcome={report.Outcome} start_error={report.StartError} exit={report.ExitCode} result={report.Result?.ToJsonString()} stderr={string.Join(" | ", report.Stderr.TakeLast(5))}");
        return report;
    }

    // 1. Identity evidence: who the step runs as in each mode.
    foreach (var m in Modes.All) await One("identity", m, slots[0], "hello.py", new JsonObject { ["identity"] = true });
    await One("identity-service-logon", Mode.SlotAccount, slots[0], "hello.py", new JsonObject { ["identity"] = true }, serviceLogon: true);

    // 2. LogonUser cost (paid once per slot if the agent caches the token).
    var logon = new JsonArray();
    for (var i = 0; i < 10; i++) logon.Add(Slot.MeasureLogon(1 + i % slots.Count));

    // 3. Interpreter start-up, interleaved so the burstable VM's state affects every mode alike.
    for (var w = 0; w < 2; w++) foreach (var m in Modes.All) await One("warmup", m, slots[0], "hello.py", new JsonObject());
    for (var r = 0; r < hello; r++)
        foreach (var m in Rotate(Modes.All, r)) await One("hello", m, slots[r % slots.Count], "hello.py", new JsonObject());
    Log("hello done");

    // 4. Browser start-up with Playwright's default (Chromium's own sandbox off), then with it on.
    foreach (var m in Modes.All) await One("browser-warmup", m, slots[0], "browser.py", new JsonObject(), 120_000);
    for (var r = 0; r < browser; r++)
        foreach (var m in Rotate(Modes.All, r)) await One("browser", m, slots[r % slots.Count], "browser.py", new JsonObject(), 120_000);
    for (var r = 0; r < 3; r++)
        foreach (var m in Modes.All)
        {
            await One("browser-sandbox", m, slots[r % slots.Count], "browser.py", new JsonObject { ["chromium_sandbox"] = true }, 120_000);
            await One("browser-sandbox-noui", m, slots[r % slots.Count], "browser.py", new JsonObject { ["chromium_sandbox"] = true }, 120_000, uiRestrictions: 0);
            // Which UI restriction breaks Chromium's own sandbox: all but DESKTOP (0x40), all but HANDLES (0x1).
            await One("browser-sandbox-ui-no-desktop", m, slots[r % slots.Count], "browser.py", new JsonObject { ["chromium_sandbox"] = true }, 120_000, uiRestrictions: 0xFF & ~0x40u);
            await One("browser-sandbox-ui-no-handles", m, slots[r % slots.Count], "browser.py", new JsonObject { ["chromium_sandbox"] = true }, 120_000, uiRestrictions: 0xFF & ~0x1u);
        }
    Log("browser done");

    // 5. Concurrent browsers, one per slot.
    for (var r = 0; r < 3; r++)
        foreach (var m in Modes.All)
            await Task.WhenAll(Enumerable.Range(0, Math.Min(concurrent, slots.Count))
                .Select(i => One($"browser-concurrent", m, slots[i], "browser.py", new JsonObject(), 180_000)));
    Log("concurrent done");

    // 6. Outbound connection check against the per-slot firewall rules set by setup (RF-029).
    if (net.Length > 0)
        foreach (var m in Modes.All)
            await One("net", m, slots[0], "net.py", new JsonObject { ["targets"] = new JsonArray(net.Split(',').Select(t => (JsonNode)t).ToArray()) });

    var env = new JsonObject
    {
        ["os"] = Environment.OSVersion.VersionString,
        ["machine"] = Environment.MachineName,
        ["processors"] = Environment.ProcessorCount,
        ["user"] = WindowsIdentity.GetCurrent().Name,
        ["dotnet"] = RuntimeInformation.FrameworkDescription,
        ["notes"] = notes,
        ["logon_ms"] = logon,
        ["slot_logon_ms"] = new JsonArray(slots.Select(s => (JsonNode)s.LogonMs).ToArray()),
    };
    await File.WriteAllTextAsync(Path.Combine(outDir, "results.json"), new JsonObject { ["environment"] = env, ["runs"] = runs }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    foreach (var s in slots) s.Dispose();
    Log("done");
    return 0;
}

static IEnumerable<Mode> Rotate(Mode[] modes, int r) => modes.Skip(r % modes.Length).Concat(modes.Take(r % modes.Length));
