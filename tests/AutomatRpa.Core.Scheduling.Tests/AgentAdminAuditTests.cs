using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>The audit records of the agent's local administration channel reach the core's audit trail over the
/// agent protocol (DEC-97, ADR-013 item 9; RF-020, CA-020.5): once per record id, with the operating-system user
/// the agent read from its pipe as the actor, and acknowledged so the agent drops them.</summary>
public sealed class AgentAdminAuditTests
{
    private static AgentMessage Record(string id, string action = "agent_admin.stage_slot_password", string result = "allowed", string slot = "arp-slot-1") => new()
    {
        AdminAudit = new AdminAudit
        {
            RecordId = id,
            AtUnixMs = 1,
            Action = action,
            Result = result,
            Slot = slot,
            OsUser = @"SERVER\fake-admin",
            OsSid = "S-1-5-21-1-2-3-500",
            Logon = "interactive",
            ProcessId = 4242,
            SessionId = 1,
            AdministratorsEnabled = true,
            HighIntegrity = true,
        },
    };

    [Fact]
    public void CA_020_5_an_agent_administration_call_is_audited_once_with_the_os_user_and_acknowledged()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var id = Guid.NewGuid().ToString();

        var first = db.Hub.Receive(session, Record(id));
        var again = db.Hub.Receive(session, Record(id));

        Assert.Equal(id, Assert.Single(first).AdminAuditAck.RecordId);
        Assert.Equal(id, Assert.Single(again).AdminAuditAck.RecordId);
        Assert.Equal(1L, db.Scalar("SELECT COUNT(*) FROM audit_events WHERE action = 'agent_admin.stage_slot_password'"));
        Assert.Equal(@"os_user|S-1-5-21-1-2-3-500|SERVER\fake-admin|slot|arp-slot-1|env-dev|agent|allowed",
            db.Scalar("SELECT actor_kind || '|' || actor_id || '|' || actor_label || '|' || target_kind || '|' || target_id || '|' || environment_id || '|' || source || '|' || result FROM audit_events WHERE action = 'agent_admin.stage_slot_password'"));
        Assert.Equal("agent-a", db.Scalar("SELECT json_extract(detail, '$.agent_id') FROM audit_events WHERE action = 'agent_admin.stage_slot_password'"));
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void CA_020_5_a_refused_call_without_a_caller_is_audited_as_unknown()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var message = Record(Guid.NewGuid().ToString(), "agent_admin.get_agent_status", "denied", slot: string.Empty);
        message.AdminAudit.OsUser = string.Empty;
        message.AdminAudit.OsSid = string.Empty;

        Assert.Single(db.Hub.Receive(session, message));

        Assert.Equal("os_user||unknown|denied", db.Scalar("SELECT actor_kind || '|' || COALESCE(actor_id, '') || '|' || actor_label || '|' || result FROM audit_events WHERE action = 'agent_admin.get_agent_status'"));
    }

    [Theory]
    [InlineData("not-a-uuid", "agent_admin.stage_slot_password", "allowed")]
    [InlineData(null, "admin.rotate_master_key", "allowed")]
    [InlineData(null, "agent_admin.stage_slot_password\n", "allowed")]
    [InlineData(null, "agent_admin.stage_slot_password", "maybe")]
    public void DEC_97_a_malformed_audit_record_ends_the_session_and_records_nothing(string? id, string action, string result)
    {
        using var db = new SessionDatabase();
        var session = db.Connect();

        var reply = Assert.Single(db.Hub.Receive(session, Record(id ?? Guid.NewGuid().ToString(), action, result)));

        Assert.Equal(RejectReason.BadMessage, reply.Reject.Reason);
        Assert.False(session.IsOpen);
        Assert.Equal(0L, db.Scalar("SELECT COUNT(*) FROM audit_events WHERE source = 'agent'"));
    }

    [Fact]
    public void DEC_97_without_an_audit_trail_the_record_is_not_acknowledged_so_the_agent_keeps_it()
    {
        using var db = new SessionDatabase(withAudit: false);
        var session = db.Connect();

        Assert.Empty(db.Hub.Receive(session, Record(Guid.NewGuid().ToString())));
        Assert.True(session.IsOpen);
    }
}
