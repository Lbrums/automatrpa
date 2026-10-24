using System.Threading.Channels;
using Automatos.Poc.Protocol.V1;

namespace Automatos.Poc.Core;

public readonly record struct AttemptKey(string RunId, string StepKey, long Attempt)
{
    public static AttemptKey From(AttemptRef r) => new(r.RunId, r.StepKey, r.Attempt);
    public AttemptRef ToRef() => new() { RunId = RunId, StepKey = StepKey, Attempt = (uint)Attempt };
}

public sealed record AliveReport(HashSet<AttemptKey> InFlight, ulong LastDispatchSeq);

// One connected agent stream. Only the stream's writer task writes to the
// gRPC response; everyone else enqueues into Outgoing.
public sealed class AgentSession(string agentId, string incarnationId, int slots)
{
    private long _lastHeartbeatMs;
    private volatile AliveReport _last = new([], 0);
    // Engine thread only: dispatch sequence number of each attempt dispatched
    // on this session.
    private readonly Dictionary<AttemptKey, ulong> _dispatchSeq = new();
    private ulong _nextDispatchSeq;

    public string AgentId { get; } = agentId;
    public string IncarnationId { get; } = incarnationId;
    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public int Slots { get; } = slots;
    public Channel<CoreMessage> Outgoing { get; } = Channel.CreateUnbounded<CoreMessage>(new UnboundedChannelOptions { SingleReader = true });
    public CancellationTokenSource Closing { get; } = new();
    public bool IsClosed => Closing.IsCancellationRequested;

    public long LastHeartbeatMs => Interlocked.Read(ref _lastHeartbeatMs);
    // In-flight list of the latest heartbeat (or Hello) together with the
    // highest dispatch the agent had processed when it built that list.
    public AliveReport LastReport => _last;

    public void OnAlive(long nowMs, IEnumerable<AttemptRef> inFlight, ulong lastDispatchSeq)
    {
        _last = new AliveReport(inFlight.Select(AttemptKey.From).ToHashSet(), lastDispatchSeq);
        Interlocked.Exchange(ref _lastHeartbeatMs, nowMs);
    }

    // Engine thread only.
    public ulong NextDispatchSeq(AttemptKey k) => _dispatchSeq[k] = ++_nextDispatchSeq;

    // 0 for attempts the agent reported in its Hello (not dispatched on this
    // session): any report proves the agent knows them.
    public ulong DispatchSeqOf(AttemptKey k) => _dispatchSeq.GetValueOrDefault(k);

    public void ForgetDispatches(IReadOnlySet<AttemptKey> running)
    {
        foreach (var k in _dispatchSeq.Keys.Where(k => !running.Contains(k)).ToList()) _dispatchSeq.Remove(k);
    }

    public void Send(CoreMessage m)
    {
        if (!IsClosed) Outgoing.Writer.TryWrite(m);
    }

    public void Close()
    {
        try { Closing.Cancel(); } catch (ObjectDisposedException) { }
        Outgoing.Writer.TryComplete();
    }
}
