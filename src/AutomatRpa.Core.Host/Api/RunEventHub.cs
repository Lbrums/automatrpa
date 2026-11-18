using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Agents;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>Limits and timings of the real-time channel (ADR-009). The defaults are the approved values of
/// Q-09.4 and Q-09.6 (DEC-76) and of the M3 security contract (DEC-112), except where a remark says it is a
/// proposal.</summary>
public sealed record RunEventOptions
{
    /// <summary>How often the hub reads the new rows of the state history. Proposal: no document fixes it; it
    /// bounds the delay between a commit and its notice, far below the 5 s of CA-015.1.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>The heartbeat comment (Q-09.6: 15 s).</summary>
    public TimeSpan Heartbeat { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Notices kept for a reconnection (Q-09.6: 10 000 events or 10 minutes, whichever comes first).</summary>
    public int BufferCapacity { get; init; } = 10_000;

    /// <summary>The age limit of the buffer (Q-09.6).</summary>
    public TimeSpan BufferAge { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The outgoing queue of one stream (Q-09.6: 1 000 events).</summary>
    public int ClientQueue { get; init; } = 1_000;

    /// <summary>The write deadline of a stream (Q-09.6: 30 s).</summary>
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Open event and log streams per identity, combined (DEC-112: three).</summary>
    public int StreamsPerIdentity { get; init; } = 3;

    /// <summary>Open streams in total (Q-09.6: 200).</summary>
    public int StreamsTotal { get; init; } = 200;

    /// <summary>How often an open stream reads its credential and grants again (api-security.md: at least every
    /// five seconds). Proposal: 2 s.</summary>
    public TimeSpan Revalidate { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>At most one <c>queue.changed</c> per environment in this interval (ADR-009, proposal approved with Q-09.6).</summary>
    public TimeSpan QueueNoticeInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Log batches of at most this interval (Q-09.4: 250 ms).</summary>
    public TimeSpan LogBatch { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Log lines per second per stream (Q-09.4: 500); the rest stays in the stored log.</summary>
    public int LogLinesPerSecond { get; init; } = 500;

    /// <summary>Characters of a log line shown by the stream before it is cut and marked (Q-09.4: 8 KB).</summary>
    public int LogLineDisplay { get; init; } = 8 * 1024;
}

/// <summary>One notice of the channel. <see cref="Data"/> is its single-line JSON (T-09).</summary>
/// <param name="Seq">The sequence in this epoch.</param>
/// <param name="Type">The event type (API specification, section 5).</param>
/// <param name="EnvironmentId">The environment of the resource.</param>
/// <param name="FolderId">The folder of the resource's flow; null for an agent or a queue notice.</param>
/// <param name="FlowId">The flow.</param>
/// <param name="RunId">The run.</param>
/// <param name="Data">The <c>data</c> field.</param>
/// <param name="Published">When the hub published it.</param>
public sealed record EventNotice(long Seq, string Type, string? EnvironmentId, string? FolderId, string? FlowId, string? RunId, string Data, DateTimeOffset Published);

/// <summary>A stream registered with the hub. Dispose it when the stream ends.</summary>
public sealed class EventSubscription : IDisposable
{
    private readonly RunEventHub hub;

    internal EventSubscription(RunEventHub hub, Channel<EventNotice> channel, bool reset, IReadOnlyList<EventNotice> replay, string position)
    {
        this.hub = hub;
        Channel = channel;
        Reset = reset;
        Replay = replay;
        Position = position;
    }

    /// <summary>The client's last event id is of another epoch or no longer in the buffer: it must reload (ADR-009).</summary>
    public bool Reset { get; }

    /// <summary>The buffered notices after the client's last event id.</summary>
    public IReadOnlyList<EventNotice> Replay { get; }

    /// <summary>The position when the subscription began.</summary>
    public string Position { get; }

    /// <summary>The live notices. Completed when the client fell behind and was removed (<see cref="Overflowed"/>).</summary>
    public ChannelReader<EventNotice> Reader => Channel.Reader;

    /// <summary>The queue filled: the hub removed the client, which gets <c>reset</c> and is closed.</summary>
    public bool Overflowed { get; internal set; }

    internal Channel<EventNotice> Channel { get; }

    /// <inheritdoc />
    public void Dispose() => hub.Remove(this);
}

/// <summary>The in-process publisher of the real-time channel (ADR-009, AP-02: no broker). It reads the state
/// history (<c>state_transitions</c>) by increasing id and turns every committed row into a notice, so a notice
/// exists only after its commit and every transition of a run, step run, attempt or agent has one (CA-023.2),
/// whichever module wrote it. Ids are <c>&lt;epoch&gt;-&lt;sequence&gt;</c>; the epoch changes at every start. A bounded
/// buffer serves reconnections; an id of another epoch, or older than the buffer, gets <c>reset</c>. Queue
/// position changes are coalesced into <c>queue.changed</c>, at most once per interval per environment.</summary>
public sealed class RunEventHub : IAsyncDisposable
{
    private readonly SqliteConnection connection;
    private readonly RunQueries queries;
    private readonly Func<Installation?> installation;
    private readonly TimeProvider clock;
    private readonly Lock gate = new();
    private readonly LinkedList<EventNotice> buffer = new();
    private readonly HashSet<EventSubscription> subscribers = [];
    private readonly Dictionary<string, int> streamsByIdentity = new(StringComparer.Ordinal);
    private readonly HashSet<string> logStreams = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> queueEmitted = new(StringComparer.Ordinal);
    private readonly HashSet<string> queuePending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stopping = new();
    private Task? loop;
    private long lastSeq;
    private long lastTransition;
    private int streams;

    private RunEventHub(SqliteConnection connection, Func<Installation?> installation, TimeProvider clock, RunEventOptions options)
    {
        this.connection = connection;
        this.installation = installation;
        this.clock = clock;
        Options = options;
        queries = new RunQueries(connection);
        Epoch = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
    }

    /// <summary>The settings.</summary>
    public RunEventOptions Options { get; }

    /// <summary>This start's epoch: hexadecimal, without hyphens.</summary>
    public string Epoch { get; }

    /// <summary>The id of the last notice published, the <c>position</c> a snapshot returns (ADR-009).</summary>
    public string Position
    {
        get
        {
            lock (gate)
            {
                return Id(lastSeq);
            }
        }
    }

    /// <summary>Opens its own connection to the platform database and starts reading the history from its
    /// current end: what happened before the start is history, served by the API.</summary>
    public static RunEventHub Start(string databasePath, Func<Installation?> installation, TimeProvider? clock = null, RunEventOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentNullException.ThrowIfNull(installation);
        var hub = new RunEventHub(PlatformDatabase.Open(databasePath), installation, clock ?? TimeProvider.System, options ?? new RunEventOptions());
        hub.lastTransition = hub.queries.LastTransitionId();
        hub.loop = Task.Run(() => hub.RunAsync(hub.stopping.Token));
        return hub;
    }

    /// <summary>The id of sequence <paramref name="seq"/> in this epoch.</summary>
    public string Id(long seq) => string.Create(CultureInfo.InvariantCulture, $"{Epoch}-{seq}");

    /// <summary>Registers a stream that resumes after <paramref name="lastEventId"/> (none: live only).</summary>
    public EventSubscription Subscribe(string? lastEventId)
    {
        var channel = Channel.CreateBounded<EventNotice>(new BoundedChannelOptions(Options.ClientQueue)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        lock (gate)
        {
            var reset = false;
            List<EventNotice> replay = [];
            if (!string.IsNullOrEmpty(lastEventId))
            {
                var dash = lastEventId.LastIndexOf('-');
                if (dash <= 0 || lastEventId[..dash] != Epoch
                    || !long.TryParse(lastEventId.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var seq) || seq > lastSeq)
                {
                    reset = true;
                }
                else
                {
                    var oldest = buffer.First?.Value.Seq ?? lastSeq + 1;
                    if (seq < oldest - 1)
                    {
                        reset = true;
                    }
                    else
                    {
                        replay.AddRange(buffer.Where(n => n.Seq > seq));
                    }
                }
            }

            var subscription = new EventSubscription(this, channel, reset, replay, Id(lastSeq));
            subscribers.Add(subscription);
            return subscription;
        }
    }

    /// <summary>Takes a place for a stream of <paramref name="identity"/>; for a log stream, at most one per
    /// identity and attempt (DEC-112). Null when a limit is reached (429 <c>stream.limit</c>).</summary>
    public IDisposable? TryOpenStream(string identity, string? attemptId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        var logKey = attemptId is null ? null : identity + "\n" + attemptId;
        lock (gate)
        {
            var open = streamsByIdentity.GetValueOrDefault(identity);
            if (streams >= Options.StreamsTotal || open >= Options.StreamsPerIdentity || (logKey is not null && logStreams.Contains(logKey)))
            {
                return null;
            }

            streams++;
            streamsByIdentity[identity] = open + 1;
            if (logKey is not null)
            {
                logStreams.Add(logKey);
            }
        }

        return new Lease(this, identity, logKey);
    }

    /// <summary>Publishes a notice to the buffer and to every stream; a stream whose queue is full is removed
    /// and marked to get <c>reset</c> (ADR-009). Internal for the tests of the slow client.</summary>
    internal EventNotice Publish(string type, string? environmentId, string? folderId, string? flowId, string? runId, JsonObject data)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var notice = new EventNotice(++lastSeq, type, environmentId, folderId, flowId, runId, data.ToJsonString(), now);
            buffer.AddLast(notice);
            while (buffer.Count > Options.BufferCapacity || (buffer.First is { } first && now - first.Value.Published > Options.BufferAge))
            {
                buffer.RemoveFirst();
            }

            foreach (var subscriber in subscribers.ToList())
            {
                if (!subscriber.Channel.Writer.TryWrite(notice))
                {
                    subscriber.Overflowed = true;
                    subscribers.Remove(subscriber);
                    subscriber.Channel.Writer.TryComplete();
                }
            }

            return notice;
        }
    }

    internal void Remove(EventSubscription subscription)
    {
        lock (gate)
        {
            subscribers.Remove(subscription);
        }

        subscription.Channel.Writer.TryComplete();
    }

    /// <summary>Reads and publishes the rows committed since the last pass; returns how many.</summary>
    internal int Pass()
    {
        IReadOnlyList<TransitionRow> rows;
        Dictionary<string, AgentEntry> agents;
        lock (PlatformDatabase.Gate(connection))
        {
            rows = queries.TransitionsAfter(lastTransition, 1000);
            agents = rows.Any(r => r.Kind == "agent")
                ? new Dictionary<string, AgentEntry>(AgentDirectory.Of(connection, rows.Where(r => r.Kind == "agent").Select(r => r.EntityId)), StringComparer.Ordinal)
                : [];
        }

        var environments = installation()?.Environments.ToDictionary(e => e.Id, e => e.Name, StringComparer.Ordinal) ?? [];
        foreach (var row in rows)
        {
            lastTransition = row.Id;
            var environmentId = row.Kind == "agent" ? agents.GetValueOrDefault(row.EntityId)?.EnvironmentId : row.EnvironmentId;
            var data = new JsonObject
            {
                ["type"] = Type(row.Kind),
                ["id"] = row.EntityId,
                ["runId"] = row.RunId,
                ["flowId"] = row.FlowId,
                ["folderId"] = row.FolderId,
                ["environment"] = environmentId is null ? null : environments.GetValueOrDefault(environmentId),
                ["from"] = row.From,
                ["to"] = row.To,
                ["at"] = RunRoutes.Time(row.At),
                ["version"] = row.Version,
            };
            Publish(Type(row.Kind), environmentId, row.FolderId, row.FlowId, row.RunId, data);
            if (row.Kind == "run" && environmentId is not null && (row.From is null or "queued" || row.To == "queued"))
            {
                queuePending.Add(environmentId);
            }
        }

        var now = clock.GetUtcNow();
        foreach (var environmentId in queuePending.ToList())
        {
            if (queueEmitted.TryGetValue(environmentId, out var last) && now - last < Options.QueueNoticeInterval)
            {
                continue;
            }

            queuePending.Remove(environmentId);
            queueEmitted[environmentId] = now;
            Publish("queue.changed", environmentId, null, null, null, new JsonObject
            {
                ["type"] = "queue.changed",
                ["environment"] = environments.GetValueOrDefault(environmentId),
                ["at"] = RunRoutes.Time(now.ToUnixTimeMilliseconds()),
            });
        }

        return rows.Count;
    }

    private async Task RunAsync(CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(Options.PollInterval);
        while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
        {
            try
            {
                while (Pass() >= 1000)
                {
                }
            }
            catch (Exception e) when (e is SqliteException or InvalidOperationException or ObjectDisposedException)
            {
                // A busy or failing read (or a connection the core is closing) is tried again at the next tick;
                // the history stays the source of truth, and the hub never fails its owner's disposal.
            }
        }
    }

    private static string Type(string kind) => kind switch
    {
        "run" => "run.state",
        "step_run" => "step.state",
        "attempt" => "attempt.state",
        _ => "agent.state",
    };

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        lock (gate)
        {
            foreach (var subscriber in subscribers)
            {
                subscriber.Channel.Writer.TryComplete();
            }

            subscribers.Clear();
        }

        connection.Dispose();
        stopping.Dispose();
    }

    private sealed class Lease(RunEventHub hub, string identity, string? logKey) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }

            lock (hub.gate)
            {
                hub.streams--;
                if (--hub.streamsByIdentity[identity] == 0)
                {
                    hub.streamsByIdentity.Remove(identity);
                }

                if (logKey is not null)
                {
                    hub.logStreams.Remove(logKey);
                }
            }
        }
    }
}
