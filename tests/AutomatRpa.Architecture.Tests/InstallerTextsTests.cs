using System.Text.RegularExpressions;

namespace AutomatRpa.Architecture.Tests;

/// <summary>RNF-017 and ADR-014: the setup interface of the installers (installer/SetupUI, .NET Framework 4.7.2, built
/// on Windows only) has every text in English and in Brazilian Portuguese, and every text its pages and code ask for
/// exists. A missing text would show its key to the user.</summary>
public partial class InstallerTextsTests
{
    private static readonly string SetupUi = Path.Combine(RepositoryLayout.Root, "installer", "SetupUI");

    [Fact]
    public void RNF_017_the_setup_interface_has_every_text_in_both_languages()
    {
        var (english, portuguese) = Dictionaries();
        Assert.NotEmpty(english);
        Assert.Equal(english.Order(StringComparer.Ordinal), portuguese.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void RNF_017_every_text_the_setup_interface_uses_exists()
    {
        var (english, _) = Dictionaries();
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(SetupUi, "*.xaml", SearchOption.AllDirectories))
        {
            foreach (Match match in XamlKey().Matches(File.ReadAllText(file)))
            {
                used.Add(match.Groups[1].Value);
            }
        }

        foreach (var file in Directory.EnumerateFiles(SetupUi, "*.cs", SearchOption.AllDirectories).Where(f => !f.EndsWith("Texts.cs", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in CodeKey().Matches(text))
            {
                used.Add(match.Groups[1].Value);
            }
        }

        Assert.True(used.Count > 50, $"only {used.Count} texts found: the patterns no longer match the code");
        var missing = used.Where(key => !english.Contains(key)).ToList();
        Assert.True(missing.Count == 0, "texts without a translation entry: " + string.Join(", ", missing));
    }

    [Fact]
    public void RNF_017_the_error_codes_and_mode_texts_the_model_builds_exist()
    {
        var (english, _) = Dictionaries();
        string[] built = ["Err1602", "Err1603", "Err1618", "Err1638", "Err1925", "Err112", "ModeStandalone", "ModeServer", "ModeRuntime",
            "StepWelcome", "StepLicense", "StepMode", "StepComponents", "StepLocation", "StepConfiguration", "StepChecks", "StepSummary", "StepProgress", "StepFinish"];
        var missing = built.Where(key => !english.Contains(key)).ToList();
        Assert.True(missing.Count == 0, "texts without a translation entry: " + string.Join(", ", missing));
    }

    private static (List<string> English, List<string> Portuguese) Dictionaries()
    {
        var text = File.ReadAllText(Path.Combine(SetupUi, "Texts.cs"));
        var split = text.IndexOf("Portuguese = new", StringComparison.Ordinal);
        var english = text.IndexOf("English = new", StringComparison.Ordinal);
        Assert.True(english >= 0 && split > english, "Texts.cs no longer has the English then the Portuguese dictionary");
        return (Keys(text[english..split]), Keys(text[split..]));
    }

    private static List<string> Keys(string part) =>
        [.. DictionaryKey().Matches(part[..part.IndexOf("\n        };", StringComparison.Ordinal)]).Select(m => m.Groups[1].Value)];

    [GeneratedRegex(@"^\s*\[""([A-Za-z0-9]+)""\] = ", RegexOptions.Multiline)]
    private static partial Regex DictionaryKey();

    [GeneratedRegex(@"\{Binding (?:DataContext\.)?T\[([A-Za-z0-9]+)\]")]
    private static partial Regex XamlKey();

    [GeneratedRegex(@"(?:\bt|\.T)(?:\[|\.Format\()""([A-Za-z0-9]+)""(?:\]|,|\))")]
    private static partial Regex CodeKey();
}
