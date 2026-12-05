using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AutomatRpa.Platform.Windows;

/// <summary>Registers the core and the agent as Windows services (RNF-010, the minimal installer of M3; DEC-115):
/// own process, automatic start, the virtual account <c>NT SERVICE\&lt;name&gt;</c> (no password, no administrator
/// role), restart after a failure, and the service SID unrestricted so the DACLs of the ADRs can name it. Needs an
/// administrator.</summary>
public static class ServiceInstaller
{
    private const uint ScManagerAll = 0xF003F;
    private const uint ServiceAll = 0xF01FF;
    private const uint ServiceWin32OwnProcess = 0x10;
    private const uint ServiceAutoStart = 0x2;
    private const uint ServiceErrorNormal = 0x1;
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const int ConfigDescription = 1;
    private const int ConfigFailureActions = 2;
    private const int ConfigServiceSidInfo = 5;
    private const int ConfigFailureActionsFlag = 4;
    private const int ErrorServiceCannotAcceptControl = 1061;
    private const uint ServiceSidTypeUnrestricted = 1;
    private const int ControlStop = 1;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorServiceNotActive = 1062;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceExists = 1073;
    private const int ErrorServiceMarkedForDelete = 1072;
    private const int StateStopped = 1;
    private const int StateRunning = 4;

    /// <summary>The virtual account of the service <paramref name="name"/>.</summary>
    public static string Account(string name) => @"NT SERVICE\" + name;

    /// <summary>The SID of the service <paramref name="name"/>'s virtual account, which exists once the service
    /// does.</summary>
    public static SecurityIdentifier Sid(string name) =>
        (SecurityIdentifier)new NTAccount(Account(name)).Translate(typeof(SecurityIdentifier));

    /// <summary>Creates the service, or updates its configuration when it exists, and returns its account's SID.
    /// The service is not started.</summary>
    /// <param name="name">The service name.</param>
    /// <param name="displayName">The name in the services console.</param>
    /// <param name="description">The description in the services console.</param>
    /// <param name="executable">The full path of the host's executable.</param>
    /// <param name="arguments">Its arguments, quoted here as the C runtime parses them.</param>
    /// <exception cref="Win32Exception">Windows refused (the caller is not an administrator, for example).</exception>
    public static SecurityIdentifier Install(string name, string displayName, string description, string executable, IReadOnlyList<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        var commandLine = CommandLine([Path.GetFullPath(executable), .. arguments]);
        using var manager = Manager();
        var service = CreateServiceW(manager, name, displayName, ServiceAll, ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal,
            commandLine, null, IntPtr.Zero, null, Account(name), null);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            service.Dispose();
            if (error != ErrorServiceExists)
            {
                throw new Win32Exception(error);
            }

            service = OpenServiceW(manager, name, ServiceAll);
            Check(!service.IsInvalid);
            // A running process keeps its old command line and rights: stop it, the caller starts it again.
            StopAndWait(service, name, TimeSpan.FromSeconds(60));
            Check(ChangeServiceConfigW(service, ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal, commandLine, null, IntPtr.Zero, null,
                Account(name), null, displayName));
        }

        using (service)
        {
            Configure(service, description);
        }

