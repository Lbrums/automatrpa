namespace AutomatRpa.Core.Host.Api;

/// <summary>The request limits of the public API (RF-017, P1 in the v1 by DEC-146; values of DEC-112 and
/// <c>docs/architecture/api-security.md</c>): fixed one-minute windows on a monotonic clock, five login requests per
/// source address across <c>POST /session</c> and <c>POST /tokens</c>, and the authenticated traffic of each person
/// or service account, shared by all its credentials. A value of 0 turns that limit off.</summary>
public sealed record ApiRateLimitOptions
{
    /// <summary>Login requests per minute from one address, counted before the password is hashed.</summary>
    public int LoginPerMinute { get; init; } = 5;

    /// <summary>Authenticated requests per minute of one identity.</summary>
    public int RequestsPerMinute { get; init; } = 120;

    /// <summary>At most this many addresses and identities are tracked per limit; past it, a new one is refused
    /// until a window ends (the limiter's memory stays bounded).</summary>
    public int MaxTracked { get; init; } = 10_000;
}

/// <summary>What a limit answered.</summary>
/// <param name="Allowed">The request may go on.</param>
/// <param name="RetryAfterSeconds">When refused, the seconds until the window accepts work again, at least 1.</param>
/// <param name="FirstRefusal">When refused, whether it is the first refusal of this key in this window: only that
/// one is audited, so a flood leaves one record per minute and key.</param>
public readonly record struct RateDecision(bool Allowed, int RetryAfterSeconds, bool FirstRefusal);

/// <summary>One fixed-window limit, keyed by address or identity. In memory: a restart starts new windows
/// (api-security.md).</summary>
public sealed class ApiRateLimit(int perMinute, int maxTracked, TimeProvider clock)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly long start = clock.GetTimestamp();

    /// <summary>Counts a request of <paramref name="key"/>.</summary>
    public RateDecision Acquire(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (perMinute <= 0)
        {
            return new RateDecision(true, 0, false);
        }

        var elapsed = clock.GetElapsedTime(start);
        var window = (long)(elapsed / Window);
        var retryAfter = Math.Max(1, (int)Math.Ceiling(((window + 1) * Window - elapsed).TotalSeconds));
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var entry) || entry.Window != window)
            {
                if (entry is null && entries.Count >= maxTracked)
                {
                    foreach (var old in entries.Where(e => e.Value.Window != window).Select(e => e.Key).ToList())
                    {
                        entries.Remove(old);
                    }

                    if (entries.Count >= maxTracked)
                    {
                        return new RateDecision(false, retryAfter, false);
                    }
                }

                entry = new Entry { Window = window };
                entries[key] = entry;
            }

            if (entry.Count < perMinute)
            {
                entry.Count++;
                return new RateDecision(true, 0, false);
            }

            entry.Refused++;
            return new RateDecision(false, retryAfter, entry.Refused == 1);
        }
    }

    private sealed class Entry
    {
        public long Window { get; init; }

        public int Count { get; set; }

        public int Refused { get; set; }
    }
}
