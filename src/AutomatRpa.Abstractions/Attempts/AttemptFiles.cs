namespace AutomatRpa.Abstractions.Attempts;

/// <summary>The rule of a path inside an attempt directory (values/v1 <c>relativePath</c>, DEC-89, T-09): relative,
/// forward slashes, at most 512 characters, and every segment starts with a letter, digit, underscore or hyphen and
/// holds only those and dots. So <c>.</c>, <c>..</c>, hidden names, absolute paths and drive letters are impossible.
/// The SDK checks it, the agent checks it again before it reads a file, and the core checks it before it stores one.
/// Checked character by character, never with a regular expression (ADR-011: .NET <c>$</c> accepts a final newline).</summary>
public static class AttemptFilePaths
{
    /// <summary>The longest path accepted.</summary>
    public const int MaxLength = 512;

    /// <summary>Whether <paramref name="path"/> follows the rule.</summary>
    public static bool IsValid(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxLength)
        {
            return false;
        }

        var segmentStart = true;
        foreach (var c in path)
        {
            if (c == '/')
            {
                if (segmentStart)
                {
                    return false;
                }

                segmentStart = true;
                continue;
            }

            var plain = c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-';
            if (!plain && !(c == '.' && !segmentStart))
            {
                return false;
            }

            segmentStart = false;
        }

        return !segmentStart;
    }
}

/// <summary>How the core answered an uploaded attempt file.</summary>
public enum AttemptFileStatus
{
    /// <summary>Stored, replacing any earlier copy of the same path.</summary>
    Accepted,

    /// <summary>The attempt is not the current one of the agent (ADR-007 rule 6): nothing was stored.</summary>
    Stale,

    /// <summary>The bytes do not match the announced size or SHA-256, or the path breaks the rule: nothing was stored.</summary>
    Invalid,

    /// <summary>The file, or the attempt's files together, go over the installation's limit: nothing was stored.</summary>
    TooLarge,
}

/// <summary>Where the files an attempt uploads wait for its result (RF-010, CA-010.3): a staging folder in the run's
/// directory, which only the core writes (AP-04). The result moves them into the run store and the run's artifacts.</summary>
public interface IAttemptFileStore
{
    /// <summary>Stores one file of <paramref name="attempt"/> under its relative path, from <paramref name="content"/>,
    /// checking the size and the SHA-256 (lowercase hexadecimal) before it replaces an earlier copy. The caller
    /// checked that the attempt is the current one of its agent.</summary>
    Task<AttemptFileStatus> PutAsync(AttemptKey attempt, string relativePath, long sizeBytes, string sha256, IAsyncEnumerable<ReadOnlyMemory<byte>> content,
        CancellationToken cancellation);
}
