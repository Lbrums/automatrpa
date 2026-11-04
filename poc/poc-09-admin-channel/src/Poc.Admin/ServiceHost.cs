using System.Runtime.InteropServices;

namespace Poc.Admin;

/// <summary>Minimal Windows service host (no package): `sc start PocAdminCore` runs the channel server under the
/// service's virtual account until the SCM sends STOP. Arguments come from the service's binPath.</summary>
public static unsafe class ServiceHost
{
    public const string Name = "PocAdminCore";
    const int SERVICE_WIN32_OWN_PROCESS = 0x10, SERVICE_RUNNING = 4, SERVICE_STOPPED = 1, SERVICE_START_PENDING = 2,
        SERVICE_STOP_PENDING = 3, SERVICE_ACCEPT_STOP = 1, SERVICE_CONTROL_STOP = 1;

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
    static readonly HandlerProc HandlerDelegate = Handler;
    static IntPtr _handle;
    static readonly ManualResetEventSlim Stop = new();
    static Server.Options? _options;

    public static int Run(Server.Options o)
    {
        _options = o;
        var name = Marshal.StringToHGlobalUni(Name);
        var table = stackalloc TableEntry[2];
        table[0] = new TableEntry { Name = name, Proc = Marshal.GetFunctionPointerForDelegate(MainDelegate) };
        table[1] = default;
        return StartServiceCtrlDispatcherW(table) ? 0 : Marshal.GetLastWin32Error();
    }

    static void Set(int state, int exit = 0)
    {
        var s = new ServiceStatus
        {
            Type = SERVICE_WIN32_OWN_PROCESS, State = state, Win32ExitCode = exit, WaitHint = 30000,
            ControlsAccepted = state == SERVICE_RUNNING ? SERVICE_ACCEPT_STOP : 0,
        };
        SetServiceStatus(_handle, ref s);
    }

    static int Handler(int control, int type, IntPtr data, IntPtr ctx)
    {
        if (control == SERVICE_CONTROL_STOP) { Set(SERVICE_STOP_PENDING); Stop.Set(); }
        return 0;
    }

    static void ServiceMain(int argc, IntPtr argv)
    {
        _handle = RegisterServiceCtrlHandlerExW(Name, Marshal.GetFunctionPointerForDelegate(HandlerDelegate), IntPtr.Zero);
        Set(SERVICE_START_PENDING);
        try
        {
            var app = Server.Build(_options!);
            app.StartAsync().GetAwaiter().GetResult();
            Set(SERVICE_RUNNING);
            Stop.Wait();
            app.StopAsync().GetAwaiter().GetResult();
            Set(SERVICE_STOPPED);
        }
        catch (Exception e)
        {
            try { File.AppendAllText(_options!.AuditFile + ".error.txt", e + "\n"); } catch { }
            Set(SERVICE_STOPPED, 1066 /* ERROR_SERVICE_SPECIFIC_ERROR */);
        }
    }
}
