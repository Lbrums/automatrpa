namespace AutomatRpa.Setup.Ui
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Windows;
    using System.Windows.Controls;
    using System.Windows.Interop;
    using System.Windows.Threading;
    using Microsoft.Win32;

    /// <summary>The wizard's window (ADR-014). The pages are panels of one window bound to <see cref="SetupModel"/>;
    /// the code here only forwards clicks and copies the password boxes' secure strings.</summary>
    public partial class MainWindow : Window
    {
        private readonly SetupModel model;
        private readonly SetupApplication application;

        internal MainWindow(SetupApplication application)
        {
            this.application = application;
            this.model = application.Model;
            this.DataContext = this.model;
            this.InitializeComponent();
            this.SourceInitialized += (_, _) => this.model.Attach(new DispatcherSynchronizationContext(this.Dispatcher), new WindowInteropHelper(this).Handle);
            this.Loaded += (_, _) => this.application.Engine.Detect();
            this.Closing += this.OnClosing;
            this.model.PropertyChanged += this.OnModelChanged;
        }

        private bool screenshotsTaken;

        // Test only (ScreenshotDir=): once the engine detected, a picture of each page in both languages, then close.
        private async void OnModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            var folder = this.model.ScreenshotDir;
            if (this.screenshotsTaken || folder.Length == 0 || (this.model.Page != Setup.Page.Welcome && this.model.Page != Setup.Page.Maintenance))
            {
                return;
            }

            this.screenshotsTaken = true;
            Directory.CreateDirectory(folder);
            var pages = new[] { Setup.Page.Welcome, Setup.Page.License, Setup.Page.Mode, Setup.Page.Components, Setup.Page.Location, Setup.Page.Configuration, Setup.Page.Checks, Setup.Page.Summary, Setup.Page.Progress, Setup.Page.Maintenance };
            for (var language = 0; language < 2; language++)
            {
                foreach (var page in pages)
                {
                    this.model.Page = page;
                    if (page == Setup.Page.Checks)
                    {
                        this.model.RunChecks();
                        for (var i = 0; i < 60 && this.model.Busy; i++)
                        {
                            await System.Threading.Tasks.Task.Delay(500).ConfigureAwait(true);
                        }
                    }

                    if (page == Setup.Page.Progress)
                    {
                        this.model.Progress = 45;
                        this.model.Detail = "AutomatRPA Server";
                    }

                    await System.Threading.Tasks.Task.Delay(600).ConfigureAwait(true);
                    this.Save(Path.Combine(folder, string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}-{1:00}-{2}.png", Texts.Current.IsPortuguese ? "pt-BR" : "en", (int)page, page)));
                }

                Texts.Current.Toggle();
                this.model.Refresh();
            }

            this.Close();
        }

        private void Save(string path)
        {
            var content = (FrameworkElement)this.Content;
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(content);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using (var stream = File.Create(path))
            {
                encoder.Save(stream);
            }
        }

        private void OnNext(object sender, RoutedEventArgs e) => this.model.Next();

        private void OnBack(object sender, RoutedEventArgs e) => this.model.Back();

        private void OnRecheck(object sender, RoutedEventArgs e) => this.model.RunChecks();

        private void OnRepair(object sender, RoutedEventArgs e) => this.model.Start(WixToolset.BootstrapperApplicationApi.LaunchAction.Repair);

        private void OnUninstall(object sender, RoutedEventArgs e) => this.model.Start(WixToolset.BootstrapperApplicationApi.LaunchAction.Uninstall);

        private void OnMinimize(object sender, RoutedEventArgs e) => this.WindowState = WindowState.Minimized;

        private void OnClose(object sender, RoutedEventArgs e) => this.Close();

        private void OnLanguage(object sender, RoutedEventArgs e)
        {
            Texts.Current.Toggle();
            this.model.Refresh();
        }

        private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (this.model.Page == Setup.Page.Progress)
            {
                // The engine rolls back at its next step; the window closes with the result.
                this.model.Cancel();
                e.Cancel = true;
                return;
            }

            if (this.model.Page != Setup.Page.Finish)
            {
                this.application.Finish(ErrorCodes.Cancelled);
            }
        }

        private void OnSecret(object sender, RoutedEventArgs e)
        {
            var box = (PasswordBox)sender;
            var secret = box.SecurePassword;
            switch (box.Name)
            {
                case nameof(this.AdminPassword):
                    Replace(this.model.AdminPassword, secret, s => this.model.AdminPassword = s);
                    break;
                case nameof(this.AdminPasswordConfirm):
                    Replace(this.model.AdminPasswordConfirm, secret, s => this.model.AdminPasswordConfirm = s);
                    break;
                case nameof(this.RecoveryPassphrase):
                    Replace(this.model.RecoveryPassphrase, secret, s => this.model.RecoveryPassphrase = s);
                    break;
                case nameof(this.RecoveryPassphraseConfirm):
                    Replace(this.model.RecoveryPassphraseConfirm, secret, s => this.model.RecoveryPassphraseConfirm = s);
                    break;
                case nameof(this.PfxPassword):
                    Replace(this.model.PfxPassword, secret, s => this.model.PfxPassword = s);
                    break;
                default:
                    secret.Dispose();
                    break;
            }
        }

        private static void Replace(System.Security.SecureString old, System.Security.SecureString secret, Action<System.Security.SecureString> set)
        {
            set(secret);
            old.Dispose();
        }

        private void OnBrowseFolder(object sender, RoutedEventArgs e)
        {
            var property = (string)((Button)sender).Tag;
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog { ShowNewFolderButton = true })
            {
                var current = property == "InstallFolder" ? this.model.InstallFolder : property == "DataDir" ? this.model.DataDir : this.model.StateDir;
                dialog.SelectedPath = Directory.Exists(current) ? current : string.Empty;
                if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                {
                    return;
                }

                var chosen = dialog.SelectedPath.TrimEnd('\\');
                switch (property)
                {
                    case "InstallFolder":
                        this.model.InstallFolder = chosen;
                        break;
                    case "DataDir":
                        this.model.DataDir = chosen;
                        break;
                    default:
                        this.model.StateDir = chosen;
                        break;
                }
            }
        }

        private void OnBrowsePython(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "python.exe|python.exe", CheckFileExists = true };
            if (dialog.ShowDialog(this) == true)
            {
                this.model.PythonExe = dialog.FileName;
            }
        }

        private void OnBrowsePfx(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "PKCS#12 (*.pfx;*.p12)|*.pfx;*.p12", CheckFileExists = true };
            if (dialog.ShowDialog(this) == true)
            {
                this.model.PfxFile = dialog.FileName;
            }
        }

        private void OnBrowseRecovery(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog { FileName = Path.GetFileName(this.model.RecoveryFile), Filter = "*.key|*.key", OverwritePrompt = false };
            if (dialog.ShowDialog(this) == true)
            {
                this.model.RecoveryFile = dialog.FileName;
            }
        }

        private void OnThirdParty(object sender, RoutedEventArgs e) => Open(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "THIRD-PARTY-NOTICES.txt"));

        private void OnOpenConsole(object sender, RoutedEventArgs e) => Open(this.model.ConsoleUrl);

        private void OnOpenGuide(object sender, RoutedEventArgs e) => Open(this.model.GuideUrl);

        private void OnOpenLog(object sender, RoutedEventArgs e) => Open(this.model.LogFile);

        private static void Open(string target)
        {
            try
            {
                using (Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }))
                {
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // No program for it: the path is on the page.
            }
        }
    }
}
