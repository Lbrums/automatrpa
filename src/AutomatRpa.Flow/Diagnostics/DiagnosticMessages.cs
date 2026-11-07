using System.Globalization;
using System.Resources;
using System.Text;

namespace AutomatRpa.Flow.Diagnostics;

/// <summary>The platform's message catalog for diagnostics (RNF-017): one message per code, with named
/// placeholders such as <c>{member}</c>. Neutral English and pt-BR ship with the library.</summary>
public static class DiagnosticMessages
{
    private static readonly ResourceManager Catalog = new("AutomatRpa.Flow.Diagnostics.Messages", typeof(DiagnosticMessages).Assembly);

    /// <summary>The message template for <paramref name="code"/>, or null when the catalog has none.</summary>
    public static string? Template(string code, CultureInfo culture) => Catalog.GetString(code, culture);

    /// <summary>The message of <paramref name="diagnostic"/> in <paramref name="culture"/>.</summary>
    public static string Format(FlowDiagnostic diagnostic, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        var template = Template(diagnostic.Code, culture) ?? diagnostic.Code;
        var text = new StringBuilder(template.Length + 32);
        for (var i = 0; i < template.Length; i++)
        {
            var close = template[i] == '{' ? template.IndexOf('}', i + 1) : -1;
            if (close > i && diagnostic.Arguments.TryGetValue(template[(i + 1)..close], out var value))
            {
                text.Append(value);
                i = close;
            }
            else
            {
                text.Append(template[i]);
            }
        }

        return text.ToString();
    }
}
