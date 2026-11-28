using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Connection;

/// <summary>The latest allowed network destinations of the agent's environment, as the core sent them in the
/// session's Welcome or in a dispatch (RF-029, DEC-141). The local CLI reads it over the agent's channel to apply the
/// slot rule; the agent itself never changes the firewall (DEC-96).</summary>
public sealed class NetworkAllowlistCache(TimeProvider clock)
{
    private readonly Lock gate = new();
    private (NetworkAllowlist List, DateTimeOffset At)? latest;

    /// <summary>The latest list and when it arrived, or null before the first one.</summary>
    public (NetworkAllowlist List, DateTimeOffset At)? Latest
    {
        get
        {
            lock (gate)
            {
                return latest;
            }
        }
    }

    /// <summary>Keeps <paramref name="list"/> when the core sent one (a core before M7 sends none).</summary>
    public void Update(NetworkAllowlist? list)
    {
        if (list is null || list.Digest.Length == 0)
        {
            return;
        }

        lock (gate)
        {
            if (latest?.List.Digest != list.Digest)
            {
                latest = (list.Clone(), clock.GetUtcNow());
            }
        }
    }
}
