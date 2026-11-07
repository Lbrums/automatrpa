using System.Text.Json;
using System.Xml.Linq;

namespace AutomatRpa.Architecture.Tests;

/// <summary>Reads the repository: the module rules in eng/modules.json and the projects under src/.</summary>
internal static class RepositoryLayout
{
    public static string Root { get; } = FindRoot();

    static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AutomatRpa.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("repository root (AutomatRpa.slnx) not found");
    }

    public sealed record ModuleRule(string Kind, IReadOnlyList<string> Allows);

    public static IReadOnlyDictionary<string, ModuleRule> Rules()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "eng", "modules.json")));
        var result = new Dictionary<string, ModuleRule>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.GetProperty("projects").EnumerateObject())
        {
            var allows = p.Value.GetProperty("allows").EnumerateArray().Select(a => a.GetString()!).ToList();
            result[p.Name] = new ModuleRule(p.Value.GetProperty("kind").GetString()!, allows);
        }

        return result;
    }

    /// <summary>Every product project under src/, with the projects it references.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> SourceProjects()
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var csproj in Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            var refs = XDocument.Load(csproj).Descendants("ProjectReference")
                .Select(r => Path.GetFileNameWithoutExtension(r.Attribute("Include")!.Value.Replace('\\', '/')))
                .ToList();
            result[Path.GetFileNameWithoutExtension(csproj)] = refs;
        }

        return result;
    }
}
