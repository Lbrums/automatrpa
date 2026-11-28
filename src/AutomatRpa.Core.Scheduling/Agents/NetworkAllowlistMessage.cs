using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Core.Scheduling.Agents;

/// <summary>The allowed destinations of an environment as the agent protocol carries them (RF-029, DEC-141).</summary>
public static class NetworkAllowlistMessage
{
    /// <summary>The message of <paramref name="snapshot"/>.</summary>
    public static NetworkAllowlist Of(NetworkAllowlistSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var message = new NetworkAllowlist { Digest = snapshot.Digest };
        message.Destinations.AddRange(snapshot.Destinations.Select(d => new Protocol.Agent.V1.AllowedDestination { Host = d.Host, Port = (uint)d.Port }));
        return message;
    }
}
