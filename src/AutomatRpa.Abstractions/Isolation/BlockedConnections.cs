namespace AutomatRpa.Abstractions.Isolation;

/// <summary>An outbound connection the system blocked, as its own log recorded it (RF-029, CA-029.1, DEC-143): on
/// Windows, event 5157 of the Windows Filtering Platform in the Security log.</summary>
/// <param name="RecordId">The record's position in the log, which only grows.</param>
/// <param name="At">When the system blocked it.</param>
/// <param name="ProcessId">The process that tried.</param>
/// <param name="Application">The file name of its program, without the folder.</param>
/// <param name="Destination">The remote IP address.</param>
/// <param name="Port">The remote port, 0 for a protocol without ports.</param>
/// <param name="Protocol"><c>tcp</c>, <c>udp</c> or the IP protocol number.</param>
public sealed record BlockedConnection(long RecordId, DateTimeOffset At, int ProcessId, string Application, string Destination, int Port, string Protocol);

/// <summary>Where the agent reads the blocked connections from (DEC-143).</summary>
public interface IBlockedConnectionSource
{
    /// <summary>The position of the newest record of the log, so reading starts from now; 0 when it is empty.</summary>
    long Latest();

    /// <summary>The blocked outbound connections recorded after <paramref name="recordId"/>, oldest first, at most
    /// <paramref name="max"/>.</summary>
    /// <exception cref="UnauthorizedAccessException">The agent's account may not read the log.</exception>
    IReadOnlyList<BlockedConnection> After(long recordId, int max);
}
