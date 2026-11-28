using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using AutomatRpa.Abstractions.Isolation;
using Microsoft.Win32.SafeHandles;

namespace AutomatRpa.Platform.Windows;

/// <summary>Each attempt in a Job Object of its own (ADR-006, rules 3, 4 and 6):
/// <list type="bullet">
/// <item>the process is created suspended, assigned to the Job and only then resumed, so nothing it starts escapes;</item>
/// <item>the Job ends every process when it is closed, ends a process on an unhandled exception, allows no breakaway,
/// and limits the memory of all the attempt's processes and how many run at once;</item>
/// <item>the Job's completion port tells the host when a limit is reached: the Job is ended and the attempt reports
/// the limit (RNF-004);</item>
/// <item>the environment is built from nothing (TEMP, USERPROFILE and APPDATA point to the attempt directory) and the
/// process inherits only its three pipe ends (ADR-007 Part 2: no secret in the environment);</item>
/// <item>when the step's main process ends, the Job is ended, so nothing it left behind keeps running.</item>
/// </list>
/// With slots, each attempt runs under a slot account with its token lowered to Low integrity (rules 1, 2 and 5);
/// without, under the agent's own account.</summary>
public sealed class JobObjectStepHost : IStepHost
{
    private readonly Queue<SlotAccount>? free;

    /// <summary>A host whose attempts run under the agent's own account, in their Job.</summary>
    public JobObjectStepHost()
    {
    }

