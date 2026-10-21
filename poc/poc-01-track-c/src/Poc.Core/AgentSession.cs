using System.Threading.Channels;
using Automatos.Poc.Protocol.V1;

namespace Automatos.Poc.Core;

public readonly record struct AttemptKey(string RunId, string StepKey, long Attempt)
{
    public static AttemptKey From(AttemptRef r) => new(r.RunId, r.StepKey, r.Attempt);
    public AttemptRef ToRef() => new() { RunId = RunId, StepKey = StepKey, Attempt = (uint)Attempt };
}

// One connected agent stream. Only the stream's writer task writes to the
// gRPC response; everyone else enqueues into Outgoing.
public sealed class AgentSession(string agentId, string incarnationId, int slots)
{
    private long _lastHeartbeatMs;
    private long _lastInFlightAtMs;
    private volatile HashSet<AttemptKey> _lastInFlight = [];

    public string AgentId { get; } = agentId;
    public string IncarnationId { get; } = incarnationId;
    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public int Slots { get; } = slots;
    public Channel<CoreMessage> Outgoing { get; } = Channel.CreateUnbounded<CoreMessage>(new UnboundedChannelOptions { SingleReader = true });
    public CancellationTokenSource Closing { get; } = new();
    public bool IsClosed => Closing.IsCancellationRequested;

    public long LastHeartbeatMs => Interlocked.Read(ref _lastHeartbeatMs);
    public long LastInFlightAtMs => Interlocked.Read(ref _lastInFlightAtMs);
    public IReadOnlySet<AttemptKey> LastInFlight => _lastInFlight;

    public void OnAlive(long nowMs, IEnumerable<AttemptRef> inFlight)
    {
        _lastInFlight = inFlight.Select(AttemptKey.From).ToHashSet();
        Interlocked.Exchange(ref _lastInFlightAtMs, nowMs);
        Interlocked.Exchange(ref _lastHeartbeatMs, nowMs);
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
