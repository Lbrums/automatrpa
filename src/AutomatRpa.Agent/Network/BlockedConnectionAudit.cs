using AutomatRpa.Abstractions.Isolation;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Network;

/// <summary>Sends the core the connections of attempts that the slot rule blocked (RF-029, CA-029.1, DEC-143). It
/// reads the system's records of blocked connections (on Windows, event 5157 of the Security log), keeps those of
/// an attempt's processes, and sends each from a durable outbox like the audit of the administration channel
/// (DEC-97), so a block is audited even when the core is away or the agent restarts. Per attempt it reports the
/// first block of each destination, up to <see cref="PerAttempt"/>: a step that retries does not flood the trail.</summary>
public sealed class BlockedConnectionAudit
{
    /// <summary>The most destinations reported for one attempt.</summary>
    public const int PerAttempt = 20;

    private readonly IBlockedConnectionSource source;
    private readonly AttemptProcesses processes;
    private readonly DurableOutbox<ConnectionBlocked> outbox;
    private readonly TimeProvider clock;
    private readonly TextWriter? log;
    private readonly Lock gate = new();
    private readonly Dictionary<string, HashSet<string>> reported = new(StringComparer.Ordinal);
    private Func<AgentMessage, Task>? send;
    private long position = -1;
    private string? unreadable;

    /// <param name="stateDirectory">The agent's state folder; the outbox is its <c>blocked-outbox</c> folder.</param>
    /// <param name="source">The system's records of blocked connections.</param>
    /// <param name="processes">The processes of the attempts.</param>
    /// <param name="clock">The agent's clock.</param>
    /// <param name="log">The agent's log, which says when the records cannot be read; optional.</param>
    public BlockedConnectionAudit(string stateDirectory, IBlockedConnectionSource source, AttemptProcesses processes, TimeProvider clock, TextWriter? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        this.processes = processes ?? throw new ArgumentNullException(nameof(processes));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        this.log = log;
        outbox = new DurableOutbox<ConnectionBlocked>(Path.Combine(stateDirectory, "blocked-outbox"), ".blocked", ConnectionBlocked.Parser);
    }

    /// <summary>The records the core has not acknowledged yet, oldest first.</summary>
    public IReadOnlyList<ConnectionBlocked> Pending() => outbox.Pending();

    /// <summary>Reads the records written since the last poll and keeps those of attempts; the first poll starts
    /// from the newest record, so what happened before the agent started is not read. Returns how many it kept.</summary>
    public async Task<int> PollAsync()
    {
        IReadOnlyList<BlockedConnection> found;
        try
        {
            if (position < 0)
            {
                position = source.Latest();
                return 0;
            }

            found = source.After(position, 2000);
            Unreadable(null);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Without the records the block still happens (fail closed); only its audit waits (DEC-143).
            Unreadable(e.Message);
            return 0;
        }

        var kept = new List<ConnectionBlocked>();
        foreach (var blocked in found)
        {
            position = Math.Max(position, blocked.RecordId);
            if (processes.Find(blocked.ProcessId, blocked.At) is not { } attempt || !First(attempt.AttemptId, blocked))
            {
                continue;
            }

            var message = new ConnectionBlocked
            {
                RecordId = Guid.NewGuid().ToString(),
                Attempt = attempt,
                AtUnixMs = blocked.At.ToUnixTimeMilliseconds(),
                Destination = blocked.Destination,
                Port = (uint)Math.Clamp(blocked.Port, 0, 65535),
                Protocol = blocked.Protocol,
                Application = blocked.Application,
                ProcessId = (uint)Math.Max(blocked.ProcessId, 0),
            };
            outbox.Add(message.RecordId, message);
            kept.Add(message);
        }

        Func<AgentMessage, Task>? sender;
        lock (gate)
        {
            sender = send;
        }

        foreach (var message in kept)
        {
            if (!await TrySendAsync(sender, message).ConfigureAwait(false))
            {
                break;
            }
        }

        return kept.Count;
    }

    /// <summary>Polls every <paramref name="interval"/> until <paramref name="cancellation"/>.</summary>
    public async Task RunAsync(TimeSpan interval, CancellationToken cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                await PollAsync().ConfigureAwait(false);
                await Task.Delay(interval, clock, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The agent stops.
        }
    }

    /// <summary>A session opened: sends every pending record on it, and the new ones as they come.</summary>
    public async Task OnSessionAsync(Func<AgentMessage, Task> sessionSend)
    {
        ArgumentNullException.ThrowIfNull(sessionSend);
        lock (gate)
        {
            send = sessionSend;
        }

        foreach (var record in Pending())
        {
            if (!await TrySendAsync(sessionSend, record).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>The session ended: records wait in the outbox for the next one.</summary>
    public void OnSessionEnded()
    {
        lock (gate)
        {
            send = null;
        }
    }

    /// <summary>The core recorded <paramref name="ack"/>'s record: it leaves the outbox.</summary>
    public void Acknowledged(ConnectionBlockedAck ack)
    {
        ArgumentNullException.ThrowIfNull(ack);
        outbox.Remove(ack.RecordId);
    }

    // The first block of this destination for the attempt, within the limit of destinations per attempt.
    private bool First(string attemptId, BlockedConnection blocked)
    {
        lock (gate)
        {
            if (!reported.TryGetValue(attemptId, out var destinations))
            {
                // The attempts of a minute ago are the only ones a block can still name.
                if (reported.Count > 1000)
                {
                    reported.Clear();
                }

                reported[attemptId] = destinations = new HashSet<string>(StringComparer.Ordinal);
            }

            return destinations.Count < PerAttempt && destinations.Add($"{blocked.Protocol} {blocked.Destination} {blocked.Port}");
        }
    }

    private void Unreadable(string? reason)
    {
        if (reason is not null && reason != unreadable)
        {
            log?.WriteLine($"the blocked connections cannot be read, so they are not audited: {reason}");
        }

        unreadable = reason;
    }

    private static async Task<bool> TrySendAsync(Func<AgentMessage, Task>? sender, ConnectionBlocked record)
    {
        if (sender is null)
        {
            return false;
        }

        try
        {
            await sender(new AgentMessage { ConnectionBlocked = record }).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException or Grpc.Core.RpcException)
        {
            // The session broke; the record stays in the outbox.
            return false;
        }
    }
}
