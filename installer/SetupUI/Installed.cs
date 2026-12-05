namespace AutomatRpa.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Runtime.InteropServices;
    using Microsoft.Win32;

    /// <summary>An AutomatRPA service already on this computer, read from its registration: an earlier version,
    /// installed by a package or by hand (the ZIP files of 1.0 and the CLI's install commands). Its settings are kept.</summary>
    internal sealed class InstalledService
    {
        private InstalledService(string program, IReadOnlyList<string> arguments)
        {
            this.Program = program;
            this.Arguments = arguments;
        }

        /// <summary>The service's binary.</summary>
        public string Program { get; }

        /// <summary>The service's arguments.</summary>
        public IReadOnlyList<string> Arguments { get; }

        /// <summary>The binary's product version, or null.</summary>
        public string? Version
        {
            get
            {
                try
                {
                    var info = FileVersionInfo.GetVersionInfo(this.Program);
                    var version = info.ProductVersion ?? info.FileVersion;
                    return version?.Split('+')[0];
                }
                catch (FileNotFoundException)
                {
                    return null;
                }
            }
        }

        /// <summary>The service <paramref name="name"/>, or null when it does not exist.</summary>
        public static InstalledService? Read(string name)
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name))
            {
                if (!(key?.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string line) || line.Length == 0)
                {
                    return null;
                }

                var parts = Split(Environment.ExpandEnvironmentVariables(line));
                return parts.Count == 0 ? null : new InstalledService(parts[0], parts.GetRange(1, parts.Count - 1));
            }
        }

        /// <summary>The value after the first <paramref name="option"/>, or null.</summary>
        public string? Value(string option)
        {
            for (var i = 0; i + 1 < this.Arguments.Count; i++)
            {
                if (this.Arguments[i] == option)
                {
                    return this.Arguments[i + 1];
                }
            }

            return null;
        }

        /// <summary>How many times <paramref name="option"/> appears.</summary>
        public int Count(string option)
        {
            var count = 0;
            foreach (var argument in this.Arguments)
            {
                count += argument == option ? 1 : 0;
            }

            return count;
        }

        /// <summary>The port of an endpoint option (address:port), or null.</summary>
        public string? Port(string option)
        {
            var endpoint = this.Value(option);
            var colon = endpoint?.LastIndexOf(':') ?? -1;
            return colon > 0 && int.TryParse(endpoint!.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port.ToString(CultureInfo.InvariantCulture) : null;
        }

        private static List<string> Split(string commandLine)
        {
            var result = new List<string>();
            var argv = CommandLineToArgvW(commandLine, out var count);
            if (argv == IntPtr.Zero)
            {
                return result;
            }

            try
            {
                for (var i = 0; i < count; i++)
                {
                    result.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? string.Empty);
                }
            }
            finally
            {
                LocalFree(argv);
            }

            return result;
        }

        [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
