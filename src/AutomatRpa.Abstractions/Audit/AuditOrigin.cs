namespace AutomatRpa.Abstractions.Audit;

/// <summary>Where the request being served comes from, for its audit records (RF-020: the origin is the
/// interface, the API or the CLI, with the network address). The public API sets it for each request; a record
/// written while it is set with the source <c>ui</c> or <c>api</c> takes its source and address from it.</summary>
/// <param name="Source"><c>ui</c> for the browser's session, <c>api</c> for a bearer token or a client without
/// one.</param>
/// <param name="Address">The client's network address, or null when the transport has none.</param>
public sealed record AuditOrigin(string Source, string? Address)
{
    private static readonly AsyncLocal<AuditOrigin?> Ambient = new();

    /// <summary>The origin of the request this code serves, or null outside a request.</summary>
    public static AuditOrigin? Current => Ambient.Value;

    /// <summary>Makes <paramref name="origin"/> the current origin until the result is disposed.</summary>
    public static IDisposable Enter(AuditOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var previous = Ambient.Value;
        Ambient.Value = origin;
        return new Scope(previous);
    }

    private sealed class Scope(AuditOrigin? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
