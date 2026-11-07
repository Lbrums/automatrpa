using System.Globalization;
using System.Text.RegularExpressions;
using AutomatRpa.Flow.Diagnostics;

namespace AutomatRpa.Flow.Tests;

/// <summary>RNF-017 and ADR-011, decision 5: every diagnostic has a platform message, in neutral English and in
/// pt-BR, built from its arguments only.</summary>
public partial class MessageCatalogTests
{
    [GeneratedRegex(@"\{([a-z_]+)\}")]
    private static partial Regex Placeholder();

    public static TheoryData<string> Cultures() => ["", "pt-BR"];

    [Theory]
    [MemberData(nameof(Cultures))]
    public void RNF_017_every_code_has_a_message_with_the_same_placeholders_in_every_culture(string culture)
    {
        foreach (var code in DiagnosticCodes.All)
        {
            var template = DiagnosticMessages.Template(code, CultureInfo.GetCultureInfo(culture));
            var neutral = DiagnosticMessages.Template(code, CultureInfo.InvariantCulture);
            Assert.False(string.IsNullOrWhiteSpace(template), code);
            Assert.Equal(
                Placeholder().Matches(neutral!).Select(m => m.Value).Order(StringComparer.Ordinal),
                Placeholder().Matches(template!).Select(m => m.Value).Order(StringComparer.Ordinal));
        }

        Assert.Equal(DiagnosticCodes.All.Count, DiagnosticCodes.All.Distinct().Count());
    }

    [Fact]
    public void RNF_017_a_message_is_filled_from_the_arguments()
    {
        var d = new FlowDiagnostic(DiagnosticCodes.SchemaRequired, "f.flow.yaml", 1, 1, string.Empty, new Dictionary<string, string> { ["member"] = "steps" });

        Assert.Equal("The member 'steps' is required here.", DiagnosticMessages.Format(d, CultureInfo.InvariantCulture));
        Assert.Equal("O membro 'steps' é obrigatório aqui.", DiagnosticMessages.Format(d, CultureInfo.GetCultureInfo("pt-BR")));
        Assert.Equal("{x} unknown", DiagnosticMessages.Format(new FlowDiagnostic("{x} unknown", "f", 1, 1, string.Empty), CultureInfo.InvariantCulture));
        Assert.Contains("{member}", DiagnosticMessages.Format(new FlowDiagnostic(DiagnosticCodes.SchemaRequired, "f", 1, 1, string.Empty), CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }
}
