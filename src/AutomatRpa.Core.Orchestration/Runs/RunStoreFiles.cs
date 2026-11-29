using System.Security.Cryptography;
using System.Text;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Runs;

/// <summary>Size limits of the files of an attempt (RF-010, Q-AG.1), configurable by installation and sent to the
/// agent in the Welcome.</summary>
public sealed record AttemptFileLimits
{
    /// <summary>Largest single file, default 1 GiB.</summary>
    public long MaxFileBytes { get; init; } = 1L << 30;

    /// <summary>All the files of one attempt together, default 1 GiB.</summary>
    public long MaxAttemptBytes { get; init; } = 1L << 30;

    /// <summary>Everything in the directory of one run together (its <c>run.db</c>, artifacts and staged files),
    /// default 10 GiB; 0 turns it off (RF-010, P-05, provisional DEC-147). A file that would take the run over it is
    /// refused as too large, so one run cannot fill the core's disk.</summary>
    public long MaxRunBytes { get; init; } = 10L << 30;
}

/// <summary>Where an attempt's files wait in its run's directory (Data model, section 7):
/// <c>attempt-files/&lt;attempt&gt;/&lt;hash of the path&gt;.&lt;sha256&gt;</c>. The name comes from the platform, never from the
/// step (T-09); the content hash in the name is what the result must announce. Accepted results move the files to
/// <c>artifacts/&lt;artifact id&gt;</c> or load them into <c>run.db</c>.</summary>
internal static class AttemptStaging
{
    public const string Folder = "attempt-files";

    public const string ArtifactsFolder = "artifacts";

    public static string Directory(string runDirectory, string attemptId) =>
        Path.Combine(runDirectory, Folder, Guid.TryParse(attemptId, out var id) ? id.ToString("N") : throw new ArgumentException("an attempt id is a UUID", nameof(attemptId)));

    public static string PathKey(string relativePath) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(relativePath)))[..32];

    public static string File(string runDirectory, string attemptId, string relativePath, string sha256) =>
        Path.Combine(Directory(runDirectory, attemptId), PathKey(relativePath) + "." + sha256);

    /// <summary>The artifact id of a file of an attempt: derived from both, so a result recorded again after a crash
    /// finds the artifact it already registered (Data model D3, ADR-007 rule 7).</summary>
    public static string ArtifactId(string attemptId, string relativePath)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("automatrpa-artifact-v1\n" + attemptId + "\n" + relativePath)).AsSpan(0, 16).ToArray();
        // A version 8 UUID (RFC 9562): the bits say it is derived, not random nor time ordered.
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return new Guid(bytes, bigEndian: true).ToString();
    }

    public static string ArtifactFile(string runDirectory, string artifactId) => Path.Combine(runDirectory, ArtifactsFolder, artifactId);

    public static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}

/// <summary><see cref="IAttemptFileStore"/> in the run directory of the attempt's run (RF-010, CA-010.3). A file is
/// written to a temporary name, checked against its announced size and SHA-256 and only then renamed to its staged
/// name; a crash leaves at most a temporary file. Nothing commits in the platform database: the result does.</summary>
public sealed class RunStoreFiles(SqliteConnection connection, RunDataRoot data, AttemptFileLimits? limits = null) : IAttemptFileStore
{
    /// <summary>The file of a stored artifact in its run's directory; the name is the platform's id, never the step's.</summary>
    public static string ArtifactFile(string runDirectory, string artifactId) =>
        Guid.TryParse(artifactId, out _) ? AttemptStaging.ArtifactFile(runDirectory, artifactId) : throw new ArgumentException("an artifact id is a UUID", nameof(artifactId));

    private readonly AttemptFileLimits limits = limits ?? new AttemptFileLimits();

    /// <inheritdoc />
    public async Task<AttemptFileStatus> PutAsync(
        AttemptKey attempt, string relativePath, long sizeBytes, string sha256, IAsyncEnumerable<ReadOnlyMemory<byte>> content, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!AttemptFilePaths.IsValid(relativePath) || !AttemptStaging.IsSha256(sha256) || sizeBytes < 0)
        {
            return AttemptFileStatus.Invalid;
        }

