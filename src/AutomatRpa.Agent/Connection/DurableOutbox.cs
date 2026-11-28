using Google.Protobuf;

namespace AutomatRpa.Agent.Connection;

/// <summary>Messages the core must acknowledge, kept in a folder of the agent's state, one file per message named
/// by its UUID, written whole before they are sent and removed at the acknowledgement, so they survive an agent
/// restart and a core that is away (DEC-97, DEC-143).</summary>
/// <typeparam name="T">The protocol message.</typeparam>
public sealed class DurableOutbox<T>
    where T : IMessage<T>
{
    private readonly string folder;
    private readonly string extension;
    private readonly MessageParser<T> parser;
    private readonly Lock gate = new();

    /// <param name="folder">The outbox's folder, created when missing.</param>
    /// <param name="extension">The extension of its files, such as <c>.audit</c>.</param>
    /// <param name="parser">The message's parser.</param>
    public DurableOutbox(string folder, string extension, MessageParser<T> parser)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);
        this.folder = Directory.CreateDirectory(folder).FullName;
        this.extension = extension;
        this.parser = parser ?? throw new ArgumentNullException(nameof(parser));
    }

    /// <summary>The messages not acknowledged yet, oldest first.</summary>
    public IReadOnlyList<T> Pending()
    {
        lock (gate)
        {
            return [.. Directory.EnumerateFiles(folder, "*" + extension)
                .Select(f => (File: f, Written: File.GetLastWriteTimeUtc(f)))
                .OrderBy(f => f.Written).ThenBy(f => f.File, StringComparer.Ordinal)
                .Select(f => parser.ParseFrom(File.ReadAllBytes(f.File)))];
        }
    }

    /// <summary>How many messages wait.</summary>
    public int Count
    {
        get
        {
            lock (gate)
            {
                return Directory.EnumerateFiles(folder, "*" + extension).Count();
            }
        }
    }

    /// <summary>Writes <paramref name="message"/>, named <paramref name="id"/>, to disk.</summary>
    public void Add(string id, T message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var path = PathOf(id) ?? throw new ArgumentException("a message id is a UUID", nameof(id));
        lock (gate)
        {
            var temporary = path + ".tmp";
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(message.ToByteArray());
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
    }

    /// <summary>The core acknowledged <paramref name="id"/>: it leaves the outbox. An id that is not a UUID names
    /// nothing.</summary>
    public void Remove(string id)
    {
        if (PathOf(id) is not { } path)
        {
            return;
        }

        lock (gate)
        {
            File.Delete(path);
        }
    }

    // The id is the agent's own UUID, but it is still checked before it names a file.
    private string? PathOf(string id) => Guid.TryParse(id, out var guid) ? Path.Combine(folder, guid.ToString("N") + extension) : null;
}
