using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AutomatRpa.Platform.Windows;

/// <summary>Runs a process as a Windows service under the service control manager (RNF-010, the minimal installer
/// of M3), without a dependency: the dispatcher, the control handler and the status reports of the Win32 service
/// API. Stop and shutdown cancel the body's token; the service reports STOPPED with the body's exit code.</summary>
public static class WindowsService
{
    private const int ServiceWin32OwnProcess = 0x10;
    private const int StateStopped = 1;
    private const int StateStartPending = 2;
    private const int StateStopPending = 3;
    private const int StateRunning = 4;
    private const int AcceptStop = 0x1;
    private const int AcceptShutdown = 0x4;
    private const int ControlStop = 0x1;
    private const int ControlInterrogate = 0x4;
    private const int ControlShutdown = 0x5;
    private const int ErrorServiceSpecific = 1066;
    private const int ErrorFailedServiceControllerConnect = 1063;

    // Kept alive for the whole run: the service control manager calls them from its own threads.
    private static ServiceMain? main;
    private static HandlerEx? handler;
    private static IntPtr statusHandle;
    private static CancellationTokenSource? stopping;
    private static string serviceName = string.Empty;
    private static Func<CancellationToken, Task<int>>? serviceBody;
    private static int exitCode;

    /// <summary>Whether the process was started by the service control manager rather than from a console.</summary>
    public static bool IsService => Environment.UserInteractive is false;

    /// <summary>Runs <paramref name="body"/> as the service <paramref name="name"/> and returns its exit code once the
    /// service control manager let the process go.</summary>
    /// <exception cref="InvalidOperationException">The process was not started by the service control manager.</exception>
    public static int Run(string name, Func<CancellationToken, Task<int>> body)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(body);
        serviceName = name;
        serviceBody = body;
        main = Main;
        handler = Handler;
        var table = new[] { new ServiceTableEntry { Name = name, Proc = main }, default };
        if (!StartServiceCtrlDispatcher(table))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException(error == ErrorFailedServiceControllerConnect
                ? "this process was not started by the service control manager: use 'run' without --service from a console"
                : $"this process cannot run as a service under the service control manager: {new Win32Exception(error).Message}");
        }

        return exitCode;
    }

    private static void Main(int argc, IntPtr argv)
    {
        statusHandle = RegisterServiceCtrlHandlerEx(serviceName, handler!, IntPtr.Zero);
        if (statusHandle == IntPtr.Zero)
        {
            exitCode = 1;
            return;
        }

        stopping = new CancellationTokenSource();
        Report(StateStartPending, 0, 30000);
        try
        {
            // The body blocks until it stops: run it off the dispatcher thread so RUNNING is reported at once.
            var token = stopping.Token;
            var running = Task.Run(() => serviceBody!(token), CancellationToken.None);
            Report(StateRunning, 0, 0);
            exitCode = running.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            exitCode = 0;
        }
        catch (Exception)
        {
            // Nothing may escape to the dispatcher's thread: the process would end without reporting STOPPED.
            exitCode = 1;
        }

        // The token source is not disposed: the control handler may still cancel it from another thread.
        Report(StateStopped, exitCode, 0);
    }

    private static int Handler(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ControlStop or ControlShutdown:
                Report(StateStopPending, 0, 30000);
                try
                {
                    stopping?.Cancel();
                }
                catch (AggregateException)
                {
                    // A callback of the token failed; the body still sees the cancellation.
                }

                return 0;
            case ControlInterrogate:
                return 0;
            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    private static void Report(int state, int code, int waitHint)
    {
        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == StateRunning ? AcceptStop | AcceptShutdown : 0,
            Win32ExitCode = code == 0 ? 0 : ErrorServiceSpecific,
            ServiceSpecificExitCode = code,
            WaitHint = waitHint,
        };
        SetServiceStatus(statusHandle, ref status);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMain(int argc, IntPtr argv);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int HandlerEx(int control, int eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        public string? Name;
        public ServiceMain? Proc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int ServiceType;
        public int CurrentState;
        public int ControlsAccepted;
        public int Win32ExitCode;
        public int ServiceSpecificExitCode;
        public int CheckPoint;
        public int WaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "StartServiceCtrlDispatcherW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcher([In] ServiceTableEntry[] table);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "RegisterServiceCtrlHandlerExW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, HandlerEx handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);
}