        if (sizeBytes > limits.MaxFileBytes)
        {
            return AttemptFileStatus.TooLarge;
        }

        var runDirectory = RunDirectory(attempt);
        if (runDirectory is null)
        {
            return AttemptFileStatus.Stale;
        }

        var folder = AttemptStaging.Directory(runDirectory, attempt.AttemptId);
        System.IO.Directory.CreateDirectory(folder);
        var key = AttemptStaging.PathKey(relativePath);
        var others = System.IO.Directory.EnumerateFiles(folder)
            .Where(f => !Path.GetFileName(f).StartsWith(key + ".", StringComparison.Ordinal) && !f.EndsWith(".part", StringComparison.Ordinal))
            .Sum(f => new FileInfo(f).Length);
        if (others + sizeBytes > limits.MaxAttemptBytes)
        {
            return AttemptFileStatus.TooLarge;
        }

        if (limits.MaxRunBytes > 0 && RunBytes(runDirectory, folder, key) + sizeBytes > limits.MaxRunBytes)
        {
            return AttemptFileStatus.TooLarge;
        }

        var temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            long written = 0;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await using (file.ConfigureAwait(false))
                {
                    await foreach (var piece in content.WithCancellation(cancellation).ConfigureAwait(false))
                    {
                        written += piece.Length;
                        if (written > sizeBytes)
                        {
                            return AttemptFileStatus.Invalid;
                        }

                        hash.AppendData(piece.Span);
                        await file.WriteAsync(piece, cancellation).ConfigureAwait(false);
                    }

                    await file.FlushAsync(cancellation).ConfigureAwait(false);
                    file.Flush(flushToDisk: true);
                }

                if (written != sizeBytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != sha256)
                {
                    return AttemptFileStatus.Invalid;
                }
            }

            // The earlier copies of the same path (another content) go: the result names one.
            foreach (var old in System.IO.Directory.EnumerateFiles(folder, key + ".*"))
            {
                System.IO.File.Delete(old);
            }

            System.IO.File.Move(temporary, AttemptStaging.File(runDirectory, attempt.AttemptId, relativePath, sha256), overwrite: true);
            return AttemptFileStatus.Accepted;
        }
        finally
        {
            if (System.IO.File.Exists(temporary))
            {
                System.IO.File.Delete(temporary);
            }
        }
    }

    /// <summary>The bytes in a run's directory, leaving out the earlier copies of the path being written (they go
    /// when it is accepted) and the temporary files of writes in progress.</summary>
    private static long RunBytes(string runDirectory, string folder, string key)
    {
        long total = 0;
        foreach (var file in new DirectoryInfo(runDirectory).EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        }))
        {
            if (file.Name.EndsWith(".part", StringComparison.Ordinal)
                || (string.Equals(file.DirectoryName, folder, StringComparison.Ordinal) && file.Name.StartsWith(key + ".", StringComparison.Ordinal)))
            {
                continue;
            }

            try
            {
                total += file.Length;
            }
            catch (FileNotFoundException)
            {
                // Removed while walked.
            }
        }

        return total;
    }

    private string? RunDirectory(AttemptKey attempt)
    {
        // The connection is shared with the agent sessions: one command at a time.
        lock (PlatformDatabase.Gate(connection))
        {
            return RunDirectoryLocked(attempt);
        }
    }

    private string? RunDirectoryLocked(AttemptKey attempt)
    {
        using var find = connection.CreateCommand();
        find.CommandText = """
            SELECT r.store_path FROM attempts a JOIN step_runs s ON s.id = a.step_run_id JOIN runs r ON r.id = s.run_id
            WHERE a.id = @id AND a.dispatch_seq = @seq;
            """;
        find.Parameters.AddWithValue("@id", attempt.AttemptId);
        find.Parameters.AddWithValue("@seq", (long)attempt.DispatchSeq);
        return find.ExecuteScalar() is string storePath ? data.RunDirectory(storePath) : null;
    }
}
