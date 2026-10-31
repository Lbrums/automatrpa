using System.Text.Json;
using System.Threading.Channels;

namespace Poc.Events;

/// <summary>
/// One change notice (ADR-009 decision item 3): small, no outputs, parameters or secrets. The payload is
/// serialized once, as single-line JSON, and shared by every stream.
/// </summary>
public sealed class Evt
{
    public long Seq;
    public string Id = "";
    public required string Type;
    public string? Folder;
    public string? Flow;
    public long Run;
    public long? Step;
    public long? Attempt;
    public string? State;
    public long Version;
    public int? Queued;
    public long CommittedUs;
    public byte[] Data = [];

    public static long NowUs() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10;
}

public sealed record Filter(string? Folder, string? Flow, long? Run)
{
    public bool Matches(Evt e) =>
        (Folder is null || e.Folder is null || e.Folder == Folder) &&
        (Flow is null || e.Flow is null || e.Flow == Flow) &&
        (Run is null || e.Run == Run);
}

/// <summary>An open events stream: bounded queue, filter, identity and a close reason.</summary>
public sealed class Subscriber(Identity identity, Filter filter, int capacity)
{
    public Identity Identity { get; } = identity;
    public Filter Filter { get; } = filter;
    public Channel<Evt> Queue { get; } = Channel.CreateBounded<Evt>(new BoundedChannelOptions(capacity) { SingleReader = true, SingleWriter = true });
    public volatile string? CloseReason;

    public void Close(string reason)
    {
        CloseReason ??= reason;
        Queue.Writer.TryComplete();
    }
}

/// <summary>
/// In-process publisher (ADR-009, rules "Distribuição dentro do processo" and "Sequência e recuperação"):
/// epoch-sequence ids, an in-memory buffer bounded by count and age, and fan-out to bounded per-stream queues.
/// Publish is called only after the transaction that stored the change has committed (AP-05).
/// </summary>
public sealed class EventHub(Options options, Permissions permissions)
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    readonly object _lock = new();
    readonly LinkedList<Evt> _buffer = new();
    readonly List<Subscriber> _subs = [];
    long _seq;

    public string Epoch { get; private set; } = NewEpoch();
    public long Published, Overflows, Resets;
    public int Subscribers { get { lock (_lock) return _subs.Count; } }
    public int Buffered { get { lock (_lock) return _buffer.Count; } }
    public string Position { get { lock (_lock) return $"{Epoch}-{_seq}"; } }

    static string NewEpoch() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    public void Publish(IReadOnlyList<Evt> events)
    {
        if (events.Count == 0) return;
        lock (_lock)
        {
            var oldest = DateTime.UtcNow.AddMinutes(-options.BufferMinutes);
            foreach (var e in events)
            {
                e.Seq = ++_seq;
                e.Id = $"{Epoch}-{e.Seq}";
                e.Data = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    type = e.Type, id = e.Id, folder = e.Folder, flow = e.Flow,
                    run = e.Run == 0 ? (long?)null : e.Run, step = e.Step, attempt = e.Attempt,
                    state = e.State, version = e.Version, queued = e.Queued,
                    at = new DateTime(DateTime.UnixEpoch.Ticks + e.CommittedUs * 10, DateTimeKind.Utc),
                    committedUs = e.CommittedUs,
                }, Json);
                _buffer.AddLast(e);
                Published++;
                foreach (var s in _subs)
                {
                    if (s.CloseReason is not null || !s.Filter.Matches(e) || !permissions.CanSee(s.Identity, e.Folder, e.Flow)) continue;
                    if (!s.Queue.Writer.TryWrite(e)) { Overflows++; s.Close("overflow"); }
                }
            }
            while (_buffer.Count > options.BufferEvents) _buffer.RemoveFirst();
            var cut = (oldest.Ticks - DateTime.UnixEpoch.Ticks) / 10;
            while (_buffer.First is { } f && f.Value.CommittedUs < cut) _buffer.RemoveFirst();
        }
    }

    /// <summary>
    /// Registers a stream and returns what precedes the live queue: either the buffered events after
    /// <paramref name="lastEventId"/> or a reset (epoch changed, gap left the buffer, malformed id).
    /// Both happen under the same lock as registration, so nothing falls between replay and live.
    /// </summary>
    public (Subscriber Sub, List<Evt> Replay, string? Reset, string ResetId) Subscribe(Identity identity, Filter filter, string? lastEventId)
    {
        lock (_lock)
        {
            var sub = new Subscriber(identity, filter, options.QueuePerStream);
            _subs.Add(sub);
            var replay = new List<Evt>();
            string? reset = null;
            if (lastEventId is not null)
            {
                var dash = lastEventId.LastIndexOf('-');
                if (dash <= 0 || !long.TryParse(lastEventId[(dash + 1)..], out var last)) reset = "invalid";
                else if (lastEventId[..dash] != Epoch) reset = "epoch";
                else if (last > _seq) reset = "invalid";
                else if (last < _seq && (_buffer.First is null || _buffer.First.Value.Seq > last + 1)) reset = "gap";
                else
                    for (var n = _buffer.Last; n is not null && n.Value.Seq > last; n = n.Previous) replay.Add(n.Value);
                replay.Reverse();
                if (reset is not null) Resets++;
            }
            return (sub, replay, reset, $"{Epoch}-{_seq}");
        }
    }

    public void Unsubscribe(Subscriber sub) { lock (_lock) _subs.Remove(sub); }

    public void CloseWhere(Func<Identity, bool> match, string reason)
    {
        lock (_lock) foreach (var s in _subs) if (match(s.Identity)) s.Close(reason);
    }

    /// <summary>Simulates a core restart for the browser tests: new epoch, empty buffer, every stream closed.</summary>
    public void NewEpochForTest()
    {
        lock (_lock)
        {
            Epoch = NewEpoch(); _seq = 0; _buffer.Clear();
            foreach (var s in _subs) s.Close("restart");
        }
    }
}