    /// <summary>A host whose attempts run each under a free slot of <paramref name="slots"/>, with the slot's token
    /// lowered to Low integrity, in an attempt directory created with the descriptor of ADR-006 rule 5. A slot runs
    /// one attempt at a time (rule 6); the agent never starts more attempts than it has slots.</summary>
    public JobObjectStepHost(IReadOnlyList<SlotAccount> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);
        free = new Queue<SlotAccount>(slots);
        // Without these rights every attempt would fail at its start (F-2): say which ones once, here.
        if (!SlotProcessRights.Enable())
        {
            throw new InvalidOperationException("the agent's account needs the rights " + string.Join(" and ", SlotProcessRights.Names) +
                " to run attempts under slot accounts (ADR-006, rule 2)");
        }
    }

    /// <inheritdoc />
    public IHostedStep Start(StepStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        var program = ResolveProgram(start.FileName);
        var slot = Take();
        try
        {
            return Start(start, program, slot);
        }
        catch
        {
            Give(slot);
            throw;
        }
    }

    private SlotAccount? Take()
    {
        if (free is null)
        {
            return null;
        }

        lock (free)
        {
            return free.TryDequeue(out var slot) ? slot : throw new InvalidOperationException("no slot is free for the attempt");
        }
    }

    private void Give(SlotAccount? slot)
    {
        if (slot is not null && free is not null)
        {
            lock (free)
            {
                free.Enqueue(slot);
            }
        }
    }

    /// <summary>Gives the slot back once its attempt ended (rule 6): processes of the slot still running ran outside
    /// the Job, and are ended first. A slot whose processes cannot all be ended is not given back, so no later
    /// attempt shares the account with them.</summary>
    private void Release(SlotAccount? slot)
    {
        if (slot is null)
        {
            return;
        }

        try
        {
            slot.EndProcesses();
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            return;
        }

        Give(slot);
    }

    private Hosted Start(StepStart start, string program, SlotAccount? slot)
    {
        if (slot is null)
        {
            Directory.CreateDirectory(start.WorkingDirectory);
        }
        else
        {
            AttemptDirectorySecurity.Create(start.WorkingDirectory, slot.Sid);
        }

        using var token = slot?.LowIntegrityToken();
        var job = JobNative.CreateJob(start.Limits);
        AnonymousPipeServerStream? input = null, output = null, error = null;
        try
        {
            input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            var (process, thread) = JobNative.CreateSuspended(token, program, CommandLine(program, start.Arguments), Environment(program, start.WorkingDirectory),
                start.WorkingDirectory, input.ClientSafePipeHandle, output.ClientSafePipeHandle, error.ClientSafePipeHandle);
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            try
            {
                job.Assign(process);
                JobNative.Resume(thread);
            }
            catch
            {
                JobNative.Terminate(process);
                process.Dispose();
                throw;
            }
            finally
            {
                thread.Dispose();
            }

            return new Hosted(job, process, input, output, error, start.Limits, () => Release(slot));
        }
        catch
        {
            input?.Dispose();
            output?.Dispose();
            error?.Dispose();
            job.Dispose();
            throw;
        }
    }

    /// <summary>The full path of the program: as given when rooted, else the first match on the agent's PATH.</summary>
    public static string ResolveProgram(string fileName)
    {
        if (Path.IsPathRooted(fileName))
        {
            return fileName;
        }

        var names = Path.HasExtension(fileName) ? [fileName] : new[] { fileName + ".exe", fileName };
        foreach (var directory in (System.Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory.Trim('"'), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException($"the step program '{fileName}' is not on the agent's PATH");
    }

    /// <summary>The command line, each argument quoted as the C runtime reads it back.</summary>
    public static string CommandLine(string program, IReadOnlyList<string> arguments)
    {
        var line = new StringBuilder();
        Quote(line, program);
        foreach (var argument in arguments)
        {
            line.Append(' ');
            Quote(line, argument);
        }

        return line.ToString();
    }

    /// <summary>The environment of a step, from nothing (ADR-006, rule 3): what Windows and an interpreter need, the
    /// profile folders in the attempt directory, and the program's own folder on the PATH.</summary>
    public static SortedDictionary<string, string> Environment(string program, string workDir)
    {
        var system = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
        var system32 = System.Environment.SystemDirectory;
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = system,
            ["windir"] = system,
            ["SystemDrive"] = Path.GetPathRoot(system)!.TrimEnd('\\'),
            ["ComSpec"] = Path.Combine(system32, "cmd.exe"),
            ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            ["OS"] = "Windows_NT",
            ["NUMBER_OF_PROCESSORS"] = System.Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
            ["PROCESSOR_ARCHITECTURE"] = System.Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "AMD64",
            ["PATH"] = string.Join(';', Path.GetDirectoryName(program)!, system32, system, Path.Combine(system32, "Wbem")),
            ["TEMP"] = workDir,
            ["TMP"] = workDir,
            ["USERPROFILE"] = workDir,
            ["APPDATA"] = workDir,
            ["LOCALAPPDATA"] = workDir,
            ["HOMEDRIVE"] = Path.GetPathRoot(workDir)!.TrimEnd('\\'),
            ["HOMEPATH"] = workDir[Path.GetPathRoot(workDir)!.TrimEnd('\\').Length..],
        };
        return variables;
    }

    private static void Quote(StringBuilder line, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            line.Append(argument);
            return;
        }

        line.Append('"');
        for (var i = 0; i < argument.Length; i++)
        {
            var backslashes = 0;
            while (i < argument.Length && argument[i] == '\\')
            {
                backslashes++;
                i++;
            }

            if (i == argument.Length)
            {
                line.Append('\\', backslashes * 2);
            }
            else if (argument[i] == '"')
            {
                line.Append('\\', (backslashes * 2) + 1).Append('"');
            }
            else
            {
                line.Append('\\', backslashes).Append(argument[i]);
            }
        }

        line.Append('"');
    }

    private sealed class Hosted : IHostedStep
    {
        private readonly JobNative.Job job;
        private readonly SafeProcessHandle process;
        private readonly AnonymousPipeServerStream[] pipes;
        private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly RegisteredWaitHandle wait;
        private readonly ManualResetEvent processEvent;
        private readonly Action release;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> processIds = new();
        private string? limit;
        private int exitCode;
        private int disposed;

        public Hosted(JobNative.Job job, SafeProcessHandle process, AnonymousPipeServerStream input, AnonymousPipeServerStream output,
            AnonymousPipeServerStream error, AttemptLimits limits, Action release)
        {
            this.release = release;
            this.job = job;
            this.process = process;
            pipes = [input, output, error];
            Input = new StreamWriter(input, new UTF8Encoding(false));
            Output = new StreamReader(output, Encoding.UTF8);
            ErrorOutput = new StreamReader(error, Encoding.UTF8);
            processIds[JobNative.ProcessId(process)] = 0;
            job.Watch((message, value) =>
            {
                if (message == JobNative.MessageNewProcess)
                {
                    // The message's value is the new process's id (JOB_OBJECT_MSG_NEW_PROCESS).
                    processIds[(int)value] = 0;
                    return;
                }

                var reason = message switch
                {
                    JobNative.MessageJobMemoryLimit => string.Create(CultureInfo.InvariantCulture,
                        $"the attempt reached its memory limit of {limits.JobMemoryBytes / (1024 * 1024)} MB"),
                    JobNative.MessageActiveProcessLimit => string.Create(CultureInfo.InvariantCulture,
                        $"the attempt reached its limit of {limits.ActiveProcesses} processes running at once"),
                    _ => null,
                };
                if (reason is not null)
                {
                    Interlocked.CompareExchange(ref limit, reason, null);
                    job.Terminate();
                }
            });
            processEvent = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false) };
            wait = ThreadPool.RegisterWaitForSingleObject(processEvent, (_, _) =>
            {
                exitCode = JobNative.ExitCode(process);
                // Whatever the step left running ends with it (rule 6), so its pipes close.
                job.Terminate();
                exited.TrySetResult();
            }, null, Timeout.Infinite, executeOnlyOnce: true);
        }

        public StreamWriter Input { get; }

        public StreamReader Output { get; }

        public StreamReader ErrorOutput { get; }

        public bool HasExited => exited.Task.IsCompleted;

        public int ExitCode => HasExited ? exitCode : throw new InvalidOperationException("the step process has not ended");

        public string? LimitExceeded => Volatile.Read(ref limit);

        public Task WaitForExitAsync(CancellationToken cancellation = default) => exited.Task.WaitAsync(cancellation);

        public void Kill() => job.Terminate();

        public IReadOnlyCollection<int> ProcessIds => [.. processIds.Keys];

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }

            job.Terminate();
            // Rule 6: the Job holds no running process before the slot is swept and given back.
            job.WaitEmpty(TimeSpan.FromSeconds(10));
            wait.Unregister(null);
            processEvent.Dispose();
            Input.Dispose();
            Output.Dispose();
            ErrorOutput.Dispose();
            foreach (var pipe in pipes)
            {
                pipe.Dispose();
            }

            job.Dispose();
            process.Dispose();
            // The Job is ended: no process of this attempt runs under the slot any more (rule 6).
            release();
        }
    }
}

