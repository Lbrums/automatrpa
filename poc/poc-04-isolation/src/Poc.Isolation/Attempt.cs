using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace AutomatRpa.Poc.Isolation;

public sealed class AttemptSpec
{
    public required string Id { get; init; }
    public required Mode Mode { get; init; }
    public Slot? Slot { get; init; }
    public required string Script { get; init; }
    public JsonObject Input { get; init; } = new();
    public int TimeoutMs { get; init; } = 60_000;
    public int GraceMs { get; init; } = 2_000;
    public int MemoryLimitMb { get; init; } = 1024;
    public int ProcessLimit { get; init; } = 32;
    public int CpuCapPercent { get; init; }            // 0 = no cap; percent of the whole machine
    public uint UiRestrictions { get; init; } = Native.JOB_OBJECT_UILIMIT_ALL;
    public bool BelowNormal { get; init; }
    public bool ServiceLogonToken { get; init; }       // evidence only: run under the service-logon token
    public string[] Capabilities { get; init; } = ["S-1-15-3-1", "S-1-15-3-3"]; // internetClient, privateNetworkClientServer
}

public sealed class AttemptReport
{
    public string Id { get; set; } = "";
    public string Mode { get; set; } = "";
    public int Slot { get; set; }
    public string Outcome { get; set; } = "";          // exited | timeout | resource_limit | start_failed
    public string? LimitHit { get; set; }
    public uint? ExitCode { get; set; }
    public string? StartError { get; set; }
    public double PrepMs { get; set; }                  // attempt directory + ACL
    public double LaunchMs { get; set; }                // CreateProcess + job assignment + resume
    public double FirstLineMs { get; set; } = -1;       // resume -> first stdout line
    public double RunMs { get; set; }
    public double EndMs { get; set; }                   // terminate + sweep + cleanup
    public double PeakJobMemoryMb { get; set; }
    public double CpuMs { get; set; }
    public uint TotalProcesses { get; set; }
    public uint ActiveAfterTerminate { get; set; }
    public Dictionary<string, int> JobMessages { get; set; } = new();
    public int SweepKilled { get; set; }
    public string? SweepError { get; set; }
    public bool CleanupOk { get; set; }
    public bool CleanupNeededImpersonation { get; set; }
    public string? CleanupError { get; set; }
    public JsonNode? Result { get; set; }
    public List<string> Stdout { get; set; } = [];
    public List<string> Stderr { get; set; } = [];
    public string AttemptDir { get; set; } = "";
}

// Starts one attempt in the requested mechanism and owns it until the end-of-attempt procedure is
// done: terminate the job, sweep processes left under the slot account, delete the directory.
public sealed class Attempt
{
    private const int MaxLines = 400;
    private readonly AttemptSpec _spec;
    private readonly AttemptReport _r = new();
    private readonly TaskCompletionSource<AttemptReport> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _firstLine = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> _limit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IntPtr _job, _port, _process;
    private FileStream? _stdin;
    private Stopwatch _clock = new();
    private volatile bool _ending;
    private readonly List<Thread> _readers = [];
    private readonly Dictionary<string, int> _jobMessages = new();

    public Task<AttemptReport> Completion => _done.Task;
    public Task FirstLine => _firstLine.Task;
    public string Dir => _r.AttemptDir;
    public int Pid { get; private set; }

    private Attempt(AttemptSpec spec) { _spec = spec; }

    static Attempt()
    {
        // Loads the assemblies the end-of-attempt sweep and the containment suite use *before* any
        // impersonation: a slot account cannot read the agent's program directory, so a lazy load
        // inside ImpersonateLoggedOnUser fails with FileNotFoundException.
        try { _ = System.Diagnostics.Process.GetProcesses().Length; } catch { }
    }

    public static Attempt Start(AttemptSpec spec)
    {
        var a = new Attempt(spec);
        a.Run();
        return a;
    }

    public static Task<AttemptReport> RunAsync(AttemptSpec spec) => Start(spec).Completion;

