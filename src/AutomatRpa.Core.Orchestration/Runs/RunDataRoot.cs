namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>The data folder of the installation, under which each run has its directory
/// (<c>runs/&lt;yyyy&gt;/&lt;mm&gt;/&lt;run id&gt;</c>, recorded in <c>runs.store_path</c>; Data model, section 7). Only the core
/// writes there (AP-04).</summary>
public sealed class RunDataRoot
{
    /// <summary>Uses <paramref name="directory"/> as the data folder.</summary>
    public RunDataRoot(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = Path.GetFullPath(directory);
    }

    /// <summary>The absolute data folder.</summary>
    public string Directory { get; }

    /// <summary>The absolute directory of a run from its recorded store path, which the platform generated.
    /// A path that would leave the data folder is refused.</summary>
    public string RunDirectory(string storePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storePath);
        var full = Path.GetFullPath(Path.Combine(Directory, storePath));
        var prefix = Directory.EndsWith(Path.DirectorySeparatorChar) ? Directory : Directory + Path.DirectorySeparatorChar;
        if (Path.IsPathRooted(storePath) || !full.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("the store path leaves the data folder", nameof(storePath));
        }

        return full;
    }
}
