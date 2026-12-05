namespace AutomatRpa.Setup
{
    using System;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using WixToolset.BootstrapperApplicationApi;

    /// <summary>The bootstrapper application of AutomatRPA-Setup-x64.exe (ADR-014). With the full interface it first
    /// starts again as an administrator, so that it can run the CLI's initial setup and enrollment, which take their
    /// secrets on the standard input; then it shows the wizard. Unattended (/quiet, /passive, or as a related bundle of
    /// an upgrade) it detects, plans the requested action and applies it, without WPF, so it runs on Server Core.</summary>
    public sealed class SetupApplication : BootstrapperApplication
    {
        private readonly ManualResetEvent finished = new ManualResetEvent(false);
        private IBootstrapperCommand? command;
        private int exitCode;
        private IntPtr quietWindow;

        /// <summary>The engine of the bundle.</summary>
        internal IEngine Engine => this.engine;

        /// <summary>The command line Burn was started with.</summary>
        internal IBootstrapperCommand Command => this.command ?? throw new InvalidOperationException("the engine did not create the application");

        /// <summary>What the setup knows and does.</summary>
        internal SetupModel Model { get; private set; } = null!;

        /// <summary>Whether a window shows the wizard.</summary>
        internal bool Interactive => this.Command.Display == Display.Full;

        /// <inheritdoc/>
        protected override void OnCreate(CreateEventArgs args)
        {
            base.OnCreate(args);
            this.command = args.Command;
        }

        /// <inheritdoc/>
        protected override void Run()
        {
            var data = new BootstrapperApplicationData();
            this.Command.ParseCommandLine().SetOverridableVariables(data.Bundle.OverridableVariables, this.engine);
            this.Model = new SetupModel(this);
            this.engine.Log(LogLevel.Standard, $"AutomatRPA setup: action {this.Command.Action}, display {this.Command.Display}, relation {this.Command.Relation}");

            if (this.Interactive && this.Command.Relation == RelationType.None && !Elevation.IsElevated()
                && this.Command.Action != LaunchAction.Help && this.Command.Action != LaunchAction.Layout)
            {
                // The packages need an administrator anyway; one consent at the start covers the setup and the CLI.
                var original = this.engine.GetVariableString("WixBundleOriginalSource");
                this.exitCode = Elevation.Relaunch(original, this.Command.CommandLine, this.engine) ? 0 : ErrorCodes.Cancelled;
                this.engine.Quit(this.exitCode);
                return;
            }

            if (this.Interactive)
            {
                this.RunInterface();
            }
            else
            {
                using (var window = HiddenWindow.Create())
                {
                    this.quietWindow = window.Handle;
                    this.engine.Detect();
                    HiddenWindow.Pump(this.finished);
                }
            }

            this.engine.Quit(this.exitCode);
        }

        /// <summary>Ends the process with <paramref name="code"/> once the window or the unattended run is done.</summary>
        internal void Finish(int code)
        {
            this.exitCode = code;
            this.finished.Set();
        }

        /// <summary>Plans <paramref name="action"/>; the engine applies it when the plan is done.</summary>
        internal void Plan(LaunchAction action)
        {
            this.Model.PlannedAction = action;
            this.engine.Plan(action, BundleScope.Default);
        }

        // Kept out of Run: the WPF assemblies load only when this method is compiled, so an unattended run on Server
        // Core, which has no WPF, never needs them.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RunInterface()
        {
            Ui.Shell.Run(this);
        }

        /// <inheritdoc/>
        protected override void OnDetectRelatedBundle(DetectRelatedBundleEventArgs args)
        {
            base.OnDetectRelatedBundle(args);
            if (args.RelationType == RelationType.Upgrade)
            {
                this.Model.RelatedBundleVersion(args.Version, this.engine.CompareVersions(args.Version, this.engine.GetVariableVersion("WixBundleVersion")));
            }
        }

        /// <inheritdoc/>
        protected override void OnDetectPackageComplete(DetectPackageCompleteEventArgs args)
        {
            base.OnDetectPackageComplete(args);
            this.Model.PackageDetected(args.PackageId, args.State);
        }

        /// <inheritdoc/>
        protected override void OnDetectComplete(DetectCompleteEventArgs args)
        {
            base.OnDetectComplete(args);
            if (!this.Interactive)
            {
                if (args.Status < 0)
                {
                    this.Finish(args.Status);
                }
                else if (this.Model.NewerInstalled && this.Command.Action == LaunchAction.Install)
                {
                    this.engine.Log(LogLevel.Error, "a newer AutomatRPA is installed: nothing to do");
                    this.Finish(ErrorCodes.NewerVersion);
                }
                else
                {
                    this.Plan(this.Command.Action);
                }

                return;
            }

            this.Model.DetectCompleted(args.Status);
        }

        /// <inheritdoc/>
        protected override void OnPlanComplete(PlanCompleteEventArgs args)
        {
            base.OnPlanComplete(args);
            if (args.Status < 0)
            {
                this.Model.ApplyCompleted(args.Status, ApplyRestart.None);
                if (!this.Interactive)
                {
                    this.Finish(args.Status);
                }

                return;
            }

            try
            {
                this.engine.Apply(this.Interactive ? this.Model.WindowHandle : this.quietWindow);
            }
            catch (Exception e) when (!this.Interactive)
            {
                // An unattended setup that cannot start must still end, with the engine's code.
                this.engine.Log(LogLevel.Error, $"the setup could not start applying: {e.Message}");
                this.Finish(e.HResult != 0 ? e.HResult : 1603);
            }
        }

        /// <inheritdoc/>
        protected override void OnExecutePackageBegin(ExecutePackageBeginEventArgs args)
        {
            base.OnExecutePackageBegin(args);
            this.Model.PackageStarted(args.PackageId);
            args.Cancel = this.Model.CancelRequested;
        }

        /// <inheritdoc/>
        protected override void OnExecuteMsiMessage(ExecuteMsiMessageEventArgs args)
        {
            base.OnExecuteMsiMessage(args);
            if (args.MessageType == InstallMessage.ActionStart && args.Data.Count > 1)
            {
                this.Model.Detail = args.Data[1];
            }

            if (this.Model.CancelRequested)
            {
                args.Result = Result.Cancel;
            }
        }

        /// <inheritdoc/>
        protected override void OnCacheAcquireProgress(CacheAcquireProgressEventArgs args)
        {
            base.OnCacheAcquireProgress(args);
            args.Cancel = this.Model.CancelRequested;
        }

        /// <inheritdoc/>
        protected override void OnProgress(ProgressEventArgs args)
        {
            base.OnProgress(args);
            this.Model.Progress = args.OverallPercentage;
            args.Cancel = this.Model.CancelRequested;
        }

        /// <inheritdoc/>
        protected override void OnError(ErrorEventArgs args)
        {
            base.OnError(args);
            this.engine.Log(LogLevel.Error, $"package {args.PackageId}: error {args.ErrorCode}: {args.ErrorMessage}");
            this.Model.LastError = args.ErrorMessage;
            this.Model.LastErrorCode = args.ErrorCode;
            if (this.Interactive)
            {
                // The wizard shows the error on its last page; the engine takes its default (no retry dialog).
                args.Result = Result.None;
            }
        }

        /// <inheritdoc/>
        protected override void OnApplyComplete(ApplyCompleteEventArgs args)
        {
            base.OnApplyComplete(args);
            this.Model.ApplyCompleted(args.Status, args.Restart);
            if (!this.Interactive)
            {
                this.Finish(args.Restart == ApplyRestart.RestartRequired && args.Status >= 0 ? ErrorCodes.RestartRequired : args.Status);
            }
        }
    }

    /// <summary>The exit codes of the setup program, as Windows Installer's.</summary>
    internal static class ErrorCodes
    {
        /// <summary>The user cancelled (ERROR_INSTALL_USEREXIT).</summary>
        public const int Cancelled = 1602;

        /// <summary>A newer version is installed (ERROR_PRODUCT_VERSION).</summary>
        public const int NewerVersion = 1638;

        /// <summary>Done; Windows must restart (ERROR_SUCCESS_REBOOT_REQUIRED).</summary>
        public const int RestartRequired = 3010;

        /// <summary>The Win32 code of an HRESULT from the engine (0x8007xxxx), or the value itself.</summary>
        public static int Win32(int status) => (status & 0xFFFF0000) == unchecked((int)0x80070000) ? status & 0xFFFF : status;
    }
}