        return Sid(name);
    }

    /// <summary>Starts the service and waits until it runs.</summary>
    /// <exception cref="TimeoutException">It did not reach RUNNING in time.</exception>
    public static void Start(string name, TimeSpan timeout)
    {
        using var manager = Manager();
        using var service = Open(manager, name);
        if (!StartServiceW(service, 0, IntPtr.Zero) && Marshal.GetLastPInvokeError() is var error && error != ErrorServiceAlreadyRunning)
        {
            throw new Win32Exception(error);
        }

        Wait(service, StateRunning, timeout, name);
        // RUNNING comes before the host has opened its data: a host that fails at once stops within seconds.
        Thread.Sleep(TimeSpan.FromSeconds(3));
        if (CurrentState(service) != StateRunning)
        {
            Wait(service, StateRunning, TimeSpan.Zero, name);
        }
    }

    /// <summary>Stops the service and waits until it stopped; nothing happens when it does not run.</summary>
    public static void Stop(string name, TimeSpan timeout)
    {
        using var manager = Manager();
        using var service = OpenServiceW(manager, name, ServiceAll);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorServiceDoesNotExist)
            {
                return;
            }

            throw new Win32Exception(error);
        }

        StopAndWait(service, name, timeout);
    }

    /// <summary>Stops and deletes the service; nothing happens when it does not exist. The data folder stays.</summary>
    public static void Uninstall(string name, TimeSpan timeout)
    {
        using var manager = Manager();
        using var service = OpenServiceW(manager, name, ServiceAll);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorServiceDoesNotExist)
            {
                return;
            }

            throw new Win32Exception(error);
        }

        StopAndWait(service, name, timeout);
        if (!DeleteService(service) && Marshal.GetLastPInvokeError() is var deleteError && deleteError != ErrorServiceMarkedForDelete)
        {
            throw new Win32Exception(deleteError);
        }
    }

    /// <summary>Stops the service and points it at <paramref name="executable"/>, keeping its arguments, account
    /// and every other setting (RNF-010, the update of provisional DEC-149). The service is not started.</summary>
    /// <exception cref="Win32Exception">Windows refused, or the service does not exist.</exception>
    public static void ReplaceBinary(string name, string executable, TimeSpan timeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        using var manager = Manager();
        using var service = Open(manager, name);
        var commandLine = WithProgram(BinaryPath(service), Path.GetFullPath(executable));
        StopAndWait(service, name, timeout);
        Check(ChangeServiceConfigW(service, ServiceNoChange, ServiceNoChange, ServiceNoChange, commandLine, null, IntPtr.Zero, null, null, null, null));
    }

    /// <summary>Stops the service and sets its whole command line, program and arguments, as it was before an upgrade
    /// the installer rolls back (ADR-014). The service is not started.</summary>
    /// <exception cref="Win32Exception">Windows refused, or the service does not exist.</exception>
    public static void SetCommandLine(string name, string commandLine, TimeSpan timeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandLine);
        using var manager = Manager();
        using var service = Open(manager, name);
        StopAndWait(service, name, timeout);
        Check(ChangeServiceConfigW(service, ServiceNoChange, ServiceNoChange, ServiceNoChange, commandLine, null, IntPtr.Zero, null, null, null, null));
    }

    /// <summary>Stops the service and adds <c>--maintenance</c> to its command line, or removes it, keeping the
    /// program, the other arguments and every other setting (ADR-013 rule 7, DEC-159). The service is not
    /// started.</summary>
    /// <exception cref="Win32Exception">Windows refused, or the service does not exist.</exception>
    public static void SetMaintenance(string name, bool enabled, TimeSpan timeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var manager = Manager();
        using var service = Open(manager, name);
        var commandLine = WithMaintenance(BinaryPath(service), enabled);
        StopAndWait(service, name, timeout);
        Check(ChangeServiceConfigW(service, ServiceNoChange, ServiceNoChange, ServiceNoChange, commandLine, null, IntPtr.Zero, null, null, null, null));
    }

    /// <summary><paramref name="commandLine"/> ending with <c> --maintenance</c> when <paramref name="enabled"/>, and
    /// without it otherwise. The installer and this method are the only writers of the flag, always last.</summary>
    public static string WithMaintenance(string commandLine, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var text = commandLine.TrimEnd();
        while (text.EndsWith(MaintenanceFlag, StringComparison.Ordinal))
        {
            text = text[..^MaintenanceFlag.Length].TrimEnd();
        }

        return enabled ? text + MaintenanceFlag : text;
    }

    private const string MaintenanceFlag = " --maintenance";

    /// <summary>The command line the service starts, or null when it does not exist.</summary>
    public static string? CommandLineOf(string name)
    {
        using var manager = Manager();
        using var service = OpenServiceW(manager, name, ServiceAll);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            return error == ErrorServiceDoesNotExist ? null : throw new Win32Exception(error);
        }

        return BinaryPath(service);
    }

    /// <summary><paramref name="commandLine"/> with its program, the first token, replaced by
    /// <paramref name="executable"/>; the arguments stay as they are.</summary>
    public static string WithProgram(string commandLine, string executable)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var text = commandLine.TrimStart();
        int end;
        if (text.StartsWith('"'))
        {
            end = text.IndexOf('"', 1);
            end = end < 0 ? text.Length : end + 1;
        }
        else
        {
            end = text.IndexOf(' ', StringComparison.Ordinal);
            end = end < 0 ? text.Length : end;
        }

        return CommandLine([executable]) + text[end..];
    }

    private static string BinaryPath(ServiceHandle service)
    {
        if (QueryServiceConfigW(service, IntPtr.Zero, 0, out var needed) || Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            Check(QueryServiceConfigW(service, buffer, needed, out _));
            // QUERY_SERVICE_CONFIGW: three DWORDs, then lpBinaryPathName, aligned to a pointer.
            return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size == 8 ? 16 : 12)) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>The service's state (<c>stopped</c>, <c>running</c>, ...), or null when it does not exist.</summary>
    public static string? State(string name)
    {
        using var manager = Manager();
        using var service = OpenServiceW(manager, name, ServiceAll);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            return error == ErrorServiceDoesNotExist ? null : throw new Win32Exception(error);
        }

        return CurrentState(service) switch
        {
            1 => "stopped",
            2 => "start pending",
            3 => "stop pending",
            4 => "running",
            5 => "continue pending",
            6 => "pause pending",
            7 => "paused",
            var other => other.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    /// <summary>The command line of <paramref name="arguments"/>, each quoted as the C runtime and
    /// <c>CommandLineToArgvW</c> parse it, so a path with spaces or quotes reaches the host intact.</summary>
    public static string CommandLine(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return string.Join(' ', arguments.Select(Quote));
    }

    private static string Quote(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => c is ' ' or '\t' or '"'))
        {
            return argument;
        }

        var text = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }

            text.Append('\\', c == '"' ? (slashes * 2) + 1 : slashes);
            slashes = 0;
            text.Append(c);
        }

        return text.Append('\\', slashes * 2).Append('"').ToString();
    }

    private static void Configure(ServiceHandle service, string description)
    {
        var text = Marshal.StringToHGlobalUni(description);
        try
        {
            var info = new ServiceDescription { Description = text };
            Check(ChangeServiceConfig2W(service, ConfigDescription, ref info));
        }
        finally
        {
            Marshal.FreeHGlobal(text);
        }

        var sid = new ServiceSidInfo { SidType = ServiceSidTypeUnrestricted };
        Check(ChangeServiceConfig2W(service, ConfigServiceSidInfo, ref sid));

        // Restart after 60 s on the first three failures of a day; the failure count resets after a day.
        var actions = new ScAction[] { new() { Type = 1, Delay = 60_000 }, new() { Type = 1, Delay = 60_000 }, new() { Type = 1, Delay = 60_000 } };
        var handle = GCHandle.Alloc(actions, GCHandleType.Pinned);
        try
        {
            var failure = new ServiceFailureActions { ResetPeriod = 86_400, Count = actions.Length, Actions = handle.AddrOfPinnedObject() };
            Check(ChangeServiceConfig2W(service, ConfigFailureActions, ref failure));
        }
        finally
        {
            handle.Free();
        }

        // Also restart after a failure the host reports itself (a STOPPED with an exit code), not only a crash.
        var flag = new ServiceFailureActionsFlag { OnNonCrashFailures = 1 };
        Check(ChangeServiceConfig2W(service, ConfigFailureActionsFlag, ref flag));
    }

    private static void StopAndWait(ServiceHandle service, string name, TimeSpan timeout)
    {
        // The service's process, taken before the stop: the service control manager reports the service stopped as
        // soon as the host says so, while its process may still be closing its databases (SQLite removes its -wal
        // and -shm files on close). Whoever copies or replaces the data next waits for the process to end.
        using var process = ServiceProcess(service);
        var status = new byte[28];
        var until = DateTime.UtcNow + timeout;
        while (!ControlService(service, ControlStop, status) && Marshal.GetLastPInvokeError() is var error && error != ErrorServiceNotActive)
        {
            // A start or stop still pending cannot take the control yet.
            if (error != ErrorServiceCannotAcceptControl || DateTime.UtcNow > until)
            {
                throw new Win32Exception(error);
            }

            Thread.Sleep(250);
        }

        Wait(service, StateStopped, timeout, name);
        if (process is not null && !Exited(process, until > DateTime.UtcNow ? until - DateTime.UtcNow : TimeSpan.Zero))
        {
            throw new TimeoutException(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"the service '{name}' stopped but its process {process.Id} is still running after {timeout.TotalSeconds:0} s"));
        }
    }

    private static bool Exited(System.Diagnostics.Process process, TimeSpan timeout)
    {
        try
        {
            return process.WaitForExit(timeout);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            // A caller that cannot wait on the process (no SYNCHRONIZE right on it) keeps the service's own report.
            return true;
        }
    }

    /// <summary>The running process of the service, or null when it runs none (stopped) or the process already
    /// ended.</summary>
    private static System.Diagnostics.Process? ServiceProcess(ServiceHandle service)
    {
        // SERVICE_STATUS_PROCESS: dwProcessId at offset 28 (0 when the service runs no process).
        var status = new byte[36];
        Check(QueryServiceStatusEx(service, 0, status, status.Length, out _));
        var id = BitConverter.ToInt32(status, 28);
        if (id == 0)
        {
            return null;
        }

        try
        {
            return System.Diagnostics.Process.GetProcessById(id);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static void Wait(ServiceHandle service, int state, TimeSpan timeout, string name)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            var (current, win32, specific) = Status(service);
            if (current == state)
            {
                return;
            }

            if (current == StateStopped && state != StateStopped)
            {
                throw new InvalidOperationException(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"the service '{name}' stopped (Windows code {win32}, host exit code {specific}): see the log in its data folder"));
            }

            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"the service '{name}' is still in state {current} after {timeout.TotalSeconds:0} s"));
            }

            Thread.Sleep(250);
        }
    }

    private static (int State, int Win32ExitCode, int ServiceExitCode) Status(ServiceHandle service)
    {
        // SERVICE_STATUS_PROCESS: dwCurrentState at 4, dwWin32ExitCode at 12, dwServiceSpecificExitCode at 16.
        var status = new byte[36];
        Check(QueryServiceStatusEx(service, 0, status, status.Length, out _));
        return (BitConverter.ToInt32(status, 4), BitConverter.ToInt32(status, 12), BitConverter.ToInt32(status, 16));
    }

    private static int CurrentState(ServiceHandle service)
    {
        // SERVICE_STATUS_PROCESS: dwCurrentState at offset 4.
        var status = new byte[36];
        Check(QueryServiceStatusEx(service, 0, status, status.Length, out _));
        return BitConverter.ToInt32(status, 4);
    }

    private static ServiceHandle Manager()
    {
        var manager = OpenSCManagerW(null, null, ScManagerAll);
        if (manager.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            manager.Dispose();
            throw new Win32Exception(error);
        }

        return manager;
    }

    private static ServiceHandle Open(ServiceHandle manager, string name)
    {
        var service = OpenServiceW(manager, name, ServiceAll);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            service.Dispose();
            throw new Win32Exception(error);
        }

        return service;
    }

    private static void Check(bool ok)
    {
        if (!ok)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceDescription
    {
        public IntPtr Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceFailureActionsFlag
    {
        public int OnNonCrashFailures;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceSidInfo
    {
        public uint SidType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScAction
    {
        public int Type;
        public int Delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceFailureActions
    {
        public int ResetPeriod;
        public IntPtr RebootMessage;
        public IntPtr Command;
        public int Count;
        public IntPtr Actions;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ServiceHandle OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string service, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ServiceHandle CreateServiceW(ServiceHandle manager, string name, string displayName, uint access, uint type, uint start,
        uint errorControl, string binaryPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(ServiceHandle service, uint type, uint start, uint errorControl, string binaryPath,
        string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password, string? displayName);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(ServiceHandle service, IntPtr config, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2W(ServiceHandle service, int level, ref ServiceDescription info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2W(ServiceHandle service, int level, ref ServiceSidInfo info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2W(ServiceHandle service, int level, ref ServiceFailureActionsFlag info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2W(ServiceHandle service, int level, ref ServiceFailureActions info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(ServiceHandle service, int count, IntPtr arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(ServiceHandle service, int control, [Out] byte[] status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(ServiceHandle service);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, int level, [Out] byte[] buffer, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
}

/// <summary>The folders of an installation (ADR-012 rule 8, ADR-006 rules 5 and 7, DEC-115): owned by
/// Administrators, with a protected DACL of full control for SYSTEM and Administrators and modify for the service's
/// account, inherited by every file; the other local accounts, the slot accounts among them, get nothing but the
/// traverse the installer grants them where ADR-006 asks for it. A folder a user prepared in advance is taken over:
/// its tree gets the new owner and only inherited entries, and a reparse point anywhere in it is refused.</summary>
public static class InstallationFolders
{
    private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    private static SecurityIdentifier System => new(WellKnownSidType.LocalSystemSid, null);

    private static SecurityIdentifier Administrators => new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>Creates <paramref name="path"/> when missing, sets its owner and DACL for <paramref name="service"/>
    /// and checks the result.</summary>
    /// <exception cref="InvalidOperationException">The folder or something in it is a reparse point, or the DACL
    /// read back is not the one set.</exception>
    public static void Secure(string path, SecurityIdentifier service)
    {
        ArgumentNullException.ThrowIfNull(service);
        SecureFor(path, service);
    }

    /// <summary>Creates <paramref name="path"/> when missing and gives it to SYSTEM and Administrators only, as
    /// <see cref="Secure(string, SecurityIdentifier)"/> does for a service: the installer's journals and the copy of
    /// a data folder before an upgrade (ADR-014).</summary>
    public static void SecureForAdministrators(string path) => SecureFor(path, null);

    private static void SecureFor(string path, SecurityIdentifier? service)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Directory.CreateDirectory(path);
        RefuseReparsePoints(directory);
        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        if (service is not null)
        {
            security.AddAccessRule(new FileSystemAccessRule(service, FileSystemRights.Modify, Inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        directory.SetAccessControl(security);

        // What was there before: new owner, no entry of its own, everything from the folder.
        foreach (var entry in directory.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            if (entry is DirectoryInfo child)
            {
                var inherited = new DirectorySecurity();
                inherited.SetOwner(Administrators);
                inherited.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                child.SetAccessControl(inherited);
            }
            else if (entry is FileInfo file)
            {
                var inherited = new FileSecurity();
                inherited.SetOwner(Administrators);
                inherited.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                file.SetAccessControl(inherited);
            }
        }

        // ADR-006 rule 7 (F-6): read the result back.
        var (rules, isProtected) = Read(path);
        var owner = directory.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        var expected = new HashSet<string>(StringComparer.Ordinal) { System.Value, Administrators.Value };
        if (service is not null)
        {
            expected.Add(service.Value);
        }

        if (!isProtected || !Administrators.Equals(owner) || !rules.Select(r => r.Account.Value).ToHashSet(StringComparer.Ordinal).SetEquals(expected))
        {
            throw new InvalidOperationException($"the folder '{path}' does not carry the installation's permissions after they were set");
        }
    }

    /// <summary>Lets <paramref name="accounts"/> traverse <paramref name="path"/> and read its attributes, without
    /// listing it and without passing the right on (ADR-006 rule 5, F-5: the slots resolve the path of their own
    /// attempt folder).</summary>
    public static void GrantTraverse(string path, IReadOnlyCollection<SecurityIdentifier> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var directory = new DirectoryInfo(path);
        var security = directory.GetAccessControl();
        foreach (var account in accounts)
        {
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.Traverse | FileSystemRights.ReadAttributes, InheritanceFlags.None,
                PropagationFlags.None, AccessControlType.Allow));
        }

        directory.SetAccessControl(security);
    }

    /// <summary>An account other than SYSTEM, Administrators, TrustedInstaller or the creator owner that may write in
    /// <paramref name="folder"/> or a folder above it, or null: a host binary there could be replaced by that
    /// account and run as the service (DEC-115).</summary>
    public static string? WritableByOthers(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        // In the folder itself, any write; above it, what lets a folder of the chain be removed, renamed or re-permissioned
        // (creating a new folder in C:\, which every authenticated user may, replaces nothing).
        const FileSystemRights replace = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership;
        const FileSystemRights write = replace | FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes
            | FileSystemRights.WriteAttributes;
        var trusted = new HashSet<string>(StringComparer.Ordinal)
        {
            System.Value, Administrators.Value, "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464",
            new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null).Value,
        };
        var start = Path.GetFullPath(folder);
        for (var current = new DirectoryInfo(start); current is not null; current = current.Parent)
        {
            var rights = string.Equals(current.FullName, start, StringComparison.OrdinalIgnoreCase) ? write : replace;
            if (!current.Exists)
            {
                continue;
            }

            var security = current.GetAccessControl();
            foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
            {
                // An entry only for the children: the folders below are checked on their own.
                if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & rights) != 0
                    && !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) && !trusted.Contains(rule.IdentityReference.Value))
                {
                    return $"{rule.IdentityReference.Value} may write in {current.FullName}";
                }
            }
        }

        return null;
    }

    /// <summary>The accounts with an allow rule on <paramref name="path"/>, and whether the DACL is protected.</summary>
    public static (IReadOnlyList<(SecurityIdentifier Account, FileSystemRights Rights)> Rules, bool Protected) Read(string path)
    {
        var security = new DirectoryInfo(path).GetAccessControl();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow)
            .Select(r => ((SecurityIdentifier)r.IdentityReference, r.FileSystemRights)).ToList();
        return (rules, security.AreAccessRulesProtected);
    }

    private static void RefuseReparsePoints(DirectoryInfo directory)
    {
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidOperationException($"'{directory.FullName}' is a link or junction: the installation does not use it");
        }

        // Enumeration does not follow links, so a junction below is seen and refused, not walked.
        foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidOperationException($"'{entry.FullName}' is a link or junction: the installation does not use it");
            }
        }
    }
}

/// <summary>The inbound rules of an installation (DEC-115): TCP on the given ports, for the host's executable
/// only, in every profile. Needs an administrator.</summary>
public static class InboundFirewall
{
    private const string Grouping = "AutomatRPA";
    private const int Inbound = 1;
    private const int Allow = 1;
    private const int Tcp = 6;
    private const int AllProfiles = 0x7FFFFFFF;

    /// <summary>Creates the rule <paramref name="ruleName"/>, or updates it in place.</summary>
    public static void Apply(string ruleName, string description, string program, IReadOnlyCollection<int> ports)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleName);
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        ArgumentNullException.ThrowIfNull(ports);
        if (ports.Count == 0 || ports.Any(p => p is < 1 or > 65535))
        {
            throw new ArgumentException("the rule needs TCP ports between 1 and 65535", nameof(ports));
        }

        dynamic policy = Create("HNetCfg.FwPolicy2");
        dynamic? rule = Find(policy, ruleName);
        var added = rule is null;
        rule ??= Create("HNetCfg.FWRule");
        rule.Name = ruleName;
        rule.Grouping = Grouping;
        rule.Description = description;
        rule.Direction = Inbound;
        rule.Action = Allow;
        rule.Protocol = Tcp;
        rule.LocalPorts = string.Join(',', ports.Order());
        rule.ApplicationName = Path.GetFullPath(program);
        rule.Profiles = AllProfiles;
        rule.Enabled = true;
        if (added)
        {
            policy.Rules.Add(rule);
        }
    }

    /// <summary>Removes the rule; nothing happens when it does not exist.</summary>
    public static void Remove(string ruleName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleName);
        dynamic policy = Create("HNetCfg.FwPolicy2");
        while (Find(policy, ruleName) is not null)
        {
            policy.Rules.Remove(ruleName);
        }
    }

    /// <summary>The rule's local ports, or null when it does not exist.</summary>
    public static string? Ports(string ruleName)
    {
        dynamic policy = Create("HNetCfg.FwPolicy2");
        dynamic? rule = Find(policy, ruleName);
        return rule is null ? null : (string)rule.LocalPorts;
    }

    private static dynamic Create(string progId) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)!;

    private static dynamic? Find(dynamic policy, string ruleName)
    {
        try
        {
            return policy.Rules.Item(ruleName);
        }
        catch (Exception e) when (e is COMException or FileNotFoundException)
        {
            return null;
        }
    }
}
