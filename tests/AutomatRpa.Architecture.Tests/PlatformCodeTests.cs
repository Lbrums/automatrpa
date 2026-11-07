using System.Text.RegularExpressions;

namespace AutomatRpa.Architecture.Tests;

/// <summary>RNF-001 and AP-08: Windows-specific code lives only in platform modules. The CA1416 analyzer catches
/// calls to Windows-only .NET APIs; this test catches what it cannot see (native interop and the platform
/// attribute itself).</summary>
public partial class PlatformCodeTests
{
    [GeneratedRegex(@"\[(?:[\w.]+\.)?(?:DllImport|LibraryImport)(?:Attribute)?\b|SupportedOSPlatform(?:Attribute)?\(\s*""windows")]
    private static partial Regex WindowsOnlyCode();

    [Fact]
    public void RNF_001_native_interop_and_windows_only_attributes_appear_only_in_platform_modules()
    {
        var rules = RepositoryLayout.Rules();
        var offenders = new List<string>();
        foreach (var (project, _) in RepositoryLayout.SourceProjects())
        {
            if (rules.TryGetValue(project, out var rule) && rule.Kind == "platform")
            {
                continue;
            }

            var dir = Path.Combine(RepositoryLayout.Root, "src", project);
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                if (WindowsOnlyCode().IsMatch(File.ReadAllText(file)))
                {
                    offenders.Add(Path.GetRelativePath(RepositoryLayout.Root, file));
                }
            }
        }

        Assert.True(offenders.Count == 0, $"Windows-only code outside platform modules: {string.Join(", ", offenders)}");
    }
}
