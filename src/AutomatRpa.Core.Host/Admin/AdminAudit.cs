using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Admin;

/// <summary>Writes one audit record per call of the administration channel, allowed or refused, with the
/// operating-system user (CA-020.5, ADR-013 rule 4). The message contents are never written.</summary>
public sealed class AdminAudit(SqliteConnection connection, IAuditTrail trail)
{
    private readonly Lock gate = new();

    /// <summary>Records <paramref name="action"/> by <paramref name="caller"/> with <paramref name="result"/>.</summary>
    /// <param name="caller">The caller, or null when the transport gave none.</param>
    /// <param name="action">A stable code, <c>admin.</c> and the method in snake case.</param>
    /// <param name="result"><c>allowed</c>, <c>denied</c> or <c>failed</c>.</param>
    /// <param name="code">The gRPC status of a call that did not complete; null otherwise.</param>
    public void Record(AdminCaller? caller, string action, string result, string? code = null)
    {
        var detail = new JsonObject();
        if (caller is not null)
        {
            detail["logon"] = caller.Logon;
            detail["process_id"] = caller.ProcessId;
            detail["session_id"] = caller.SessionId;
            detail["administrators_enabled"] = caller.AdministratorsEnabled;
            detail["high_integrity"] = caller.HighIntegrity;
            detail["system"] = caller.System;
            detail["remote"] = caller.Remote;
        }

        if (code is not null)
        {
            detail["code"] = code;
        }

        lock (gate)
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            trail.Append(new AuditEntry("os_user", caller?.Sid, caller?.User ?? "unknown", action, null, null, null, null, "cli", result, null,
                detail.ToJsonString()));
            tx.Commit();
        }
    }
}
