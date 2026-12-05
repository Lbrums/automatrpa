namespace AutomatRpa.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using WixToolset.BootstrapperApplicationApi;

    /// <summary>The steps after the packages (ADR-014): the initial setup of a new server and the enrollment of a new
    /// runtime, with the automatrpa command line the packages installed. The setup runs elevated, so the CLI reaches
    /// the local administration channels (ADR-013); the secrets go on its standard input only (RF-011), never in its
    /// arguments, and only the arguments are logged.</summary>
    internal sealed class Configurator
    {
        private static readonly TimeSpan HealthTimeout = TimeSpan.FromMinutes(3);
        private readonly SetupModel model;
        private readonly IEngine engine;
        private readonly string cli;

        public Configurator(SetupModel model, IEngine engine)
        {
            this.model = model;
            this.engine = engine;
            this.cli = Path.Combine(model.InstallFolder, model.Version, "cli", "automatrpa.exe");
        }

        /// <summary>The runtime's enrollment, as the CLI reported it, or null.</summary>
        public string? EnrolledAs { get; private set; }

        /// <summary>Runs the steps; the failure's text, or null when every step worked.</summary>
        public string? Run()
        {
            var t = Texts.Current;
            if (this.model.HasServer)
            {
                if (this.Step(t["PostWaitCore"], () => this.WaitFor(new[] { "admin", "status" })) is { } failure)
                {
                    return failure;
                }
            }

            if (this.model.SetsUpServer && this.Step(t["PostSetup"], this.SetUp) is { } setup)
            {
                return setup;
            }

            if (!this.model.EnrollsRuntime)
            {
                return null;
            }

            if (this.Step(t["PostWaitRuntime"], () => this.WaitFor(new[] { "slot", "status" })) is { } agent)
            {
                return agent;
            }

            System.Security.SecureString code;
            string core;
            if (this.model.IsRuntimeOnly)
            {
                code = Secrets.From(this.model.EnrollmentCode);
                core = this.model.CoreUrl;
            }
            else
            {
                string? token = null;
                if (this.Step(t["PostCode"], () => this.Cli(new[] { "agent", "enrollment-code", "--environment", this.model.EnvironmentName }, logError: true, null, out token)) is { } failure)
                {
                    return failure;
                }

                code = Secrets.From(token!.Trim());
                core = "https://localhost:" + this.model.AgentPort;
            }

            using (code)
            {
                string? enrolled = null;
                var result = this.Step(t["PostEnroll"], () => this.Cli(new[] { "agent", "enroll", "--core", core, "--name", this.model.AgentName }, logError: true, input => Secrets.WriteLine(input, code), out enrolled));
                var text = enrolled?.Trim() ?? string.Empty;
                this.EnrolledAs = text.StartsWith("enrolled as ", StringComparison.Ordinal) ? text.Substring("enrolled as ".Length) : text;
                return result;
            }
        }

        private string? SetUp()
        {
            var m = this.model;
            var args = new List<string> { "setup", "--name", m.InstallationName, "--mode", m.InstallationMode, "--admin", m.AdminUser };
            if (m.SelfSigned)
            {
                args.Add("--tls-self-signed");
                args.Add(string.Join(",", m.TlsNames.Split(',').Select(n => n.Trim()).Where(n => n.Length > 0)));
            }
            else
            {
                args.Add("--tls-pfx");
                args.Add(m.PfxFile);
            }

            args.Add("--recovery-key-out");
            args.Add(m.RecoveryFile);
            return this.Cli(args, logError: false, input =>
            {
                // One secret per line, in the order the CLI reads them.
                Secrets.WriteLine(input, m.AdminPassword);
                Secrets.WriteLine(input, m.RecoveryPassphrase);
                if (!m.SelfSigned)
                {
                    Secrets.WriteLine(input, m.PfxPassword);
                }
            }, out _);
        }

        // The administration channel answers once the service started; the packages waited already, so this is short.
        private string? WaitFor(string[] args)
        {
            var deadline = DateTime.UtcNow + HealthTimeout;
            string? failure;
            do
            {
                failure = this.Cli(args, logError: true, null, out _);
                if (failure == null)
                {
                    return null;
                }

                Thread.Sleep(TimeSpan.FromSeconds(3));
            }
            while (DateTime.UtcNow < deadline);
            return failure;
        }

        private string? Step(string title, Func<string?> action)
        {
            var line = new CheckResult(CheckStatus.Running, title);
            this.model.Post(() => this.model.PostSteps.Add(line));
            this.model.Detail = title;
            this.engine.Log(LogLevel.Standard, "AutomatRPA setup: " + title);
            string? failure;
            try
            {
                failure = action();
            }
            catch (Exception e) when (e is IOException || e is InvalidOperationException || e is System.ComponentModel.Win32Exception)
            {
                failure = e.Message;
            }

            this.model.Post(() => line.Status = failure == null ? CheckStatus.Ok : CheckStatus.Error);
            return failure;
        }

        // Runs the CLI; null when it exits 0, else its error output. The standard output is returned, never logged
        // (the enrollment code is on it). The initial setup's error output is not logged either: when it cannot write
        // the recovery file, the CLI prints the (passphrase-protected) recovery key there, and the user must see it.
        private string? Cli(IList<string> args, bool logError, Action<StreamWriter>? input, out string? output)
        {
            var info = new ProcessStartInfo(this.cli, string.Join(" ", args.Select(Quote)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(this.cli),
            };
            info.EnvironmentVariables["DOTNET_CLI_UI_LANGUAGE"] = Texts.Current.IsPortuguese ? "pt-BR" : "en";
            this.engine.Log(LogLevel.Standard, "AutomatRPA setup: automatrpa " + string.Join(" ", args.Select(Quote)));
            using (var process = Process.Start(info)!)
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using (var writer = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)))
                {
                    input?.Invoke(writer);
                }

                process.WaitForExit();
                output = stdout.Result;
                var error = stderr.Result.Trim();
                this.engine.Log(LogLevel.Standard, "AutomatRPA setup: exit " + process.ExitCode + (logError && error.Length > 0 ? ": " + error : string.Empty));
                if (!logError && error.Contains("the recovery key follows"))
                {
                    return error;
                }

                return process.ExitCode == 0 ? null : (error.Length > 0 ? error : "exit code " + process.ExitCode);
            }
        }

        // The rules of CommandLineToArgvW: backslashes before a quote double, and so do the trailing ones.
        private static string Quote(string value)
        {
            if (value.Length > 0 && value.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
            {
                return value;
            }

            var result = new StringBuilder("\"");
            var slashes = 0;
            foreach (var c in value)
            {
                if (c == '\\')
                {
                    slashes++;
                    continue;
                }

                result.Append('\\', c == '"' ? (slashes * 2) + 1 : slashes);
                slashes = 0;
                result.Append(c);
            }

            return result.Append('\\', slashes * 2).Append('"').ToString();
        }
    }
}
