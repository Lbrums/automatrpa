namespace AutomatRpa.Core.Host.Admin;

/// <summary>At most one exclusive command of the administration channel at a time (ADR-013, rule 6): a rotation,
/// a restore, a backup. A second one is refused, never queued.</summary>
public sealed class ExclusiveCommands
{
    private readonly Lock gate = new();
    private string? running;

    /// <summary>The exclusive command running now, or null.</summary>
    public string? Running
    {
        get
        {
            lock (gate)
            {
                return running;
            }
        }
    }

    /// <summary>Starts <paramref name="command"/> when no other exclusive command runs.</summary>
    /// <returns>A handle that ends the command when disposed, or null when another one runs.</returns>
    public IDisposable? TryEnter(string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        lock (gate)
        {
            if (running is not null)
            {
                return null;
            }

            running = command;
            return new Exit(this);
        }
    }

    private sealed class Exit(ExclusiveCommands owner) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                lock (owner.gate)
                {
                    owner.running = null;
                }
            }
        }
    }
}