/// <summary>The Win32 calls of the Job Object host.</summary>
internal static class JobNative
{
    internal const uint MessageActiveProcessLimit = 3;
    internal const uint MessageNewProcess = 6;
    internal const uint MessageJobMemoryLimit = 10;

    private const uint LimitActiveProcess = 0x8;
    private const uint LimitJobMemory = 0x200;
    private const uint LimitDieOnUnhandledException = 0x400;
    private const uint LimitKillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;
    private const int AssociateCompletionPortInformation = 7;
    private const uint CreateSuspendedFlag = 0x4;
    private const uint CreateUnicodeEnvironment = 0x400;
    private const uint ExtendedStartupInfoPresent = 0x80000;
    private const uint CreateNoWindow = 0x08000000;
    private const int StartfUseStdHandles = 0x100;
    private static readonly IntPtr ProcThreadAttributeHandleList = 0x20002;

    /// <summary>A Job Object with the attempt's limits and its completion port.</summary>
    internal sealed class Job : IDisposable
    {
        private static readonly UIntPtr StopKey = 1;

        private readonly SafeFileHandle handle;
        private readonly SafeFileHandle port;
        private Thread? watcher;

        internal Job(SafeFileHandle handle, SafeFileHandle port)
        {
            this.handle = handle;
            this.port = port;
        }

        internal void Assign(SafeProcessHandle process) => Check(AssignProcessToJobObject(handle, process));

        /// <summary>Waits until no process of the Job is running, up to <paramref name="limit"/>.</summary>
        internal void WaitEmpty(TimeSpan limit)
        {
            var deadline = Environment.TickCount64 + (long)limit.TotalMilliseconds;
            while (!handle.IsClosed && ActiveProcesses() > 0 && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(10);
            }
        }

        private uint ActiveProcesses()
        {
            var info = new BasicAccounting();
            return QueryInformationJobObject(handle, JobObjectBasicAccountingInformation, ref info, Marshal.SizeOf<BasicAccounting>(), IntPtr.Zero)
                ? info.ActiveProcesses
                : 0;
        }

        internal void Terminate()
        {
            if (!handle.IsClosed)
            {
                TerminateJobObject(handle, 1);
            }
        }

        /// <summary>Calls <paramref name="onMessage"/> for each message of the Job's completion port, on a thread
        /// of its own, until the port is closed.</summary>
        internal void Watch(Action<uint, IntPtr> onMessage)
        {
            watcher = new Thread(() =>
            {
                try
                {
                    // The Job's messages carry key 0; Dispose posts StopKey to end the loop before the port closes.
                    while (GetQueuedCompletionStatus(port, out var message, out var key, out var value, uint.MaxValue) && key != StopKey)
                    {
                        onMessage(message, value);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // The port was closed: nothing more to watch.
                }
            })
            { IsBackground = true, Name = "attempt job" };
            watcher.Start();
        }

        public void Dispose()
        {
            if (watcher is not null && !port.IsClosed)
            {
                PostQueuedCompletionStatus(port, 0, StopKey, IntPtr.Zero);
                watcher.Join(TimeSpan.FromSeconds(5));
            }

            handle.Dispose();
            port.Dispose();
        }
    }

