namespace AutomatRpa.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.NetworkInformation;
    using System.Net.Sockets;
    using System.Runtime.InteropServices;
    using Microsoft.Win32;

    /// <summary>How a check ended.</summary>
    public enum CheckStatus
    {
        /// <summary>Fine.</summary>
        Ok,

        /// <summary>The installation can go on; the user should know.</summary>
        Warning,

        /// <summary>The installation cannot go on until it is fixed.</summary>
        Error,

        /// <summary>A step running (the steps after the packages).</summary>
        Running,
    }

    /// <summary>A line of the checks, or of the steps after the packages.</summary>
    public sealed class CheckResult : Observable
    {
        private CheckStatus status;
        private string text;

        /// <summary>A line.</summary>
        public CheckResult(CheckStatus status, string text)
        {
            this.status = status;
            this.text = text;
        }

        /// <summary>How it ended.</summary>
        public CheckStatus Status { get => this.status; set => this.Set(ref this.status, value); }

        /// <summary>What it says.</summary>
        public string Text { get => this.text; set => this.Set(ref this.text, value); }

        /// <summary>A failed line.</summary>
        public static CheckResult Error(string text) => new CheckResult(CheckStatus.Error, text);
    }

    /// <summary>What the checks look at.</summary>
    public sealed class CheckSettings
    {
        /// <summary>Whether the server is installed.</summary>
        public bool Server { get; set; }

        /// <summary>Whether the runtime is installed.</summary>
        public bool Runtime { get; set; }

        /// <summary>The program folder.</summary>
        public string InstallFolder { get; set; } = string.Empty;

        /// <summary>The server's data folder.</summary>
        public string DataFolder { get; set; } = string.Empty;

        /// <summary>The web console's port.</summary>
        public int ApiPort { get; set; }

        /// <summary>The runtimes' port.</summary>
        public int AgentPort { get; set; }

        /// <summary>Whether the core service exists.</summary>
        public bool CoreInstalled { get; set; }

        /// <summary>Whether the agent service exists.</summary>
        public bool AgentInstalled { get; set; }

        /// <summary>The version an upgrade replaces.</summary>
        public string? PreviousVersion { get; set; }

        /// <summary>The server a runtime-only installation enrolls with.</summary>
        public string? CoreUrl { get; set; }

        /// <summary>An interpreter of the computer instead of the private one.</summary>
        public string? PythonExe { get; set; }
    }

    /// <summary>The checks of the computer before the installation (ADR-014): read-only, and the packages check the
    /// blocking ones again (launch conditions), so a quiet installation stops the same way.</summary>
    public static class SystemChecks
    {
        /// <summary>The first build of Windows Server 2019 (DEC-45).</summary>
        public const int MinimumBuild = 17763;

        private const long ProgramBytes = 1L << 30;
        private const long DataBytes = 2L << 30;

        /// <summary>Runs every check.</summary>
        public static List<CheckResult> Run(CheckSettings settings)
        {
            var t = Texts.Current;
            var results = new List<CheckResult>();
            results.Add(OperatingSystemCheck(t));
            results.Add(Environment.Is64BitOperatingSystem ? new CheckResult(CheckStatus.Ok, "64-bit") : CheckResult.Error(t["Chk64"]));
            results.Add(Elevation.IsElevated() ? new CheckResult(CheckStatus.Ok, t["ChkAdmin"]) : CheckResult.Error(t["ChkNoAdmin"]));
            results.AddRange(DiskChecks(t, settings));
            if (settings.Server && !settings.CoreInstalled)
            {
                results.Add(PortCheck(t, settings.ApiPort));
                results.Add(PortCheck(t, settings.AgentPort));
            }
            else if (settings.Server)
            {
                results.Add(new CheckResult(CheckStatus.Ok, t.Format("ChkPortOurs", settings.ApiPort)));
            }

            var dotnet = AspNetVersion();
            results.Add(dotnet != null ? new CheckResult(CheckStatus.Ok, t.Format("ChkDotnet", dotnet)) : new CheckResult(CheckStatus.Ok, t["ChkDotnetMissing"]));
            results.Add(RebootPending() ? new CheckResult(CheckStatus.Warning, t["ChkReboot"]) : new CheckResult(CheckStatus.Ok, t["ChkNoReboot"]));
            if (settings.Runtime && !settings.AgentInstalled && IsDomainController())
            {
                results.Add(CheckResult.Error(t["ChkDc"]));
            }

            if (settings.Runtime && settings.PythonExe != null)
            {
                results.Add(File.Exists(settings.PythonExe) ? new CheckResult(CheckStatus.Ok, t.Format("ChkPython", settings.PythonExe))
                    : CheckResult.Error(t.Format("ChkPythonMissing", settings.PythonExe)));
            }

            if (settings.CoreUrl != null)
            {
                results.Add(Reachable(settings.CoreUrl) ? new CheckResult(CheckStatus.Ok, t.Format("ChkCoreReachable", settings.CoreUrl))
                    : new CheckResult(CheckStatus.Warning, t.Format("ChkCoreUnreachable", settings.CoreUrl)));
            }

            if (settings.PreviousVersion != null)
            {
                results.Add(new CheckResult(CheckStatus.Ok, t.Format("ChkUpgrade", settings.PreviousVersion)));
            }

            return results;
        }

        /// <summary>Whether this Windows is Server Core, which has no WPF.</summary>
        public static bool IsServerCore()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                return string.Equals(key?.GetValue("InstallationType") as string, "Server Core", StringComparison.OrdinalIgnoreCase);
            }
        }

        private static CheckResult OperatingSystemCheck(Texts t)
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                var name = key?.GetValue("ProductName") as string ?? "Windows";
                int.TryParse(key?.GetValue("CurrentBuildNumber") as string, out var build);
                if (build < MinimumBuild)
                {
                    return CheckResult.Error(t.Format("ChkOsOld", build));
                }

                if (string.Equals(key?.GetValue("InstallationType") as string, "Client", StringComparison.OrdinalIgnoreCase))
                {
                    return new CheckResult(CheckStatus.Warning, t.Format("ChkOsClient", name));
                }

                return new CheckResult(CheckStatus.Ok, t.Format("ChkOs", name, build));
            }
        }

        private static IEnumerable<CheckResult> DiskChecks(Texts t, CheckSettings settings)
        {
            var needs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            void Add(string folder, long bytes)
            {
                var root = Path.GetPathRoot(folder);
                if (!string.IsNullOrEmpty(root))
                {
                    needs[root] = (needs.TryGetValue(root, out var before) ? before : 0) + bytes;
                }
            }

            Add(settings.InstallFolder, ProgramBytes);
            if (settings.Server)
            {
                // An upgrade copies the data first: it needs its size again.
                Add(settings.DataFolder, DataBytes + (settings.CoreInstalled ? FolderSize(settings.DataFolder) : 0));
            }

            foreach (var need in needs)
            {
                long free;
                try
                {
                    free = new DriveInfo(need.Key).AvailableFreeSpace;
                }
                catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException)
                {
                    free = 0;
                }

                yield return free >= need.Value ? new CheckResult(CheckStatus.Ok, t.Format("ChkDisk", Texts.Size(free), need.Key))
                    : CheckResult.Error(t.Format("ChkDiskLow", Texts.Size(free), need.Key, Texts.Size(need.Value)));
            }
        }

        private static long FolderSize(string folder)
        {
            try
            {
                return Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return 0;
            }
        }

        private static CheckResult PortCheck(Texts t, int port)
        {
            var listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);
            if (!listening)
            {
                return new CheckResult(CheckStatus.Ok, t.Format("ChkPortFree", port));
            }

            return CheckResult.Error(t.Format("ChkPortBusy", port, PortOwner(port) ?? "?"));
        }

        /// <summary>The installed .NET 10 and ASP.NET Core 10 runtime, or null.</summary>
        public static string? InstalledDotnet() => AspNetVersion();

        private static string? AspNetVersion()
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared");
            var aspnet = Path.Combine(root, "Microsoft.AspNetCore.App");
            var core = Path.Combine(root, "Microsoft.NETCore.App");
            if (!Directory.Exists(aspnet) || !Directory.Exists(core))
            {
                return null;
            }

            var versions = Directory.GetDirectories(aspnet, "10.*").Select(Path.GetFileName).ToList();
            var both = versions.Where(v => Directory.Exists(Path.Combine(core, v!))).OrderBy(v => v, StringComparer.Ordinal).ToList();
            return both.Count > 0 ? both[both.Count - 1] : null;
        }

        private static bool RebootPending()
        {
            using (var cbs = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"))
            using (var wu = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
            using (var session = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
            {
                return cbs != null || wu != null || (session?.GetValue("PendingFileRenameOperations") is string[] renames && renames.Length > 0);
            }
        }

        private static bool IsDomainController()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ProductOptions"))
            {
                return string.Equals(key?.GetValue("ProductType") as string, "LanmanNt", StringComparison.OrdinalIgnoreCase);
            }
        }

        private static bool Reachable(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }

            try
            {
                using (var client = new TcpClient())
                {
                    var connect = client.ConnectAsync(uri.Host, uri.Port);
                    return connect.Wait(TimeSpan.FromSeconds(5)) && client.Connected;
                }
            }
            catch (Exception e) when (e is SocketException || e is AggregateException)
            {
                return false;
            }
        }

        // The process listening on a port, from the TCP table (no admin rights needed for the PID).
        private static string? PortOwner(int port)
        {
            var size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
            var table = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(table, ref size, false, 2, 5, 0) != 0)
                {
                    return null;
                }

                var count = Marshal.ReadInt32(table);
                for (var i = 0; i < count; i++)
                {
                    // MIB_TCPROW_OWNER_PID: state, local address, local port, remote address, remote port, pid.
                    var row = table + 4 + (i * 24);
                    var raw = Marshal.ReadInt32(row + 8);
                    var rowPort = ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
                    if (rowPort == port)
                    {
                        var pid = Marshal.ReadInt32(row + 20);
                        try
                        {
                            using (var process = Process.GetProcessById(pid))
                            {
                                return process.ProcessName + " (" + pid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";
                            }
                        }
                        catch (ArgumentException)
                        {
                            return pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        }
                    }
                }

                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(table);
            }
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, uint reserved);
    }
}