    // Ends the attempt early (the containment suite uses it for the concurrent victim attempt):
    // stdin EOF first (ADR-007: stop now), then the Job is terminated.
    public void Stop(int graceMs = 2_000)
    {
        try { _stdin?.Dispose(); } catch { }
        Thread.Sleep(graceMs);
        if (_job != IntPtr.Zero) Native.TerminateJobObject(_job, 0xDEAD);
        End();
    }

    private void Run()
    {
        _r.Id = _spec.Id;
        _r.Mode = _spec.Mode.Id();
        _r.Slot = _spec.Slot?.Index ?? 0;
        try
        {
            var sw = Stopwatch.StartNew();
            _r.AttemptDir = PrepareDirectory();
            _r.PrepMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            Launch();
            _r.LaunchMs = sw.Elapsed.TotalMilliseconds;
        }
        catch (Exception e)
        {
            _r.Outcome = "start_failed";
            _r.StartError = e.Message;
            try { if (_job != IntPtr.Zero) Native.TerminateJobObject(_job, 1); } catch { }
            _ = Task.Run(() => End());
            return;
        }
        _ = Task.Run(Supervise);
    }

    private string PrepareDirectory()
    {
        var dir = Path.Combine(Layout.AttemptsDir, _spec.Id);
        if (_spec.Slot is { } slot && _spec.Mode != Mode.JobOnly)
        {
            var ds = new DirectorySecurity();
            ds.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            // A security descriptor given at creation replaces the parent's inheritable entries, so the
            // agent, SYSTEM and Administrators are listed explicitly.
            foreach (var owner in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") })
                ds.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            if (_spec.Mode.UsesSlotAccount())
                ds.AddAccessRule(new FileSystemAccessRule(slot.Sid, FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
            // OWNER RIGHTS removes the owner's implicit WRITE_DAC, so the step cannot lock the agent out
            // of files it creates and the cleanup cannot be blocked.
            ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-3-4"), FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
            if (_spec.Mode.UsesAppContainer())
                ds.AddAccessRule(new FileSystemAccessRule(slot.AppContainerSid, FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
            // Low and AppContainer tokens run at Low integrity: the directory gets a Low label at creation
            // (setting it afterwards was refused with error 5, see FINDINGS.md).
            var sddl = ds.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            if (_spec.Mode is Mode.SlotLowIntegrity || _spec.Mode.UsesAppContainer()) sddl += "S:(ML;OICI;NW;;;LW)";
            Acl.CreateDirectory(dir, sddl);
        }
        else
        {
            Directory.CreateDirectory(dir);
        }
        foreach (var sub in new[] { "tmp", @"home\AppData\Roaming", @"home\AppData\Local" }) Directory.CreateDirectory(Path.Combine(dir, sub));
        // Windows points TEMP of an AppContainer process to %LOCALAPPDATA%\Packages\<name>\AC\Temp.
        if (_spec.Mode.UsesAppContainer())
            Directory.CreateDirectory(Path.Combine(dir, @"home\AppData\Local\Packages", Layout.AppContainerName(_spec.Slot!.Index), @"AC\Temp"));
        File.WriteAllText(Path.Combine(dir, "page.html"), "<!doctype html><title>poc04</title><p id=ok>ok</p>");
        return dir;
    }

    private string EnvironmentBlock()
    {
        var d = _r.AttemptDir;
        var sysRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = sysRoot,
            ["windir"] = sysRoot,
            ["SystemDrive"] = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:",
            ["ComSpec"] = Path.Combine(sysRoot, @"System32\cmd.exe"),
            ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            ["PATH"] = $@"{Path.Combine(Layout.VenvDir, "Scripts")};{sysRoot}\System32;{sysRoot};{sysRoot}\System32\WindowsPowerShell\v1.0",
            ["NUMBER_OF_PROCESSORS"] = Environment.ProcessorCount.ToString(),
            ["PROCESSOR_ARCHITECTURE"] = "AMD64",
            ["TEMP"] = Path.Combine(d, "tmp"),
            ["TMP"] = Path.Combine(d, "tmp"),
            ["USERPROFILE"] = Path.Combine(d, "home"),
            ["APPDATA"] = Path.Combine(d, @"home\AppData\Roaming"),
            ["LOCALAPPDATA"] = Path.Combine(d, @"home\AppData\Local"),
            ["PLAYWRIGHT_BROWSERS_PATH"] = Layout.BrowsersDir,
            ["PYTHONNOUSERSITE"] = "1",
            ["PYTHONDONTWRITEBYTECODE"] = "1",
            ["PYTHONUTF8"] = "1",
            // Node.js (Playwright driver) resolves the real path of its entry script up to the drive root,
            // which an AppContainer token may not read; keep the given path instead (all modes alike).
            ["NODE_OPTIONS"] = "--preserve-symlinks --preserve-symlinks-main",
        };
        var sb = new StringBuilder();
        foreach (var (k, v) in vars) sb.Append(k).Append('=').Append(v).Append('\0');
        sb.Append('\0');
        return sb.ToString();
    }

    private void Launch()
    {
        _job = Native.CreateJobObjectW(IntPtr.Zero, null);
        if (_job == IntPtr.Zero) throw Native.Win32("CreateJobObject");
        ConfigureJob();

        var sa = new Native.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<Native.SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
        if (!Native.CreatePipe(out var inR, out var inW, ref sa, 0)) throw Native.Win32("CreatePipe");
        if (!Native.CreatePipe(out var outR, out var outW, ref sa, 0)) throw Native.Win32("CreatePipe");
        if (!Native.CreatePipe(out var errR, out var errW, ref sa, 0)) throw Native.Win32("CreatePipe");
        Native.SetHandleInformation(inW, Native.HANDLE_FLAG_INHERIT, 0);
        Native.SetHandleInformation(outR, Native.HANDLE_FLAG_INHERIT, 0);
        Native.SetHandleInformation(errR, Native.HANDLE_FLAG_INHERIT, 0);

        var allocs = new List<IntPtr>();
        var attrCount = _spec.Mode.UsesAppContainer() ? 2 : 1;
        IntPtr size = 0;
        Native.InitializeProcThreadAttributeList(IntPtr.Zero, attrCount, 0, ref size);
        var attrs = Marshal.AllocHGlobal(size);
        allocs.Add(attrs);
        IntPtr acSid = 0;
        var capSids = new List<IntPtr>();
        try
        {
            if (!Native.InitializeProcThreadAttributeList(attrs, attrCount, 0, ref size)) throw Native.Win32("InitializeProcThreadAttributeList");
            // Only the three pipe ends are inherited, never any other handle of the agent.
            var handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
            allocs.Add(handles);
            Marshal.WriteIntPtr(handles, 0, inR);
            Marshal.WriteIntPtr(handles, IntPtr.Size, outW);
            Marshal.WriteIntPtr(handles, IntPtr.Size * 2, errW);
            if (!Native.UpdateProcThreadAttribute(attrs, 0, Native.PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles, IntPtr.Size * 3, IntPtr.Zero, IntPtr.Zero))
                throw Native.Win32("UpdateProcThreadAttribute(HANDLE_LIST)");
            if (_spec.Mode.UsesAppContainer())
            {
                if (!Native.ConvertStringSidToSidW(_spec.Slot!.AppContainerSid.Value, out acSid)) throw Native.Win32("ConvertStringSidToSid");
                var caps = Marshal.AllocHGlobal(Marshal.SizeOf<Native.SID_AND_ATTRIBUTES>() * Math.Max(1, _spec.Capabilities.Length));
                allocs.Add(caps);
                for (var i = 0; i < _spec.Capabilities.Length; i++)
                {
                    if (!Native.ConvertStringSidToSidW(_spec.Capabilities[i], out var c)) throw Native.Win32("ConvertStringSidToSid");
                    capSids.Add(c);
                    Marshal.StructureToPtr(new Native.SID_AND_ATTRIBUTES { Sid = c, Attributes = Native.SE_GROUP_ENABLED }, caps + i * Marshal.SizeOf<Native.SID_AND_ATTRIBUTES>(), false);
                }
                var sc = Marshal.AllocHGlobal(Marshal.SizeOf<Native.SECURITY_CAPABILITIES>());
                allocs.Add(sc);
                Marshal.StructureToPtr(new Native.SECURITY_CAPABILITIES { AppContainerSid = acSid, Capabilities = caps, CapabilityCount = (uint)_spec.Capabilities.Length }, sc, false);
                if (!Native.UpdateProcThreadAttribute(attrs, 0, Native.PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES, sc, Marshal.SizeOf<Native.SECURITY_CAPABILITIES>(), IntPtr.Zero, IntPtr.Zero))
                    throw Native.Win32("UpdateProcThreadAttribute(SECURITY_CAPABILITIES)");
            }

            var si = new Native.STARTUPINFOEX { lpAttributeList = attrs };
            si.StartupInfo.cb = Marshal.SizeOf<Native.STARTUPINFOEX>();
            si.StartupInfo.dwFlags = Native.STARTF_USESTDHANDLES;
            si.StartupInfo.hStdInput = inR;
            si.StartupInfo.hStdOutput = outW;
            si.StartupInfo.hStdError = errW;
            var cmd = new StringBuilder($"\"{Layout.Python}\" -u \"{Path.Combine(Layout.StepsDir, _spec.Script)}\"");
            var env = Marshal.StringToHGlobalUni(EnvironmentBlock());
            allocs.Add(env);
            var flags = Native.CREATE_SUSPENDED | Native.CREATE_UNICODE_ENVIRONMENT | Native.EXTENDED_STARTUPINFO_PRESENT | Native.CREATE_NO_WINDOW;
            if (_spec.BelowNormal) flags |= Native.BELOW_NORMAL_PRIORITY_CLASS;
            Native.PROCESS_INFORMATION pi;
            bool ok = _spec.Mode switch
            {
                Mode.JobOnly or Mode.AppContainerOnly => Native.CreateProcessW(null, cmd, 0, 0, true, flags, env, _r.AttemptDir, ref si, out pi),
                Mode.SlotLowIntegrity => Native.CreateProcessAsUserW(_spec.Slot!.LowToken, null, cmd, 0, 0, true, flags, env, _r.AttemptDir, ref si, out pi),
                _ => Native.CreateProcessAsUserW(_spec.ServiceLogonToken ? _spec.Slot!.ServiceToken : _spec.Slot!.Token, null, cmd, 0, 0, true, flags, env, _r.AttemptDir, ref si, out pi),
            };
            if (!ok) throw Native.Win32("CreateProcess");
            if (!Native.AssignProcessToJobObject(_job, pi.hProcess))
            {
                Native.TerminateProcess(pi.hProcess, 1);
                throw Native.Win32("AssignProcessToJobObject");
            }
            _process = pi.hProcess;
            Pid = pi.dwProcessId;
            _clock = Stopwatch.StartNew();
            Native.ResumeThread(pi.hThread);
            Native.CloseHandle(pi.hThread);
        }
        finally
        {
            Native.DeleteProcThreadAttributeList(attrs);
            foreach (var p in allocs) Marshal.FreeHGlobal(p);
            if (acSid != 0) Native.LocalFree(acSid);
            foreach (var c in capSids) Native.LocalFree(c);
            Native.CloseHandle(inR);
            Native.CloseHandle(outW);
            Native.CloseHandle(errW);
        }

        _stdin = new FileStream(new SafeFileHandle(inW, true), FileAccess.Write, 1);
        var start = new JsonObject
        {
            ["type"] = "start",
            ["attempt_id"] = _spec.Id,
            ["work_dir"] = _r.AttemptDir,
            ["inputs"] = _spec.Input.DeepClone(),
        };
        var line = Encoding.UTF8.GetBytes(start.ToJsonString() + "\n");
        try { _stdin.Write(line); _stdin.Flush(); } catch (IOException) { /* step already gone */ }
        StartReader(outR, _r.Stdout, stdout: true);
        StartReader(errR, _r.Stderr, stdout: false);
    }

    private void StartReader(IntPtr handle, List<string> sink, bool stdout)
    {
        var t = new Thread(() =>
        {
            using var reader = new StreamReader(new FileStream(new SafeFileHandle(handle, true), FileAccess.Read, 4096), Encoding.UTF8);
            string? line;
            try
            {
                while ((line = reader.ReadLine()) is not null)
                {
                    if (stdout && _r.FirstLineMs < 0) { _r.FirstLineMs = _clock.Elapsed.TotalMilliseconds; _firstLine.TrySetResult(true); }
                    if (line.Length > 4000) line = line[..4000];
                    if (stdout && line.StartsWith("RESULT ", StringComparison.Ordinal))
                    {
                        try { _r.Result = JsonNode.Parse(line[7..]); } catch (JsonException) { }
                    }
                    lock (sink) { if (sink.Count < MaxLines) sink.Add(line); }
                }
            }
            catch (IOException) { }
            if (stdout) _firstLine.TrySetResult(false);
        }) { IsBackground = true };
        _readers.Add(t);
        t.Start();
    }

    private void ConfigureJob()
    {
        var ext = new Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        ext.BasicLimitInformation.LimitFlags = Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | Native.JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION
            | Native.JOB_OBJECT_LIMIT_ACTIVE_PROCESS | Native.JOB_OBJECT_LIMIT_JOB_MEMORY;
        ext.BasicLimitInformation.ActiveProcessLimit = (uint)_spec.ProcessLimit;
        ext.JobMemoryLimit = (UIntPtr)((ulong)_spec.MemoryLimitMb * 1024 * 1024);
        Set(Native.JobObjectExtendedLimitInformation, ext);
        if (_spec.CpuCapPercent > 0)
            Set(Native.JobObjectCpuRateControlInformation, new Native.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
            {
                ControlFlags = Native.JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | Native.JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
                CpuRate = (uint)(_spec.CpuCapPercent * 100),
            });
        if (_spec.UiRestrictions != 0) Set(Native.JobObjectBasicUIRestrictions, _spec.UiRestrictions);
        _port = Native.CreateIoCompletionPort(Native.INVALID_HANDLE_VALUE, IntPtr.Zero, UIntPtr.Zero, 1);
        if (_port == IntPtr.Zero) throw Native.Win32("CreateIoCompletionPort");
        Set(Native.JobObjectAssociateCompletionPortInformation, new Native.JOBOBJECT_ASSOCIATE_COMPLETION_PORT { CompletionKey = 1, CompletionPort = _port });
        new Thread(PumpJobMessages) { IsBackground = true }.Start();
    }

    private void Set<T>(int cls, T value) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var p = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(value, p, false);
            if (!Native.SetInformationJobObject(_job, cls, p, size)) throw Native.Win32($"SetInformationJobObject({cls})");
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    private T Query<T>(int cls) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var p = Marshal.AllocHGlobal(size);
        try
        {
            if (!Native.QueryInformationJobObject(_job, cls, p, size, IntPtr.Zero)) throw Native.Win32($"QueryInformationJobObject({cls})");
            return Marshal.PtrToStructure<T>(p);
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    private void PumpJobMessages()
    {
        while (true)
        {
            if (!Native.GetQueuedCompletionStatus(_port, out var msg, out _, out _, 250))
            {
                if (_done.Task.IsCompleted) return;
                continue;
            }
            var name = msg switch
            {
                Native.JOB_OBJECT_MSG_ACTIVE_PROCESS_LIMIT => "active_process_limit",
                Native.JOB_OBJECT_MSG_ACTIVE_PROCESS_ZERO => "active_process_zero",
                Native.JOB_OBJECT_MSG_NEW_PROCESS => "new_process",
                Native.JOB_OBJECT_MSG_EXIT_PROCESS => "exit_process",
                Native.JOB_OBJECT_MSG_ABNORMAL_EXIT_PROCESS => "abnormal_exit_process",
                Native.JOB_OBJECT_MSG_PROCESS_MEMORY_LIMIT => "process_memory_limit",
                Native.JOB_OBJECT_MSG_JOB_MEMORY_LIMIT => "job_memory_limit",
                _ => $"msg_{msg}",
            };
            lock (_jobMessages) _jobMessages[name] = _jobMessages.GetValueOrDefault(name) + 1;
            // A limit hit ends the attempt at once and is recorded (RNF-004: "encerrada ao exceder limites").
            if (msg is Native.JOB_OBJECT_MSG_ACTIVE_PROCESS_LIMIT) _limit.TrySetResult("process_limit");
            if (msg is Native.JOB_OBJECT_MSG_JOB_MEMORY_LIMIT or Native.JOB_OBJECT_MSG_PROCESS_MEMORY_LIMIT) _limit.TrySetResult("memory_limit");
        }
    }

    private async Task Supervise()
    {
        var exited = WaitHandleTask(_process, Timeout.Infinite);
        var timeout = Task.Delay(_spec.TimeoutMs);
        var first = await Task.WhenAny(exited, timeout, _limit.Task);
        if (first == exited)
        {
            _r.Outcome = "exited";
        }
        else if (first == _limit.Task)
        {
            _r.Outcome = "resource_limit";
            _r.LimitHit = _limit.Task.Result;
        }
        else
        {
            _r.Outcome = "timeout";
            // ADR-007: stdin EOF means "stop now"; the job is terminated after a short grace period.
            try { _stdin?.Dispose(); } catch { }
            await Task.WhenAny(exited, Task.Delay(_spec.GraceMs));
        }
        _r.RunMs = _clock.Elapsed.TotalMilliseconds;
        End();
    }

    private static Task WaitHandleTask(IntPtr handle, int ms)
    {
        var wh = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(handle, false) };
        var tcs = new TaskCompletionSource();
        ThreadPool.RegisterWaitForSingleObject(wh, (_, _) => tcs.TrySetResult(), null, ms, true);
        return tcs.Task;
    }

    private void End()
    {
        if (_ending) return;
        _ending = true;
        var sw = Stopwatch.StartNew();
        try
        {
            if (_job != IntPtr.Zero)
            {
                Native.TerminateJobObject(_job, 0xDEAD);
                var deadline = Stopwatch.StartNew();
                Native.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION acc;
                do
                {
                    acc = Query<Native.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(Native.JobObjectBasicAccountingInformation);
                    if (acc.ActiveProcesses == 0) break;
                    Thread.Sleep(20);
                } while (deadline.ElapsedMilliseconds < 5000);
                _r.ActiveAfterTerminate = acc.ActiveProcesses;
                _r.CpuMs = (acc.TotalUserTime + acc.TotalKernelTime) / 10_000.0;
                _r.TotalProcesses = acc.TotalProcesses;
                _r.PeakJobMemoryMb = (double)Query<Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(Native.JobObjectExtendedLimitInformation).PeakJobMemoryUsed / 1048576.0;
            }
            if (_process != IntPtr.Zero && Native.GetExitCodeProcess(_process, out var code)) _r.ExitCode = code;
            try { _stdin?.Dispose(); } catch { }

            if (_spec.Slot is { } slot && _spec.Mode.UsesSlotAccount())
            {
                try { _r.SweepKilled = Sweep(slot); }
                catch (Exception e) { _r.SweepError = e.Message; }
            }
            Cleanup();
        }
        catch (Exception e)
        {
            _r.CleanupError ??= e.Message;
        }
        finally
        {
            _r.EndMs = sw.Elapsed.TotalMilliseconds;
            // The pipes close with the last process; snapshot what the readers collected.
            foreach (var t in _readers) t.Join(2000);
            lock (_r.Stdout) _r.Stdout = [.. _r.Stdout];
            lock (_r.Stderr) _r.Stderr = [.. _r.Stderr];
            lock (_jobMessages) _r.JobMessages = new(_jobMessages);
            if (_process != IntPtr.Zero) Native.CloseHandle(_process);
            if (_job != IntPtr.Zero) Native.CloseHandle(_job);
            _done.TrySetResult(_r);
            if (_port != IntPtr.Zero) { Thread.Sleep(300); Native.CloseHandle(_port); }
        }
    }

    // Kills every process still running under the slot account: anything the step started outside
    // the job (for example through WMI or the Task Scheduler). A slot runs one attempt at a time.
    public static int Sweep(Slot slot) => slot.Impersonate(() =>
    {
        var killed = 0;
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (p.Id is 0 or 4) continue;
                var h = Native.OpenProcess(Native.PROCESS_TERMINATE | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                if (h == IntPtr.Zero) continue;
                try
                {
                    if (!Native.OpenProcessToken(h, Native.TOKEN_QUERY | 0x2, out var tok)) continue;
                    SecurityIdentifier? owner;
                    try { using var id = new WindowsIdentity(tok); owner = id.User; }
                    finally { Native.CloseHandle(tok); }
                    if (owner == slot.Sid && Native.TerminateProcess(h, 0xDEAD)) killed++;
                }
                finally { Native.CloseHandle(h); }
            }
        }
        return killed;
    });

    private void Cleanup()
    {
        var dir = _r.AttemptDir;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { _r.CleanupOk = true; return; }
        for (var i = 0; i < 3; i++)
        {
            try { Acl.ForceDelete(dir); _r.CleanupOk = true; return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _r.CleanupError = e.Message; Thread.Sleep(200); }
        }
        if (_spec.Slot is { } slot && _spec.Mode.UsesSlotAccount())
        {
            _r.CleanupNeededImpersonation = true;
            try
            {
                slot.Impersonate(() => { Acl.ForceDelete(dir); return 0; });
                _r.CleanupOk = !Directory.Exists(dir);
                if (_r.CleanupOk) _r.CleanupError = null;
            }
            catch (Exception e) { _r.CleanupError = e.Message; }
        }
    }
}

public static class Acl
{
    public static void CreateDirectory(string path, string sddl)
    {
        if (!Native.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var sd, out _))
            throw Native.Win32("ConvertStringSecurityDescriptorToSecurityDescriptor");
        try
        {
            var sa = new Native.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<Native.SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
            if (!Native.CreateDirectoryW(path, ref sa)) throw Native.Win32("CreateDirectory");
        }
        finally { Native.LocalFree(sd); }
    }

    public static void ForceDelete(string dir)
    {
        foreach (var f in Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            try { File.SetAttributes(f, FileAttributes.Normal); } catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
        }
        Directory.Delete(dir, recursive: true);
    }

    // Grants the slot SIDs (and their AppContainer SIDs) access to the agent's window station and
    // desktop, which a process needs to initialise user32 (the browser does).
    public static void GrantWindowStation(IEnumerable<SecurityIdentifier> sids)
    {
        Grant(Native.GetProcessWindowStation(), 0x37F);
        Grant(Native.GetThreadDesktop(Native.GetCurrentThreadId()), 0x1FF);

        void Grant(IntPtr handle, int mask)
        {
            uint info = 4; // DACL_SECURITY_INFORMATION
            Native.GetUserObjectSecurity(handle, ref info, null, 0, out var needed);
            var buf = new byte[needed];
            if (!Native.GetUserObjectSecurity(handle, ref info, buf, needed, out _)) throw Native.Win32("GetUserObjectSecurity");
            var sd = new RawSecurityDescriptor(buf, 0);
            var dacl = sd.DiscretionaryAcl ?? new RawAcl(GenericAcl.AclRevision, 1);
            foreach (var sid in sids) dacl.InsertAce(dacl.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, mask, sid, false, null));
            sd.DiscretionaryAcl = dacl;
            var bin = new byte[sd.BinaryLength];
            sd.GetBinaryForm(bin, 0);
            if (!Native.SetUserObjectSecurity(handle, ref info, bin)) throw Native.Win32("SetUserObjectSecurity");
        }
    }
}
