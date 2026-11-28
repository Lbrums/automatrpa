using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutomatRpa.Architecture.Tests;

/// <summary>The traceability checker of the Test strategy, section 7 (DEC-82, Q-TS.7): it crosses the
/// acceptance criteria of the Requirements specification, the milestone exits of the Delivery plan and the
/// names of the tests, and blocks the PR from the first milestone on.</summary>
public partial class TraceabilityTests
{
    [GeneratedRegex(@"^\| (CA-\d{3}\.\d+) \|", RegexOptions.Multiline)]
    private static partial Regex CriterionRow();

    [GeneratedRegex(@"CA-(\d{3})\.(\d+)(?: a (?:CA-\d{3}\.)?(\d+))?")]
    private static partial Regex CriterionReference();

    [GeneratedRegex(@"^### (M\d+) ", RegexOptions.Multiline)]
    private static partial Regex MilestoneHeading();

    [GeneratedRegex(@"\bCA_(\d{3})_(\d+)_\w+")]
    private static partial Regex CriterionTestName();

    /// <summary>pytest names its tests in lower case: <c>test_ca_014_3_...</c>.</summary>
    [GeneratedRegex(@"\btest_ca_(\d{3})_(\d+)_\w+")]
    private static partial Regex PythonCriterionTestName();

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryLayout.Root, .. parts]));

    private static HashSet<string> SpecifiedCriteria() =>
        CriterionRow().Matches(Read("docs", "requirements", "specification.md")).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    /// <summary>Criteria named in each milestone section of the Delivery plan, expanding "CA-011.1 a CA-011.6"
    /// and "CA-001.1 a 6".</summary>
    internal static Dictionary<string, HashSet<string>> MilestoneCriteria()
    {
        var plan = Read("docs", "plan", "delivery-plan.md");
        var end = plan.IndexOf("\n## 4.", StringComparison.Ordinal);
        var section = end > 0 ? plan[..end] : plan;
        var headings = MilestoneHeading().Matches(section).ToList();
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        for (var i = 0; i < headings.Count; i++)
        {
            var start = headings[i].Index;
            var stop = i + 1 < headings.Count ? headings[i + 1].Index : section.Length;
            result[headings[i].Groups[1].Value] = Expand(section[start..stop]);
        }

        return result;
    }

    internal static HashSet<string> Expand(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in CriterionReference().Matches(text))
        {
            var first = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            var last = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) : first;
            for (var n = first; n <= last; n++)
            {
                set.Add($"CA-{m.Groups[1].Value}.{n}");
            }
        }

        return set;
    }

    private static readonly string[] WebTestFolders = ["src", "tests", "e2e"];

    /// <summary>Criteria cited by test names (CLAUDE.md rule 3: CA_009_4_...) in every test project, in the
    /// web UI's tests (Vitest and Playwright, ADR-008), which name their tests the same way, and in the Python
    /// SDK's tests (pytest, <c>test_ca_014_3_...</c>), which test the SDK and the standard steps (RF-005, RF-014).</summary>
    private static Dictionary<string, List<string>> TestedCriteria()
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var testsDir = Path.Combine(RepositoryLayout.Root, "tests");
        var files = Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories);
        var web = Path.Combine(RepositoryLayout.Root, "web");
        if (Directory.Exists(web))
        {
            files = files.Concat(WebTestFolders.Select(f => Path.Combine(web, f)).Where(Directory.Exists)
                .SelectMany(f => Directory.EnumerateFiles(f, "*.*", SearchOption.AllDirectories))
                .Where(f => f.EndsWith(".test.ts", StringComparison.Ordinal) || f.EndsWith(".test.tsx", StringComparison.Ordinal) || f.EndsWith(".spec.ts", StringComparison.Ordinal)));
        }

        var python = Path.Combine(RepositoryLayout.Root, "sdk", "python", "tests");
        if (Directory.Exists(python))
        {
            files = files.Concat(Directory.EnumerateFiles(python, "test_*.py", SearchOption.AllDirectories));
        }

        foreach (var file in files)
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var names = file.EndsWith(".py", StringComparison.Ordinal) ? PythonCriterionTestName() : CriterionTestName();
            foreach (Match m in names.Matches(File.ReadAllText(file)))
            {
                var id = $"CA-{m.Groups[1].Value}.{int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)}";
                if (!result.TryGetValue(id, out var where))
                {
                    result[id] = where = [];
                }

                where.Add($"{Path.GetRelativePath(RepositoryLayout.Root, file)}: {m.Value}");
            }
        }

        return result;
    }

    private static string[] ClosedMilestones()
    {
        using var doc = JsonDocument.Parse(Read("eng", "milestones.json"));
        return [.. doc.RootElement.GetProperty("closed").EnumerateArray().Select(e => e.GetString()!)];
    }

    [Fact]
    public void RNF_009_every_test_cites_an_existing_criterion()
    {
        var specified = SpecifiedCriteria();
        var unknown = TestedCriteria().Where(t => !specified.Contains(t.Key)).SelectMany(t => t.Value).ToList();
        Assert.True(unknown.Count == 0, $"tests cite criteria that are not in the specification: {string.Join("; ", unknown)}");
    }

    [Fact]
    public void RNF_009_every_criterion_of_a_closed_milestone_has_a_test()
    {
        var milestones = MilestoneCriteria();
        var tested = TestedCriteria();
        var missing = ClosedMilestones()
            .SelectMany(m => milestones.TryGetValue(m, out var set) ? set.Select(c => (m, c)) : throw new InvalidOperationException($"unknown milestone {m} in eng/milestones.json"))
            .Where(x => !tested.ContainsKey(x.c))
            .Select(x => $"{x.m}: {x.c}")
            .ToList();
        Assert.True(missing.Count == 0, $"criteria of closed milestones without a test: {string.Join(", ", missing)}");
    }

    [Fact]
    public void RNF_009_every_criterion_is_in_the_exit_of_a_milestone()
    {
        var planned = MilestoneCriteria().Values.SelectMany(s => s).ToHashSet(StringComparer.Ordinal);
        var unplanned = SpecifiedCriteria().Where(c => !planned.Contains(c)).Order(StringComparer.Ordinal).ToList();
        Assert.True(unplanned.Count == 0, $"criteria in no milestone exit (DEC-84): {string.Join(", ", unplanned)}");
    }

    [Fact]
    public void RNF_009_milestone_exits_cite_only_existing_criteria()
    {
        var specified = SpecifiedCriteria();
        var unknown = MilestoneCriteria().SelectMany(m => m.Value.Where(c => !specified.Contains(c)).Select(c => $"{m.Key}: {c}")).ToList();
        Assert.True(unknown.Count == 0, $"the Delivery plan cites criteria that are not in the specification: {string.Join(", ", unknown)}");
    }

    [Theory]
    [InlineData("CA-001.1 a 6", 6)]
    [InlineData("CA-011.1 a CA-011.6", 6)]
    [InlineData("CA-012.1 (credencial revogada), CA-018.3", 2)]
    public void RNF_009_criterion_ranges_expand(string text, int count) => Assert.Equal(count, Expand(text).Count);
}
