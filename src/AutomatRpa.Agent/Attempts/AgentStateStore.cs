using System.Globalization;
using AutomatRpa.Protocol.Agent.V1;
using Google.Protobuf;

namespace AutomatRpa.Agent.Attempts;

/// <summary>What the agent keeps on its own disk across restarts (ADR-007 rules 7 and 8). It never reaches the
/// platform database (AP-04):
/// <list type="bullet">
/// <item>the outbox: each final result, written before it is sent and removed only after the core answers
/// (rule 7, CA-009.5), with the files it names (RF-010) in a folder next to it, so a restart uploads them
/// again;</item>
/// <item>the highest dispatch sequence processed, written before a process starts, so that after a restart the
/// core can tell which of its attempts this agent no longer has (rule 8).</item>
/// </list>
/// Every write is a new file flushed to disk and then renamed over the old one, so a crash leaves either the old or
/// the new content.</summary>
public sealed class AgentStateStore
{
    private const string LastSeqFile = "last_dispatch_seq";
    private const string OutboxFolder = "outbox";

    private readonly string outbox;
    private readonly string lastSeq;
    private readonly Lock gate = new();

    /// <summary>Opens the store in <paramref name="directory"/>, creating it when needed.</summary>
    public AgentStateStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        outbox = Path.Combine(directory, OutboxFolder);
        lastSeq = Path.Combine(directory, LastSeqFile);
        Directory.CreateDirectory(outbox);

        // Files whose result was never written (a crash between the two) or was dropped have nothing to go with.
        foreach (var files in Directory.EnumerateDirectories(outbox, "*.files"))
        {
            if (!File.Exists(Path.ChangeExtension(files, ".result")))
            {
                Directory.Delete(files, recursive: true);
            }
        }
    }

    /// <summary>The highest dispatch sequence processed, or 0.</summary>
    public ulong LastDispatchSeq
    {
        get
        {
            lock (gate)
            {
                return File.Exists(lastSeq) && ulong.TryParse(File.ReadAllText(lastSeq), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
            }
        }
    }

    /// <summary>Records that the dispatch <paramref name="seq"/> was processed; never goes back.</summary>
    public void Processed(ulong seq)
    {
        lock (gate)
        {
            if (seq > LastDispatchSeq)
            {
                Write(lastSeq, System.Text.Encoding.ASCII.GetBytes(seq.ToString(CultureInfo.InvariantCulture)));
            }
        }
    }

    /// <summary>Keeps <paramref name="result"/> until the core answers it, with the staged files it names, which move
    /// into the outbox first: a result on disk always has its files.</summary>
    /// <param name="result">The result.</param>
    /// <param name="filesDirectory">The folder of its staged files, or null when it names none; a result written again
    /// without files drops the ones it had.</param>
    public void Keep(StepResult result, string? filesDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (gate)
        {
            var path = OutboxPath(result.ResultId);
            var files = Path.ChangeExtension(path, ".files");
            if (filesDirectory is not null && Path.GetFullPath(filesDirectory) != Path.GetFullPath(files))
            {
                if (Directory.Exists(files))
                {
                    Directory.Delete(files, recursive: true);
                }

                Directory.Move(filesDirectory, files);
            }
            else if (filesDirectory is null && Directory.Exists(files))
            {
                Directory.Delete(files, recursive: true);
            }

            Write(path, result.ToByteArray());
        }
    }

    /// <summary>The folder of the files a kept result names, or null when it has none.</summary>
    public string? FilesOf(string resultId)
    {
        lock (gate)
        {
            var files = Path.ChangeExtension(OutboxPath(resultId), ".files");
            return Directory.Exists(files) ? files : null;
        }
    }

    /// <summary>Drops the result the core answered (accepted, duplicate or stale).</summary>
    public void Drop(string resultId)
    {
        lock (gate)
        {
            var path = OutboxPath(resultId);
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            var files = Path.ChangeExtension(path, ".files");
            if (Directory.Exists(files))
            {
                Directory.Delete(files, recursive: true);
            }
        }
    }

    /// <summary>The results still waiting for an answer, oldest first.</summary>
    public IReadOnlyList<StepResult> Pending()
    {
        lock (gate)
        {
            return [.. Directory.EnumerateFiles(outbox, "*.result")
                .Select(f => (File: f, Written: File.GetLastWriteTimeUtc(f)))
                .OrderBy(f => f.Written).ThenBy(f => f.File, StringComparer.Ordinal)
                .Select(f => StepResult.Parser.ParseFrom(File.ReadAllBytes(f.File)))];
        }
    }

    /// <summary>The result id is the agent's own UUID, but it is still checked before it names a file.</summary>
    private string OutboxPath(string resultId)
    {
        if (!Guid.TryParse(resultId, out var id))
        {
            throw new ArgumentException("a result id is a UUID", nameof(resultId));
        }

        return Path.Combine(outbox, id.ToString("N") + ".result");
    }

    private static void Write(string path, byte[] content)
    {
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(content);
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
