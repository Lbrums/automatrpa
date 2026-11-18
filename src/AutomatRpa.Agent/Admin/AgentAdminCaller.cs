using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using AutomatRpa.Platform.Windows;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;

namespace AutomatRpa.Agent.Admin;

/// <summary>The caller of the agent's local administration channel as the operating system reports it (ADR-013,
/// rule 3 and item 9). The agent reads it from the transport on every call; no message field changes it.</summary>
/// <param name="User">DOMAIN\user on Windows, the user name on Linux.</param>
/// <param name="Sid">The user's SID on Windows, the uid on Linux.</param>
/// <param name="Logon">The logon kind on Windows; <c>peer</c> on Linux.</param>
/// <param name="ProcessId">The client process.</param>
/// <param name="SessionId">The Windows session of the client process; 0 on Linux.</param>
/// <param name="AdministratorsEnabled">An elevated administrator on Windows; root on Linux.</param>
/// <param name="HighIntegrity">High or system integrity; always true on Linux.</param>
/// <param name="System">LOCAL SYSTEM.</param>
/// <param name="Remote">The client is on another computer.</param>
public sealed record AgentAdminCaller(
    string User, string Sid, string Logon, uint ProcessId, uint SessionId, bool AdministratorsEnabled, bool HighIntegrity, bool System, bool Remote)
{
    /// <summary>The policy of the core's channel (ADR-013, rule 3): a local caller that is SYSTEM, or whose token
    /// has the Administrators group enabled at high integrity. A slot's Low integrity process is refused.</summary>
    public bool Allowed => !Remote && (System || (AdministratorsEnabled && HighIntegrity));
}

/// <summary>Reads the caller of a connection of the agent's channel from its transport.</summary>
public interface IAgentAdminCallerSource
{
    /// <summary>The caller, or null when it cannot be read; a caller that cannot be read is refused.</summary>
    AgentAdminCaller? Read(HttpContext context);
}

/// <summary>The caller from the pipe client's token, read by the Windows platform module (AP-08).</summary>
public sealed class NamedPipeAgentCallerSource : IAgentAdminCallerSource
{
    /// <inheritdoc />
    public AgentAdminCaller? Read(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OperatingSystem.IsWindows() || context.Features.Get<IConnectionNamedPipeFeature>()?.NamedPipe is not NamedPipeServerStream pipe)
        {
            return null;
        }

        try
        {
            var client = AdminPipe.ReadClient(pipe);
            return new AgentAdminCaller(client.User, client.Sid, client.Logon, client.ProcessId, client.SessionId,
                client.AdministratorsEnabled, client.HighIntegrity, client.System, client.Remote);
        }
        catch (Win32Exception)
        {
            return null;
        }
    }
}

/// <summary>The caller of a Unix socket connection from <c>SO_PEERCRED</c> (ADR-013, rule 8): only root counts as
/// an administrator. Linux, for development only.</summary>
public sealed class UnixPeerAgentCallerSource : IAgentAdminCallerSource
{
    private const int SolSocket = 1;
    private const int SoPeerCred = 17;

    /// <inheritdoc />
    public AgentAdminCaller? Read(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Features.Get<IConnectionSocketFeature>()?.Socket is not { AddressFamily: AddressFamily.Unix } socket || !OperatingSystem.IsLinux())
        {
            return null;
        }

        // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
        Span<byte> credentials = stackalloc byte[12];
        if (socket.GetRawSocketOption(SolSocket, SoPeerCred, credentials) != credentials.Length)
        {
            return null;
        }

        var pid = BinaryPrimitives.ReadUInt32LittleEndian(credentials);
        var uid = BinaryPrimitives.ReadUInt32LittleEndian(credentials[4..]);
        var text = uid.ToString(CultureInfo.InvariantCulture);
        return new AgentAdminCaller(text, text, "peer", pid, 0, uid == 0, HighIntegrity: true, System: false, Remote: false);
    }
}
