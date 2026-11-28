using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AutomatRpa.Abstractions.StepTypes;

/// <summary>One file of a step type version (<c>step_type_files</c>, DEC-79).</summary>
/// <param name="Path">Relative path with forward slashes, no <c>..</c>.</param>
/// <param name="Sha256">Lowercase hex of the SHA-256 of the bytes.</param>
/// <param name="SizeBytes">The size.</param>
public sealed record StepTypeFile(string Path, string Sha256, long SizeBytes);

/// <summary>A step type version as the core hands it to an agent (agent protocol, <c>StepTypeFiles</c>).</summary>
/// <param name="Name">The step type, such as <c>http.request</c>.</param>
/// <param name="Version">The exact version.</param>
/// <param name="ContentHash">The content hash, see <see cref="StepTypeContent.Hash"/>.</param>
/// <param name="ManifestJson">The manifest as stored.</param>
/// <param name="Files">The files.</param>
public sealed record StepTypeListing(string Name, string Version, string ContentHash, string ManifestJson, IReadOnlyList<StepTypeFile> Files);

/// <summary>The step type files the catalog module offers to the agent channel (RF-024, DEC-88). Each call is
/// scoped to the environment of the agent that asks: an agent never reads a step type of another environment
/// (RF-026).</summary>
public interface IStepTypeFiles
{
    /// <summary>The listing of a version, or null when the environment has no such version.</summary>
    StepTypeListing? Listing(string environmentId, string name, string version);

    /// <summary>Opens a file of a version for reading, or null when the version or the file does not exist. The
    /// caller disposes the stream.</summary>
    (Stream Content, StepTypeFile File)? Open(string environmentId, string name, string version, string path);
}

/// <summary>A file of the homologated catalog that a step type version needs on the agent (RF-024).</summary>
/// <param name="Kind"><c>library</c> (a wheel) or <c>python</c> (an interpreter archive).</param>
/// <param name="Name">The normalized project name, or the interpreter's name.</param>
/// <param name="Version">The exact version.</param>
/// <param name="Sha256">Lowercase hex of the SHA-256 of the bytes, the catalog entry's hash.</param>
/// <param name="SizeBytes">The size.</param>
public sealed record StepTypeLibrary(string Kind, string Name, string Version, string Sha256, long SizeBytes);

/// <summary>The catalog files the catalog module offers to the agent channel (RF-024, CA-024.3), scoped like
/// <see cref="IStepTypeFiles"/> to the environment of the agent that asks.</summary>
public interface IStepTypeLibraries
{
    /// <summary>What a version needs from the catalog: its libraries with their whole closure (CA-024.7) and
    /// its interpreter when the catalog holds one; null when the environment has no such version.</summary>
    IReadOnlyList<StepTypeLibrary>? Libraries(string environmentId, string name, string version);

    /// <summary>Opens one of those files, checked against its hash (CA-024.4), or null when the version does not
    /// need it. The caller disposes the stream.</summary>
    /// <exception cref="InvalidDataException">The stored bytes no longer match the hash: they are not served.</exception>
    (Stream Content, StepTypeLibrary Library)? OpenLibrary(string environmentId, string name, string version, string sha256);
}

/// <summary>The identity of the content of a step type version (<c>step_type_versions.content_hash</c>, DEC-79):
/// computed the same way by the core at publication and by the agent before use (CA-024.4), so a manifest or a
/// file list that differs from the published one is refused.</summary>
public static class StepTypeContent
{
    /// <summary><c>sha256:</c> and the lowercase hex of the SHA-256 of these UTF-8 lines, each ended by a line
    /// feed: <c>automatrpa-step-type-content-v1</c>; <c>manifest</c>, a tab and the SHA-256 of the manifest text;
    /// then one line per file in ordinal order of the path: the path, a tab, the file's SHA-256, a tab and its
    /// size in bytes.</summary>
    public static string Hash(string manifestJson, IEnumerable<StepTypeFile> files)
    {
        ArgumentNullException.ThrowIfNull(manifestJson);
        ArgumentNullException.ThrowIfNull(files);
        var text = new StringBuilder("automatrpa-step-type-content-v1\n");
        text.Append("manifest\t").Append(Sha256(Encoding.UTF8.GetBytes(manifestJson))).Append('\n');
        foreach (var file in files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            text.Append(file.Path).Append('\t').Append(file.Sha256).Append('\t').Append(file.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return "sha256:" + Sha256(Encoding.UTF8.GetBytes(text.ToString()));
    }

    /// <summary>Lowercase hex of the SHA-256 of <paramref name="bytes"/>.</summary>
    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Why <paramref name="path"/> is not a file path of a step type, or null: relative, forward
    /// slashes, no empty, <c>.</c> or <c>..</c> segment, no drive or stream separator, no control character, no
    /// name Windows reserves, at most 240 characters.</summary>
    public static string? PathProblem(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 240)
        {
            return "a file path has 1 to 240 characters";
        }

        if (path.StartsWith('/') || path.Contains('\\', StringComparison.Ordinal) || path.Contains(':', StringComparison.Ordinal))
        {
            return "a file path is relative, with forward slashes";
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ')
                || segment.Any(c => char.IsControl(c) || c is '<' or '>' or '"' or '|' or '?' or '*'))
            {
                return "a file path has no empty, '.' or '..' segment and no character Windows refuses";
            }

            var stem = segment.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && stem[3] is >= '1' and <= '9' && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))))
            {
                return "a file path has no device name of Windows";
            }
        }

        return null;
    }
}
