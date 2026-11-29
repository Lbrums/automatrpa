namespace AutomatRpa.Architecture.Tests;

/// <summary>RNF-012 (provisional DEC-150): the release build is reproducible. The logging source generator writes
/// the classes that declare <c>[LoggerMessage]</c> in an order that changes between compilations, so an assembly
/// with two such classes differs from one build to the next; each module keeps its log messages in one file and
/// one class.</summary>
public class ReproducibleBuildTests
{
    [Fact]
    public void RNF_012_each_module_declares_its_generated_log_messages_in_one_file()
    {
        var offenders = new List<string>();
        foreach (var (project, _) in RepositoryLayout.SourceProjects())
        {
            var dir = Path.Combine(RepositoryLayout.Root, "src", project);
            var files = Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                .Where(f => File.ReadAllText(f).Contains("[LoggerMessage", StringComparison.Ordinal))
                .Select(f => Path.GetRelativePath(RepositoryLayout.Root, f))
                .Order(StringComparer.Ordinal)
                .ToList();
            if (files.Count > 1)
            {
                offenders.Add($"{project}: {string.Join(", ", files)}");
            }
        }

        Assert.True(offenders.Count == 0, $"[LoggerMessage] declared in more than one file of a module: {string.Join("; ", offenders)}");
    }
}