    internal static Job CreateJob(AttemptLimits limits)
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var port = CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
        if (port.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        try
        {
            var info = new ExtendedLimits
            {
                Basic = new BasicLimits
                {
                    LimitFlags = LimitKillOnJobClose | LimitDieOnUnhandledException | LimitActiveProcess | LimitJobMemory,
                    ActiveProcessLimit = (uint)limits.ActiveProcesses,
                },
                JobMemoryLimit = checked((UIntPtr)(ulong)limits.JobMemoryBytes),
            };
            Check(SetInformationJobObject(handle, ExtendedLimitInformation, ref info, Marshal.SizeOf<ExtendedLimits>()));
            var association = new CompletionPortAssociation { CompletionKey = IntPtr.Zero, CompletionPort = port.DangerousGetHandle() };
            Check(SetInformationJobObject(handle, AssociateCompletionPortInformation, ref association, Marshal.SizeOf<CompletionPortAssociation>()));
            return new Job(handle, port);
        }
        catch
        {
            handle.Dispose();
            port.Dispose();
            throw;
        }
    }

    /// <summary>Creates the process suspended, inheriting only the three pipe ends.</summary>
    internal static (SafeProcessHandle Process, SafeFileHandle Thread) CreateSuspended(SafeAccessTokenHandle? token, string program, string commandLine,
        IReadOnlyDictionary<string, string> environment, string workDir, SafeHandle stdin, SafeHandle stdout, SafeHandle stderr)
    {
        var block = new StringBuilder();
        foreach (var (name, value) in environment)
        {
            block.Append(name).Append('=').Append(value).Append('\0');
        }

        block.Append('\0');
        var environmentBlock = Marshal.StringToHGlobalUni(block.ToString());
        var handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
        IntPtr attributes = IntPtr.Zero;
        var added = new List<SafeHandle>();
        try
        {
            foreach (var pipe in new[] { stdin, stdout, stderr })
            {
                var ok = false;
                pipe.DangerousAddRef(ref ok);
                added.Add(pipe);
            }

            Marshal.WriteIntPtr(handles, 0, stdin.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size, stdout.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size * 2, stderr.DangerousGetHandle());
            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size));
            Check(UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeHandleList, handles, IntPtr.Size * 3, IntPtr.Zero, IntPtr.Zero));
            var startup = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Cb = Marshal.SizeOf<StartupInfoEx>(),
                    Flags = StartfUseStdHandles,
                    StdInput = stdin.DangerousGetHandle(),
                    StdOutput = stdout.DangerousGetHandle(),
                    StdError = stderr.DangerousGetHandle(),
                },
                AttributeList = attributes,
            };
            // CreateProcessW may write to the command line: a writable, terminated copy.
            var line = (commandLine + '\0').ToCharArray();
            const uint flags = CreateSuspendedFlag | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | CreateNoWindow;
            ProcessInformation created;
            Check(token is null
                ? CreateProcessW(program, line, IntPtr.Zero, IntPtr.Zero, inheritHandles: true, flags, environmentBlock, workDir, ref startup, out created)
                : CreateProcessAsUserW(token, program, line, IntPtr.Zero, IntPtr.Zero, inheritHandles: true, flags, environmentBlock, workDir, ref startup, out created));
            return (new SafeProcessHandle(created.Process, ownsHandle: true), new SafeFileHandle(created.Thread, ownsHandle: true));
        }
        finally
        {
            if (attributes != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }

            foreach (var pipe in added)
            {
                pipe.DangerousRelease();
            }

            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(environmentBlock);
        }
    }

    internal static void Resume(SafeFileHandle thread)
    {
        if (ResumeThread(thread) == uint.MaxValue)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    internal static void Terminate(SafeProcessHandle process) => TerminateProcess(process, 1);

    internal static int ExitCode(SafeProcessHandle process) => GetExitCodeProcess(process, out var code) ? (int)code : -1;

    internal static int ProcessId(SafeProcessHandle process) => (int)GetProcessId(process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetProcessId(SafeProcessHandle process);

    private static void Check(bool ok)
    {
        if (!ok)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompletionPortAssociation
    {
        public IntPtr CompletionKey;
        public IntPtr CompletionPort;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Cb;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public IntPtr Reserved2Pointer;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref CompletionPortAssociation info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    private const int JobObjectBasicAccountingInformation = 1;

    /// <summary>JOBOBJECT_BASIC_ACCOUNTING_INFORMATION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAccounting
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, ref BasicAccounting information, int length, IntPtr returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateIoCompletionPort(IntPtr file, IntPtr existingPort, UIntPtr key, uint threads);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetQueuedCompletionStatus(SafeFileHandle port, out uint bytes, out UIntPtr key, out IntPtr overlapped, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostQueuedCompletionStatus(SafeFileHandle port, uint bytes, UIntPtr key, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string application, [In, Out] char[] commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string currentDirectory, ref StartupInfoEx startup,
        out ProcessInformation information);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application, [In, Out] char[] commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string currentDirectory,
        ref StartupInfoEx startup, out ProcessInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
}
