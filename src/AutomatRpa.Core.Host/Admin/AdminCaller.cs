using Microsoft.AspNetCore.Http;

namespace AutomatRpa.Core.Host.Admin;

/// <summary>The caller of the local administration channel as the operating system reports it (ADR-013, rule
/// 3). The core reads it from the transport on every call; no message field changes it.</summary>
/// <param name="User">DOMAIN\user on Windows, the user name on Linux.</param>
/// <param name="Sid">The user's SID on Windows, the uid on Linux.</param>
/// <param name="Logon">The logon kind on Windows (interactive, network, batch, service...); <c>peer</c> on Linux.</param>
/// <param name="ProcessId">The client process.</param>
/// <param name="SessionId">The Windows session of the client process; 0 on Linux.</param>
/// <param name="AdministratorsEnabled">The token has the Administrators group enabled, not only for deny (an
/// elevated administrator, F-2 of PoC-09); on Linux, the caller is root.</param>
/// <param name="HighIntegrity">The token's integrity is high or system; always true on Linux.</param>
/// <param name="System">The caller is LOCAL SYSTEM.</param>
/// <param name="Remote">The client is on another computer. The pipe already refuses remote clients; this is
/// the core's second check (F-3 of PoC-09).</param>
public sealed record AdminCaller(
    string User, string Sid, string Logon, uint ProcessId, uint SessionId, bool AdministratorsEnabled, bool HighIntegrity, bool System, bool Remote)
{
    /// <summary>The policy of ADR-013 (rule 3, Q-13.2): a local caller that is SYSTEM, or whose token has the
    /// Administrators group enabled at high integrity. A filtered administrator token, a standard user and any
    /// Low integrity process are refused (CA-018.1).</summary>
    public bool Allowed => !Remote && (System || (AdministratorsEnabled && HighIntegrity));
}

/// <summary>Reads the caller of a connection of the administration channel from its transport: the pipe
/// client's token on Windows (platform module, AP-08), <c>SO_PEERCRED</c> on a Unix socket.</summary>
public interface IAdminCallerSource
{
    /// <summary>The caller of <paramref name="context"/>'s connection, or null when it cannot be read; a caller
    /// that cannot be read is refused.</summary>
    AdminCaller? Read(HttpContext context);
}
