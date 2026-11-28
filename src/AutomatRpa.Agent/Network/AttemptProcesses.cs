using AutomatRpa.Abstractions.Isolation;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Network;

/// <summary>The processes of the attempts that run or ran a moment ago, so a connection the system blocked is told
/// to belong to an attempt by its process id and its time (RF-029, CA-029.1, DEC-143). Windows reuses process ids:
/// an id belongs to an attempt only between the attempt's start and a moment after its end.</summary>
public sealed class AttemptProcesses(TimeProvider clock)
{
    /// <summary>How long an attempt's ids are kept after it ends: the system writes a block a moment after it.</summary>
    public static readonly TimeSpan Linger = TimeSpan.FromMinutes(1);

    private readonly Lock gate = new();
    private readonly List<Entry> entries = [];

    /// <summary>The attempt <paramref name="attempt"/> started <paramref name="process"/>.</summary>
    public void Track(AttemptRef attempt, IHostedStep process)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(process);
        var entry = new Entry(attempt.Clone(), process, clock.GetUtcNow());
        lock (gate)
        {
            Prune();
            entries.Add(entry);
        }

        _ = process.WaitForExitAsync().ContinueWith(_ => entry.Ended = clock.GetUtcNow(), TaskScheduler.Default);
    }

    /// <summary>The attempt whose process <paramref name="processId"/> was at <paramref name="at"/>, or null.</summary>
    public AttemptRef? Find(int processId, DateTimeOffset at)
    {
        lock (gate)
        {
            Prune();
            // Times of two clocks of the same machine: a second of slack each side.
            return entries.LastOrDefault(e => e.Started - TimeSpan.FromSeconds(1) <= at && (e.Ended is not { } ended || at <= ended + TimeSpan.FromSeconds(5))
                && e.Process.ProcessIds.Contains(processId))?.Attempt;
        }
    }

    /// <summary>Whether any attempt runs or ran within <see cref="Linger"/>.</summary>
    public bool Any
    {
        get
        {
            lock (gate)
            {
                Prune();
                return entries.Count > 0;
            }
        }
    }

    private void Prune()
    {
        var now = clock.GetUtcNow();
        entries.RemoveAll(e => e.Ended is { } ended && now - ended > Linger);
    }

    private sealed class Entry(AttemptRef attempt, IHostedStep process, DateTimeOffset started)
    {
        private long ended = long.MinValue;

        public AttemptRef Attempt { get; } = attempt;

        public IHostedStep Process { get; } = process;

        public DateTimeOffset Started { get; } = started;

        // Written by the exit's continuation, read under the registry's lock.
        public DateTimeOffset? Ended
        {
            get => Interlocked.Read(ref ended) is var ticks && ticks == long.MinValue ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
            set => Interlocked.Exchange(ref ended, value?.UtcTicks ?? long.MinValue);
        }
    }
}
