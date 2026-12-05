namespace AutomatRpa.Setup.Ui
{
    using System;
    using System.Globalization;
    using System.Windows;
    using System.Windows.Data;
    using System.Windows.Media;

    /// <summary>Starts the wizard on the bootstrapper's interface thread (ADR-014).</summary>
    internal static class Shell
    {
        /// <summary>Shows the window until it closes.</summary>
        public static void Run(SetupApplication application)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/AutomatRpa.Setup;component/Ui/Styles.xaml", UriKind.Absolute) });
            var window = new MainWindow(application);
            app.Run(window);
        }
    }

    /// <summary>Visible on the page named by the parameter.</summary>
    public sealed class PageVisibility : IValueConverter
    {
        /// <inheritdoc/>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            string.Equals(value?.ToString(), parameter as string, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;

        /// <inheritdoc/>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }

    /// <summary>Whether the value equals the parameter; back, the parameter when checked (radio buttons).</summary>
    public sealed class Equal : IValueConverter
    {
        /// <inheritdoc/>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            string.Equals(value?.ToString(), parameter as string, StringComparison.OrdinalIgnoreCase);

        /// <inheritdoc/>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is bool chosen && chosen ? parameter : Binding.DoNothing;
    }

    /// <summary>Visible for a text that is not empty or for true; the parameter Invert turns it around.</summary>
    public sealed class TextVisibility : IValueConverter
    {
        /// <inheritdoc/>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var shown = value is bool flag ? flag : !string.IsNullOrEmpty(value as string);
            return shown != string.Equals(parameter as string, "Invert", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <inheritdoc/>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }

    /// <summary>The color of a check, a step or a result.</summary>
    public sealed class StatusBrush : IValueConverter
    {
        /// <inheritdoc/>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var key = value switch
            {
                CheckStatus.Ok => "Teal",
                CheckStatus.Warning => "Amber",
                CheckStatus.Error => "Red",
                CheckStatus.Running => "Cyan",
                true => "Teal",
                false => "Red",
                _ => "Muted",
            };
            return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
        }

        /// <inheritdoc/>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }

    /// <summary>The symbol of a check or a step (Segoe MDL2 Assets).</summary>
    public sealed class StatusGlyph : IValueConverter
    {
        /// <inheritdoc/>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
        {
            CheckStatus.Ok => "",
            CheckStatus.Warning => "",
            CheckStatus.Error => "",
            _ => "",
        };

        /// <inheritdoc/>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
