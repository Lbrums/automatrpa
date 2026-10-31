using System.Runtime.InteropServices;

/// <summary>Minimal Windows service host (no package): `sc start PocCore &lt;result-file&gt; &lt;cli args...&gt;` runs one
/// CLI command under the service's virtual account, writes its output to the result file and stops.</summary>
public static unsafe class ServiceHost
{
    const string Name = "PocCore";
    const int SERVICE_WIN32_OWN_PROCESS = 0x10, SERVICE_RUNNING = 4, SERVICE_STOPPED = 1, SERVICE_START_PENDING = 2;

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus { public int Type, State, ControlsAccepted, Win32ExitCode, SpecificExitCode, CheckPoint, WaitHint; }

    [StructLayout(LayoutKind.Sequential)]
    struct TableEntry { public IntPtr Name; public IntPtr Proc; }

    [DllImport("advapi32.dll", SetLastError = true)] static extern bool StartServiceCtrlDispatcherW(TableEntry* table);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr RegisterServiceCtrlHandlerExW(string name, IntPtr handler, IntPtr ctx);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);

    delegate void MainProc(int argc, IntPtr argv);
    delegate int HandlerProc(int control, int type, IntPtr data, IntPtr ctx);
    static readonly MainProc MainDelegate = ServiceMain;
    static readonly HandlerProc HandlerDelegate = (_, _, _, _) => 0;
    static IntPtr _handle;

    public static int Run()
    {
        var name = Marshal.StringToHGlobalUni(Name);
        var table = stackalloc TableEntry[2];
        table[0] = new TableEntry { Name = name, Proc = Marshal.GetFunctionPointerForDelegate(MainDelegate) };
        table[1] = default;
        return StartServiceCtrlDispatcherW(table) ? 0 : Marshal.GetLastWin32Error();
    }

    static void Set(int state, int exit = 0)
    {
        var s = new ServiceStatus { Type = SERVICE_WIN32_OWN_PROCESS, State = state, Win32ExitCode = exit, WaitHint = 30000 };
        SetServiceStatus(_handle, ref s);
    }

    static void ServiceMain(int argc, IntPtr argv)
    {
        _handle = RegisterServiceCtrlHandlerExW(Name, Marshal.GetFunctionPointerForDelegate(HandlerDelegate), IntPtr.Zero);
        Set(SERVICE_START_PENDING);
        var args = new string[argc];
        for (var i = 0; i < argc; i++) args[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
        // args[0] is the service name; args[1] the result file; the rest is the CLI command.
        Set(SERVICE_RUNNING);
        var code = 0;
        if (args.Length >= 3)
        {
            using var w = new StreamWriter(args[1], false);
            code = Cli.Run(args[2..], w);
        }
        Set(SERVICE_STOPPED, code == 0 ? 0 : 1066 /* ERROR_SERVICE_SPECIFIC_ERROR */);
    }
}
