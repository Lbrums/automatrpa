using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Flow.Schemas;

namespace AutomatRpa.Core.Host;

/// <summary>The initial catalog the core ships (DEC-116, provisional; RF-013 and RF-014, part): standard step
/// types read from <c>catalog/&lt;name&gt;/&lt;version&gt;/</c> next to the executable, with the Python step SDK
/// of <c>catalog/_sdk</c> added under <c>sdk/</c>, published with origin <c>standard</c> into every environment
/// when the core starts operating. Publishing is idempotent; a version already there with another content is never
/// replaced (versions are immutable), only reported. A manifest that does not pass <c>step-type/v1</c>, or whose
/// name or version differs from its folder, is skipped and reported.</summary>
public static class InitialCatalog
{
    /// <summary>The folder of the SDK files the build copies, inside the catalog folder.</summary>
    public const string SdkFolder = "_sdk";

    /// <summary>Publishes the catalog of <paramref name="root"/> into <paramref name="environments"/>; returns
    /// the <c>name@version</c> of what is in force afterwards.</summary>
    public static IReadOnlyList<string> Publish(string root, StepTypeStore store, IReadOnlyCollection<string> environments, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(environments);
        ArgumentNullException.ThrowIfNull(log);
        if (!Directory.Exists(root))
        {
            return [];
        }

        var sdk = Files(Path.Combine(root, SdkFolder), "sdk/");
        var validator = SchemaCatalog.Default.Validator(SchemaCatalog.StepTypeV1);
        var published = new List<string>();
        foreach (var manifestFile in Directory.EnumerateFiles(root, "manifest.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var folder = Path.GetDirectoryName(manifestFile)!;
            var version = Path.GetFileName(folder);
            var name = Path.GetFileName(Path.GetDirectoryName(folder)!);
            if (name.StartsWith('_') || Path.GetRelativePath(root, folder).Split(Path.DirectorySeparatorChar).Length != 2)
            {
                continue;
            }

            var text = File.ReadAllText(manifestFile);
            var manifest = JsonNode.Parse(text);
            if (validator.Validate(manifest).Count > 0 || (string?)manifest!["name"] != name || (string?)manifest["version"] != version)
            {
                log($"the initial catalog's {name}/{version} is not a valid step-type/v1 manifest of that name and version: skipped");
                continue;
            }

            var files = Files(folder, string.Empty);
            files.Remove("manifest.json");
            foreach (var (path, bytes) in sdk)
            {
                files.TryAdd(path, bytes);
            }

            var refused = false;
            foreach (var environment in environments)
            {
                try
                {
                    store.Publish(environment, text, files, "standard", AuditActor.Core);
                }
                catch (InvalidOperationException)
                {
                    log($"{name}@{version} exists in environment {environment} with another content: the installed one stays (versions never change)");
                }
                catch (AutomatRpa.Core.Catalog.Libraries.CatalogRefusedException missing)
                {
                    // A standard step type waits for its libraries: it is published at a start after an administrator
                    // homologates them (RF-024, CA-024.2).
                    log($"{name}@{version} is not published: the catalog lacks {string.Join(", ", missing.Missing)}");
                    refused = true;
                    break;
                }
            }

            if (!refused)
            {
                published.Add($"{name}@{version}");
            }
        }

        return published;
    }

    private static Dictionary<string, byte[]> Files(string folder, string prefix)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (!Directory.Exists(folder))
        {
            return files;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains("__pycache__", StringComparison.Ordinal) || relative.EndsWith(".pyc", StringComparison.Ordinal))
            {
                continue;
            }

            files[prefix + relative] = File.ReadAllBytes(file);
        }

        return files;
    }
}
