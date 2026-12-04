namespace AutomatRpa.Setup
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Security;
    using System.Threading;
    using System.Threading.Tasks;
    using WixToolset.BootstrapperApplicationApi;

    /// <summary>The wizard's pages, in order.</summary>
    public enum Page
    {
        /// <summary>Starting: the engine detects what is installed.</summary>
        Loading,

        /// <summary>Welcome, with the version and what an upgrade keeps.</summary>
        Welcome,

        /// <summary>The license.</summary>
        License,

        /// <summary>Standalone, Server or Runtime.</summary>
        Mode,

        /// <summary>The components of the mode.</summary>
        Components,

        /// <summary>The folders.</summary>
        Location,

        /// <summary>Ports, initial setup and enrollment.</summary>
        Configuration,

        /// <summary>The checks of the computer.</summary>
        Checks,

        /// <summary>What will be done.</summary>
        Summary,

        /// <summary>The packages and the configuration running.</summary>
        Progress,

        /// <summary>The result.</summary>
        Finish,

        /// <summary>Repair or uninstall an installed bundle.</summary>
        Maintenance,
    }

    /// <summary>What the setup knows and does (ADR-014): the settings of the wizard, what is installed, the plan, the
    /// progress and the result. The interface binds to it; an unattended run uses the engine's variables directly.</summary>
    public sealed class SetupModel : Observable
    {
        /// <summary>The default data folder of the core, as the CLI's.</summary>
        public static readonly string DefaultData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutomatRpa", "core");

        /// <summary>The default state folder of the agent, as the CLI's.</summary>
        public static readonly string DefaultState = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutomatRpa", "agent");

        private readonly SetupApplication application;
        private SynchronizationContext? context;
        private Page page = Page.Loading;
        private string mode = "Standalone";
        private bool licenseAccepted;
        private string installFolder = string.Empty;
        private string dataDir = string.Empty;
        private string stateDir = string.Empty;
        private string apiPort = "8443";
        private string agentPort = "7443";
        private string slots = "2";
        private bool privatePython = true;
        private string pythonExe = string.Empty;
        private bool configureNow = true;
        private string installationName = Environment.MachineName.ToLowerInvariant();
        private string installationMode = "production";
        private string adminUser = "admin";
        private string recoveryFile = string.Empty;
        private bool selfSigned = true;
        private string tlsNames = string.Empty;
        private string pfxFile = string.Empty;
        private string coreUrl = "https://";
        private string enrollmentCode = string.Empty;
        private string agentName = Environment.MachineName.ToLowerInvariant();
        private string environmentName = "production";
        private int progress;
        private string detail = string.Empty;
        private string? validation;
        private bool busy;
        private string finishTitle = string.Empty;
        private string finishBody = string.Empty;
        private bool succeeded;
        private bool restartRequired;
        private string? relatedVersion;

        internal SetupModel(SetupApplication application)
        {
            this.application = application;
            var engine = application.Engine;
            this.Version = engine.GetVariableVersion("WixBundleVersion");
            this.mode = Normalize(engine.GetVariableString("Mode"));
            this.installFolder = engine.FormatString(engine.GetVariableString("InstallFolder")).TrimEnd('\\');
            this.dataDir = engine.GetVariableString("DataDir");
            this.stateDir = engine.GetVariableString("StateDir");
            this.apiPort = engine.GetVariableString("ApiPort");
            this.agentPort = engine.GetVariableString("AgentPort");
            this.slots = engine.GetVariableString("Slots");
            this.pythonExe = engine.GetVariableString("PythonExe");
            this.privatePython = this.pythonExe.Length == 0;
            this.recoveryFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "automatrpa-recovery.key");
            this.tlsNames = DefaultNames();
            this.Core = InstalledService.Read("AutomatRpaCore");
            this.Agent = InstalledService.Read("AutomatRpaAgent");
            this.TakeInstalledSettings();
        }

        /// <summary>Test only: the folder the interface saves a picture of each page to, installing nothing.</summary>
        internal string ScreenshotDir => this.application.Engine.GetVariableString("ScreenshotDir");

        /// <summary>The texts, for the bindings.</summary>
        public Texts T => Texts.Current;

        /// <summary>This setup's version.</summary>
        public string Version { get; }

        /// <summary>The core service installed before, or null.</summary>
        internal InstalledService? Core { get; }

        /// <summary>The agent service installed before, or null.</summary>
        internal InstalledService? Agent { get; }

        /// <summary>The window the engine shows its prompts over.</summary>
        internal IntPtr WindowHandle { get; set; }

        /// <summary>The action the engine applies.</summary>
        internal LaunchAction PlannedAction { get; set; } = LaunchAction.Install;

        /// <summary>Whether the user asked to stop the installation.</summary>
        internal bool CancelRequested { get; set; }

        /// <summary>The last error of a package.</summary>
        internal string? LastError { get; set; }

        /// <summary>The code of the last error of a package.</summary>
        internal int LastErrorCode { get; set; }

        /// <summary>Whether this bundle is installed (the setup started from Programs and Features).</summary>
        public bool BundleInstalled { get; private set; }

        /// <summary>Whether a newer AutomatRPA setup is installed.</summary>
        public bool NewerInstalled { get; private set; }

        /// <summary>Whether this setup replaces an installed AutomatRPA (a package, an older setup or a manual
        /// installation).</summary>
        public bool IsUpgrade => this.relatedVersion != null || this.Core != null || this.Agent != null;

        /// <summary>The version this setup replaces, when known.</summary>
        public string? PreviousVersion => this.relatedVersion ?? this.Core?.Version ?? this.Agent?.Version;

        /// <summary>The steps of the wizard as they show on its left.</summary>
        public ObservableCollection<Step> Steps { get; } = new ObservableCollection<Step>();

        /// <summary>The page on show.</summary>
        public Page Page
        {
            get => this.page;
            set
            {
                if (this.Set(ref this.page, value))
                {
                    this.Validation = null;
                    this.UpdateSteps();
                    this.Raise(null);
                }
            }
        }

        /// <summary>Standalone, Server or Runtime.</summary>
        public string Mode
        {
            get => this.mode;
            set
            {
                if (this.Set(ref this.mode, Normalize(value)))
                {
                    this.Raise(nameof(this.HasServer));
                    this.Raise(nameof(this.HasRuntime));
                    this.Raise(nameof(this.IsStandalone));
                    this.Raise(nameof(this.IsRuntimeOnly));
                    this.Raise(null);
                    this.UpdateSteps();
                }
            }
        }

        /// <summary>Whether the server is installed.</summary>
        public bool HasServer => this.mode != "Runtime";

        /// <summary>Whether the runtime is installed.</summary>
        public bool HasRuntime => this.mode != "Server";

        /// <summary>Whether both are installed.</summary>
        public bool IsStandalone => this.mode == "Standalone";

        /// <summary>Whether only the runtime is installed.</summary>
        public bool IsRuntimeOnly => this.mode == "Runtime";

        /// <summary>Whether the user accepted the license.</summary>
        public bool LicenseAccepted { get => this.licenseAccepted; set => this.Set(ref this.licenseAccepted, value); }

        /// <summary>The license text (Apache-2.0).</summary>
        public string LicenseText => ReadPayload("LICENSE.txt");

        /// <summary>The program folder.</summary>
        public string InstallFolder { get => this.installFolder; set => this.Set(ref this.installFolder, value.Trim()); }

        /// <summary>The core's data folder; empty is the default.</summary>
        public string DataDir { get => this.dataDir; set => this.Set(ref this.dataDir, value.Trim()); }

        /// <summary>The agent's state folder; empty is the default.</summary>
        public string StateDir { get => this.stateDir; set => this.Set(ref this.stateDir, value.Trim()); }

        /// <summary>The port of the web console and API.</summary>
        public string ApiPort { get => this.apiPort; set => this.Set(ref this.apiPort, value.Trim()); }

        /// <summary>The port of the runtimes.</summary>
        public string AgentPort { get => this.agentPort; set => this.Set(ref this.agentPort, value.Trim()); }

        /// <summary>The slots of the runtime.</summary>
        public string Slots { get => this.slots; set => this.Set(ref this.slots, value.Trim()); }

        /// <summary>Whether the runtime takes the private Python.</summary>
        public bool PrivatePython { get => this.privatePython; set => this.Set(ref this.privatePython, value); }

        /// <summary>An interpreter of the server instead of the private one.</summary>
        public string PythonExe { get => this.pythonExe; set => this.Set(ref this.pythonExe, value.Trim()); }

        /// <summary>Whether the wizard runs the initial setup and the enrollment after the packages.</summary>
        public bool ConfigureNow
        {
            get => this.configureNow;
            set
            {
                if (this.Set(ref this.configureNow, value))
                {
                    this.Raise(null);
                }
            }
        }

        /// <summary>The opposite of <see cref="ConfigureNow"/>, for the check box.</summary>
        public bool ConfigureLater { get => !this.configureNow; set => this.ConfigureNow = !value; }

        /// <summary>Whether a new core service is installed (its ports are chosen here).</summary>
        public bool NewServer => this.HasServer && this.Core == null;

        /// <summary>Whether a new agent service is installed (its slots are chosen here).</summary>
        public bool NewRuntime => this.HasRuntime && this.Agent == null;

        /// <summary>Whether the local runtime of a standalone installation is enrolled.</summary>
        public bool EnrollsLocal => this.EnrollsRuntime && !this.IsRuntimeOnly;

        /// <summary>Whether a runtime-only installation is enrolled with a remote server.</summary>
        public bool EnrollsRemote => this.EnrollsRuntime && this.IsRuntimeOnly;

        /// <summary>Whether a service is new, so its configuration can wait.</summary>
        public bool HasNewService => this.NewServer || this.NewRuntime;

        /// <summary>Whether the local runtime of a mixed installation picks its environment.</summary>
        public bool ChoosesEnvironment => this.EnrollsLocal && this.IsMixed;

        /// <summary>The hint under the data folder.</summary>
        public string DataHint => this.T.Format("DataFolderHint", DefaultData);

        /// <summary>The hint under the state folder.</summary>
        public string StateHint => this.T.Format("StateFolderHint", DefaultState);

        /// <summary>The title of the maintenance page.</summary>
        public string MaintenanceTitle => this.T.Format("MaintTitle", this.Version);

        /// <summary>The text of the button that closes the window.</summary>
        public string CloseText => this.T[this.page == Page.Finish ? "Close" : "Cancel"];

        /// <summary>Every text again, after the language changed.</summary>
        internal void Refresh()
        {
            this.UpdateSteps();
            this.Raise(null);
        }

        /// <summary>Whether a configured installation is already there (its settings are kept).</summary>
        public bool HasInstalled => this.Core != null || this.Agent != null;

        /// <summary>The components the setup knows, the later ones included (components.json).</summary>
        public IReadOnlyList<ComponentInfo> FutureComponents { get; } = ComponentInfo.Load(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "components.json"));

        /// <summary>The installed .NET 10 runtime, or null.</summary>
        public string? DotnetVersion { get; } = SystemChecks.InstalledDotnet();

        /// <summary>The line of the .NET runtime on the components page.</summary>
        public string DotnetText => this.DotnetVersion != null ? this.T.Format("CompDotnetPresent", this.DotnetVersion) : this.T["CompDotnetMissing"];

        /// <summary>The installation guide in the language of the setup.</summary>
        public string GuideUrl => this.T.IsPortuguese ? "https://automatrpa.org/docs/guides/installer/" : "https://automatrpa.org/en/docs/guides/installer/";

        /// <summary>Whether the initial setup of the server is part of this run.</summary>
        public bool SetsUpServer => this.HasServer && this.Core == null && this.configureNow;

        /// <summary>Whether the enrollment of a runtime is part of this run.</summary>
        public bool EnrollsRuntime => this.HasRuntime && this.Agent == null && this.configureNow && (this.Core == null || this.IsRuntimeOnly);

        /// <summary>The installation's name.</summary>
        public string InstallationName { get => this.installationName; set => this.Set(ref this.installationName, value.Trim()); }

        /// <summary>production, development or mixed.</summary>
        public string InstallationMode
        {
            get => this.installationMode;
            set
            {
                if (this.Set(ref this.installationMode, value))
                {
                    this.EnvironmentName = value == "development" ? "development" : "production";
                    this.Raise(nameof(this.IsMixed));
                    this.Raise(nameof(this.ChoosesEnvironment));
                }
            }
        }

        /// <summary>Whether the local runtime can join either environment.</summary>
        public bool IsMixed => this.installationMode == "mixed";

        /// <summary>The first administrator's user name.</summary>
        public string AdminUser { get => this.adminUser; set => this.Set(ref this.adminUser, value.Trim()); }

        /// <summary>The first administrator's password.</summary>
        public SecureString AdminPassword { get; set; } = new SecureString();

        /// <summary>Its confirmation.</summary>
        public SecureString AdminPasswordConfirm { get; set; } = new SecureString();

        /// <summary>The recovery passphrase of the vault.</summary>
        public SecureString RecoveryPassphrase { get; set; } = new SecureString();

        /// <summary>Its confirmation.</summary>
        public SecureString RecoveryPassphraseConfirm { get; set; } = new SecureString();

        /// <summary>The new file of the recovery key.</summary>
        public string RecoveryFile { get => this.recoveryFile; set => this.Set(ref this.recoveryFile, value.Trim()); }

        /// <summary>Whether the core makes a self-signed certificate.</summary>
        public bool SelfSigned
        {
            get => this.selfSigned;
            set
            {
                if (this.Set(ref this.selfSigned, value))
                {
                    this.Raise(nameof(this.UsesPfx));
                }
            }
        }

        /// <summary>Whether the core takes a PFX file.</summary>
        public bool UsesPfx
        {
            get => !this.selfSigned;
            set => this.SelfSigned = !value;
        }

        /// <summary>The names of the self-signed certificate.</summary>
        public string TlsNames { get => this.tlsNames; set => this.Set(ref this.tlsNames, value.Trim()); }

        /// <summary>The PFX file.</summary>
        public string PfxFile { get => this.pfxFile; set => this.Set(ref this.pfxFile, value.Trim()); }

        /// <summary>The PFX file's password.</summary>
        public SecureString PfxPassword { get; set; } = new SecureString();

        /// <summary>The address of the core's runtime port.</summary>
        public string CoreUrl { get => this.coreUrl; set => this.Set(ref this.coreUrl, value.Trim()); }

        /// <summary>The one-time enrollment code.</summary>
        public string EnrollmentCode { get => this.enrollmentCode; set => this.Set(ref this.enrollmentCode, value.Trim()); }

        /// <summary>The runtime's name.</summary>
        public string AgentName { get => this.agentName; set => this.Set(ref this.agentName, value.Trim()); }

        /// <summary>The environment of the local runtime of a standalone installation.</summary>
        public string EnvironmentName { get => this.environmentName; set => this.Set(ref this.environmentName, value); }

        /// <summary>The checks of the computer.</summary>
        public ObservableCollection<CheckResult> Checks { get; } = new ObservableCollection<CheckResult>();

        /// <summary>The summary of the checks.</summary>
        public string ChecksSummary { get; private set; } = string.Empty;

        /// <summary>Whether a check failed.</summary>
        public bool ChecksFailed { get; private set; }

        /// <summary>The overall progress, 0 to 100.</summary>
        public int Progress { get => this.progress; set => this.Set(ref this.progress, value); }

        /// <summary>The step running.</summary>
        public string Detail { get => this.detail; set => this.Set(ref this.detail, value); }

        /// <summary>The steps after the packages.</summary>
        public ObservableCollection<CheckResult> PostSteps { get; } = new ObservableCollection<CheckResult>();

        /// <summary>Why the page cannot go on, or null.</summary>
        public string? Validation { get => this.validation; set => this.Set(ref this.validation, value); }

        /// <summary>Whether the wizard waits for work in the background.</summary>
        public bool Busy { get => this.busy; set => this.Set(ref this.busy, value); }

        /// <summary>The result's title.</summary>
        public string FinishTitle { get => this.finishTitle; private set => this.Set(ref this.finishTitle, value); }

        /// <summary>The result's text.</summary>
        public string FinishBody { get => this.finishBody; private set => this.Set(ref this.finishBody, value); }

        /// <summary>Whether everything worked.</summary>
        public bool Succeeded { get => this.succeeded; private set => this.Set(ref this.succeeded, value); }

        /// <summary>Whether Windows must restart.</summary>
        public bool RestartRequired { get => this.restartRequired; private set => this.Set(ref this.restartRequired, value); }

        /// <summary>The web console's address.</summary>
        public string ConsoleUrl => string.Format(CultureInfo.InvariantCulture, "https://{0}:{1}/", Dns.GetHostName().ToLowerInvariant(), this.apiPort);

        /// <summary>Whether the result can open the web console.</summary>
        public bool CanOpenConsole => this.Succeeded && this.HasServer && this.PlannedAction != LaunchAction.Uninstall;

        /// <summary>The bundle's log file.</summary>
        public string LogFile => this.application.Engine.GetVariableString("WixBundleLog");

        /// <summary>The title of the progress page.</summary>
        public string ProgressTitle => this.T[this.PlannedAction == LaunchAction.Uninstall ? "RemovingTitle"
            : this.PlannedAction == LaunchAction.Repair ? "RepairingTitle" : this.IsUpgrade ? "UpgradingTitle" : "ProgressTitle"];

        /// <summary>Text on the welcome page about an installed version.</summary>
        public string WelcomeNote =>
            this.NewerInstalled ? this.T.Format("WelcomeNewer", this.relatedVersion ?? string.Empty)
            : this.relatedVersion != null ? this.T.Format("WelcomeUpgrade", this.relatedVersion, this.Version)
            : this.Core != null || this.Agent != null ? this.T.Format("WelcomeManual", (this.Core ?? this.Agent)!.Program)
            : string.Empty;

        /// <summary>The lines of the summary.</summary>
        public IEnumerable<KeyValuePair<string, string>> Summary
        {
            get
            {
                var t = this.T;
                yield return Line(t["SummaryMode"], t["Mode" + this.mode]);
                var components = new List<string>();
                if (this.HasServer)
                {
                    components.Add(t["CompServer"]);
                }

                if (this.HasRuntime)
                {
                    components.Add(t["CompRuntime"] + (this.privatePython ? " + Python" : string.Empty));
                }

                yield return Line(t["SummaryComponents"], string.Join(", ", components));
                yield return Line(t["SummaryFolder"], Path.Combine(this.installFolder, this.Version));
                if (this.HasServer)
                {
                    yield return Line(t["SummaryData"], this.dataDir.Length > 0 ? this.dataDir : this.Core?.Value("--data") ?? DefaultData);
                    yield return Line(t["SummaryPorts"], this.apiPort + " (HTTPS), " + this.agentPort);
                }

                if (this.HasRuntime)
                {
                    yield return Line(t["StateFolder"], this.stateDir.Length > 0 ? this.stateDir : this.Agent?.Value("--state") ?? DefaultState);
                }

                var after = new List<string>();
                if (this.SetsUpServer)
                {
                    after.Add(t.Format("SummarySetupServer", this.installationName, this.adminUser));
                }

                if (this.EnrollsRuntime)
                {
                    after.Add(this.IsRuntimeOnly ? t.Format("SummaryEnroll", this.coreUrl) : t.Format("SummaryEnrollLocal", this.environmentName));
                }

                if (this.IsUpgrade)
                {
                    after.Add(t.Format("SummaryUpgradeNote", this.PreviousVersion ?? string.Empty));
                }

                yield return Line(t["SummarySetup"], after.Count > 0 ? string.Join("\n", after) : t["SummaryLater"]);
                yield return Line(t["SummaryLog"], this.LogFile);
            }
        }

        /// <summary>Called by the interface on its thread, so that changes from the engine reach it.</summary>
        internal void Attach(SynchronizationContext uiContext, IntPtr window)
        {
            this.context = uiContext;
            this.WindowHandle = window;
            this.UpdateSteps();
        }

        /// <summary>Next page, after the checks of this one.</summary>
        public void Next()
        {
            if (!this.Validate())
            {
                return;
            }

            switch (this.page)
            {
                case Page.Welcome:
                    this.Page = Page.License;
                    break;
                case Page.License:
                    this.Page = this.IsUpgrade ? Page.Checks : Page.Mode;
                    break;
                case Page.Mode:
                    this.Page = Page.Components;
                    break;
                case Page.Components:
                    this.Page = Page.Location;
                    break;
                case Page.Location:
                    this.Page = Page.Configuration;
                    break;
                case Page.Configuration:
                    this.Page = Page.Checks;
                    break;
                case Page.Checks:
                    this.Page = Page.Summary;
                    break;
                case Page.Summary:
                    this.Start(this.BundleInstalled ? LaunchAction.Modify : LaunchAction.Install);
                    break;
            }

            if (this.page == Page.Checks)
            {
                this.RunChecks();
            }
        }

        /// <summary>Previous page.</summary>
        public void Back()
        {
            switch (this.page)
            {
                case Page.License:
                    this.Page = Page.Welcome;
                    break;
                case Page.Mode:
                    this.Page = Page.License;
                    break;
                case Page.Components:
                    this.Page = Page.Mode;
                    break;
                case Page.Location:
                    this.Page = Page.Components;
                    break;
                case Page.Configuration:
                    this.Page = Page.Location;
                    break;
                case Page.Checks:
                    this.Page = this.IsUpgrade ? Page.License : Page.Configuration;
                    break;
                case Page.Summary:
                    this.Page = Page.Checks;
                    break;
            }
        }

        /// <summary>Whether Back shows.</summary>
        public bool CanGoBack => this.page > Page.Welcome && this.page <= Page.Summary;

        /// <summary>Whether Next shows.</summary>
        public bool CanGoNext => this.page >= Page.Welcome && this.page <= Page.Summary && !this.NewerInstalled;

        /// <summary>The text of the Next button.</summary>
        public string NextText => this.page == Page.Summary ? this.T[this.IsUpgrade ? "Upgrade" : "Install"] : this.T["Next"];

        /// <summary>Starts the repair or the removal of the installed bundle.</summary>
        public void Start(LaunchAction action)
        {
            this.WriteVariables();
            this.Progress = 0;
            this.Detail = this.T["Preparing"];
            this.Page = Page.Progress;
            this.application.Plan(action);
        }

        /// <summary>Runs the checks of this computer in the background.</summary>
        public void RunChecks()
        {
            this.Busy = true;
            this.Checks.Clear();
            this.ChecksSummary = this.T["ChecksRunning"];
            this.Raise(nameof(this.ChecksSummary));
            var settings = this.CheckSettings();
            Task.Run(() => SystemChecks.Run(settings)).ContinueWith(
                done =>
                {
                    var results = done.IsFaulted ? new List<CheckResult> { CheckResult.Error(done.Exception?.GetBaseException().Message ?? "?") } : done.Result;
                    this.Post(() =>
                    {
                        foreach (var result in results)
                        {
                            this.Checks.Add(result);
                        }

                        this.ChecksFailed = results.Any(r => r.Status == CheckStatus.Error);
                        this.ChecksSummary = this.T[this.ChecksFailed ? "ChecksErrors" : results.Any(r => r.Status == CheckStatus.Warning) ? "ChecksWarnings" : "ChecksOk"];
                        this.Raise(nameof(this.ChecksFailed));
                        this.Raise(nameof(this.ChecksSummary));
                        this.Busy = false;
                    });
                },
                TaskScheduler.Default);
        }

        /// <summary>Asks the engine to stop at its next step.</summary>
        public void Cancel() => this.CancelRequested = true;

        /// <summary>The engine found an upgrade-related bundle.</summary>
        internal void RelatedBundleVersion(string version, int comparison)
        {
            this.relatedVersion = version;
            this.NewerInstalled = comparison > 0;
        }

        /// <summary>The engine detected a package.</summary>
        internal void PackageDetected(string packageId, PackageState state)
        {
        }

        /// <summary>The engine finished detecting.</summary>
        internal void DetectCompleted(int status)
        {
            this.BundleInstalled = this.application.Engine.GetVariableNumeric("WixBundleInstalled") == 1;
            this.Post(() =>
            {
                if (status < 0)
                {
                    this.ShowFailure(status);
                    return;
                }

                switch (this.application.Command.Action)
                {
                    case LaunchAction.Uninstall:
                        this.Start(LaunchAction.Uninstall);
                        break;
                    case LaunchAction.Repair:
                        this.Start(LaunchAction.Repair);
                        break;
                    default:
                        this.Page = this.BundleInstalled ? Page.Maintenance : Page.Welcome;
                        break;
                }
            });
        }

        /// <summary>A package starts.</summary>
        internal void PackageStarted(string packageId)
        {
            this.Detail = packageId switch
            {
                "DotNetRuntime10" => ".NET Runtime 10",
                "AspNetRuntime10" => "ASP.NET Core Runtime 10",
                "ServerMsi" => this.T["CompServer"],
                "RuntimeMsi" => this.T["CompRuntime"],
                _ => packageId,
            };
        }

        /// <summary>The engine finished applying.</summary>
        internal void ApplyCompleted(int status, ApplyRestart restart)
        {
            this.RestartRequired = restart == ApplyRestart.RestartRequired;
            if (!this.application.Interactive)
            {
                return;
            }

            this.Post(() =>
            {
                if (status < 0 || this.CancelRequested)
                {
                    this.ShowFailure(status);
                    return;
                }

                if (this.PlannedAction == LaunchAction.Uninstall)
                {
                    this.ShowResult(true, this.T["RemovedTitle"], this.T["RemovedBody"]);
                    return;
                }

                if (this.PlannedAction == LaunchAction.Repair)
                {
                    this.ShowResult(true, this.T["RepairedTitle"], string.Empty);
                    return;
                }

                this.Detail = this.T["Configuring"];
                this.Busy = true;
                var configurator = new Configurator(this, this.application.Engine);
                Task.Run(() => configurator.Run()).ContinueWith(
                    done => this.Post(() =>
                    {
                        this.Busy = false;
                        var failure = done.IsFaulted ? done.Exception?.GetBaseException().Message : done.Result;
                        this.ClearSecrets();
                        if (failure != null)
                        {
                            var step = this.PostSteps.LastOrDefault(s => s.Status == CheckStatus.Error)?.Text ?? this.T["Configuring"];
                            this.ShowResult(false, this.T["FailureTitle"], this.T.Format("PostFailure", step, failure));
                            return;
                        }

                        this.ShowSuccess(configurator.EnrolledAs);
                    }),
                    TaskScheduler.Default);
            });
        }

        /// <summary>Runs <paramref name="action"/> on the interface's thread.</summary>
        internal void Post(Action action)
        {
            if (this.context == null)
            {
                action();
            }
            else
            {
                this.context.Post(_ => action(), null);
            }
        }

        /// <summary>The value of an engine variable for the packages.</summary>
        internal void WriteVariables()
        {
            var engine = this.application.Engine;
            engine.SetVariableString("Mode", this.mode, false);
            engine.SetVariableString("InstallFolder", this.installFolder, false);
            engine.SetVariableString("DataDir", this.dataDir, false);
            engine.SetVariableString("StateDir", this.stateDir, false);
            engine.SetVariableString("ApiPort", this.apiPort, false);
            engine.SetVariableString("AgentPort", this.agentPort, false);
            engine.SetVariableString("Slots", this.slots, false);
            engine.SetVariableString("PythonExe", this.privatePython ? string.Empty : this.pythonExe, false);
        }

        private void ShowSuccess(string? enrolledAs)
        {
            var lines = new List<string>();
            if (this.IsUpgrade)
            {
                lines.Add(this.T.Format("SuccessUpgrade", this.Version));
            }

            if (this.HasServer && (this.SetsUpServer || this.Core != null))
            {
                lines.Add(this.T.Format("SuccessServer", this.ConsoleUrl, this.SetsUpServer ? this.adminUser : "…"));
            }

            if (enrolledAs != null)
            {
                lines.Add(this.T.Format("SuccessRuntime", enrolledAs));
            }

            if (!this.configureNow && this.HasServer && this.Core == null)
            {
                lines.Add(this.T["SuccessLaterServer"]);
            }

            if (!this.configureNow && this.HasRuntime && this.Agent == null)
            {
                lines.Add(this.T["SuccessLaterRuntime"]);
            }

            if (this.SetsUpServer)
            {
                lines.Add(this.T.Format("RecoveryReminder", this.recoveryFile));
                if (this.selfSigned)
                {
                    lines.Add(this.T["SelfSignedNote"]);
                }
            }

            if (this.RestartRequired)
            {
                lines.Add(this.T["RestartNeeded"]);
            }

            this.ShowResult(true, this.T["SuccessTitle"], string.Join("\n\n", lines));
        }

        private void ShowFailure(int status)
        {
            var code = ErrorCodes.Win32(this.LastErrorCode != 0 ? this.LastErrorCode : status);
            if (this.CancelRequested || code == ErrorCodes.Cancelled)
            {
                this.ShowResult(false, this.T["CancelledTitle"], this.T["FailureBody"]);
                return;
            }

            var key = "Err" + code.ToString(CultureInfo.InvariantCulture);
            var text = this.T[key] != key ? this.T[key] : this.T.Format("ErrGeneric", code);
            this.ShowResult(false, this.T["FailureTitle"], this.T["FailureBody"] + "\n\n" + text + (this.LastError != null ? "\n\n" + this.LastError : string.Empty));
        }

        private void ShowResult(bool success, string title, string body)
        {
            this.Succeeded = success;
            this.FinishTitle = title;
            this.FinishBody = body;
            this.application.Finish(success ? (this.RestartRequired ? ErrorCodes.RestartRequired : 0) : (this.LastErrorCode != 0 ? this.LastErrorCode : 1603));
            this.Page = Page.Finish;
            this.Raise(nameof(this.CanOpenConsole));
        }

        private void ClearSecrets()
        {
            this.AdminPassword.Clear();
            this.AdminPasswordConfirm.Clear();
            this.RecoveryPassphrase.Clear();
            this.RecoveryPassphraseConfirm.Clear();
            this.PfxPassword.Clear();
            this.EnrollmentCode = string.Empty;
        }

        private bool Validate()
        {
            this.Validation = this.Problem();
            return this.Validation == null;
        }

        private string? Problem()
        {
            var t = this.T;
            switch (this.page)
            {
                case Page.License when !this.licenseAccepted:
                    return t["LicenseAccept"];
                case Page.Components when this.HasRuntime && !this.privatePython && !File.Exists(this.pythonExe):
                    return t["ErrPython"];
                case Page.Location:
                    return !IsFolder(this.installFolder, required: true) || !IsFolder(this.dataDir, required: false) || !IsFolder(this.stateDir, required: false) ? t["ErrFolder"] : null;
                case Page.Configuration:
                    return this.ConfigurationProblem();
                case Page.Checks when this.Busy || this.ChecksFailed:
                    return this.ChecksSummary;
                default:
                    return null;
            }
        }

        private string? ConfigurationProblem()
        {
            var t = this.T;
            if (this.HasServer && this.Core == null)
            {
                if (!IsPort(this.apiPort) || !IsPort(this.agentPort))
                {
                    return t["ErrPort"];
                }

                if (this.apiPort == this.agentPort)
                {
                    return t["ErrPortsSame"];
                }
            }

            if (this.HasRuntime && this.Agent == null && !(int.TryParse(this.slots, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count >= 1 && count <= 64))
            {
                return t["ErrSlots"];
            }

            if (!this.configureNow)
            {
                return null;
            }

            if (this.SetsUpServer)
            {
                if (this.installationName.Length == 0 || this.installationName.Length > 100)
                {
                    return t["ErrName"];
                }

                if (this.adminUser.Length == 0)
                {
                    return t["ErrAdmin"];
                }

                if (this.AdminPassword.Length < 12)
                {
                    return t["ErrPassword"];
                }

                if (!Secrets.Equal(this.AdminPassword, this.AdminPasswordConfirm))
                {
                    return t["ErrPasswordMatch"];
                }

                if (this.RecoveryPassphrase.Length < 16)
                {
                    return t["ErrPassphrase"];
                }

                if (!Secrets.Equal(this.RecoveryPassphrase, this.RecoveryPassphraseConfirm))
                {
                    return t["ErrPassphraseMatch"];
                }

                if (!Path.IsPathRooted(this.recoveryFile) || File.Exists(this.recoveryFile) || !Directory.Exists(Path.GetDirectoryName(this.recoveryFile)))
                {
                    return t["ErrRecoveryFile"];
                }

                if (this.selfSigned ? this.tlsNames.Split(',').All(n => n.Trim().Length == 0) : !File.Exists(this.pfxFile))
                {
                    return t[this.selfSigned ? "ErrTlsNames" : "ErrPfx"];
                }
            }

            if (this.EnrollsRuntime && this.IsRuntimeOnly)
            {
                if (!Uri.TryCreate(this.coreUrl, UriKind.Absolute, out var core) || core.Scheme != Uri.UriSchemeHttps || core.Host.Length == 0)
                {
                    return t["ErrCoreUrl"];
                }

                if (this.enrollmentCode.Length == 0)
                {
                    return t["ErrCode"];
                }
            }

            if (this.EnrollsRuntime && this.agentName.Length == 0)
            {
                return t["ErrAgentName"];
            }

            return null;
        }

        private CheckSettings CheckSettings() => new CheckSettings
        {
            Server = this.HasServer,
            Runtime = this.HasRuntime,
            InstallFolder = this.installFolder,
            DataFolder = this.dataDir.Length > 0 ? this.dataDir : this.Core?.Value("--data") ?? DefaultData,
            ApiPort = int.TryParse(this.apiPort, out var api) ? api : 0,
            AgentPort = int.TryParse(this.agentPort, out var agent) ? agent : 0,
            CoreInstalled = this.Core != null,
            AgentInstalled = this.Agent != null,
            PreviousVersion = this.PreviousVersion,
            CoreUrl = this.EnrollsRuntime && this.IsRuntimeOnly ? this.coreUrl : null,
            PythonExe = this.HasRuntime && !this.privatePython ? this.pythonExe : null,
        };

        private void TakeInstalledSettings()
        {
            // An upgrade keeps what the services run with; the packages read the same from the services.
            if (this.Core != null)
            {
                this.apiPort = this.Core.Port("--api-endpoint") ?? this.apiPort;
                this.agentPort = this.Core.Port("--agent-endpoint") ?? this.agentPort;
                this.dataDir = this.Core.Value("--data") ?? this.dataDir;
            }

            if (this.Agent != null)
            {
                this.stateDir = this.Agent.Value("--state") ?? this.stateDir;
                var count = this.Agent.Count("--slot-account");
                this.slots = count > 0 ? count.ToString(CultureInfo.InvariantCulture) : this.slots;
            }

            if (this.Core != null && this.Agent != null)
            {
                this.mode = "Standalone";
            }
            else if (this.Core != null)
            {
                this.mode = "Server";
            }
            else if (this.Agent != null)
            {
                this.mode = "Runtime";
            }
        }

        private void UpdateSteps()
        {
            var pages = new List<Page> { Page.Welcome, Page.License };
            if (!this.IsUpgrade)
            {
                pages.AddRange(new[] { Page.Mode, Page.Components, Page.Location, Page.Configuration });
            }

            pages.AddRange(new[] { Page.Checks, Page.Summary, Page.Progress, Page.Finish });
            this.Steps.Clear();
            foreach (var step in pages)
            {
                this.Steps.Add(new Step(this.T["Step" + step], step == this.page, step < this.page || this.page == Page.Finish));
            }
        }

        private static KeyValuePair<string, string> Line(string name, string value) => new KeyValuePair<string, string>(name, value);

        private static bool IsPort(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port >= 1 && port <= 65535;

        private static bool IsFolder(string value, bool required)
        {
            if (value.Length == 0)
            {
                return !required;
            }

            return Path.IsPathRooted(value) && value.IndexOfAny(Path.GetInvalidPathChars()) < 0 && !value.EndsWith("\\", StringComparison.Ordinal) && value.Length > 3;
        }

        private static string Normalize(string? mode) =>
            string.Equals(mode, "Server", StringComparison.OrdinalIgnoreCase) ? "Server"
            : string.Equals(mode, "Runtime", StringComparison.OrdinalIgnoreCase) ? "Runtime"
            : "Standalone";

        private static string DefaultNames()
        {
            var names = new List<string> { Environment.MachineName.ToLowerInvariant() };
            try
            {
                var fqdn = Dns.GetHostEntry(string.Empty).HostName.ToLowerInvariant();
                if (!names.Contains(fqdn))
                {
                    names.Add(fqdn);
                }
            }
            catch (System.Net.Sockets.SocketException)
            {
            }

            names.Add("localhost");
            return string.Join(",", names);
        }

        private static string ReadPayload(string name)
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name);
            return File.Exists(path) ? File.ReadAllText(path) : name;
        }
    }

    /// <summary>A step of the wizard on its left.</summary>
    public sealed class Step
    {
        internal Step(string title, bool current, bool done)
        {
            this.Title = title;
            this.Current = current;
            this.Done = done;
        }

        /// <summary>Its title.</summary>
        public string Title { get; }

        /// <summary>Whether it shows.</summary>
        public bool Current { get; }

        /// <summary>Whether it is behind.</summary>
        public bool Done { get; }
    }
}
