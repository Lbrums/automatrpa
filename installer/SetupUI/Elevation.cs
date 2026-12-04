namespace AutomatRpa.Setup
{
    using System;
    using System.ComponentModel;
    using System.Diagnostics;
    using System.Security.Principal;
    using WixToolset.BootstrapperApplicationApi;

    /// <summary>The setup's own elevation (ADR-014): the interface asks once, at the start, so the CLI it runs after
    /// the packages talks to the local administration channels, which accept only an elevated administrator (ADR-013).
    /// The CLI's secrets then go on its standard input, which a process started elevated by another one cannot have.</summary>
    internal static class Elevation
    {
        /// <summary>Whether this process runs with an elevated administrator's token.</summary>
        public static bool IsElevated()
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        /// <summary>Starts the setup program again, elevated, with the same command line; false when the user said
        /// no.</summary>
        public static bool Relaunch(string bundle, string commandLine, IEngine engine)
        {
            try
            {
                using (Process.Start(new ProcessStartInfo(bundle, commandLine ?? string.Empty) { UseShellExecute = true, Verb = "runas" }))
                {
                    return true;
                }
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223)
            {
                engine.Log(LogLevel.Standard, "the user did not allow the setup to run as an administrator");
                return false;
            }
        }
    }
}
