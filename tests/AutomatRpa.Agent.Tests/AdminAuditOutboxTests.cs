using AutomatRpa.Agent.Admin;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Tests;

/// <summary>The agent's side of DEC-97: every audit record of its administration channel goes to a durable
/// outbox, is sent on the open session and again on every new one, and leaves the outbox only when the core
/// acknowledges it (RF-020, CA-020.5; ADR-013 item 9).</summary>
public sealed class AdminAuditOutboxTests : IDisposable
{
    private readonly string state = Directory.CreateTempSubdirectory("arp-audit-outbox-").FullName;

    public void Dispose() => Directory.Delete(state, recursive: true);

    private static AgentAdminAuditRecord Record(string slot = "arp-slot-1") =>
        new(new AgentAdminCaller(@"SERVER\fake-admin", "S-1-5-21-1", "interactive", 42, 1, true, true, false, false), "agent_admin.stage_slot_password", "allowed", null, slot);

    [Fact]
    public async Task DEC_97_a_record_made_offline_is_kept_and_sent_on_the_next_session_until_acknowledged()
    {
        var audit = new CoreAgentAdminAudit(state, TimeProvider.System);
        audit.Record(Record());

        // A restarted agent finds it in the outbox.
        var again = new CoreAgentAdminAudit(state, TimeProvider.System);
        var pending = Assert.Single(again.Pending());
        Assert.Equal(("agent_admin.stage_slot_password", "allowed", "arp-slot-1", @"SERVER\fake-admin", 42u), (pending.Action, pending.Result, pending.Slot, pending.OsUser, pending.ProcessId));

        var sent = new List<AgentMessage>();
        await again.OnSessionAsync(m =>
        {
            sent.Add(m);
            return Task.CompletedTask;
        });
        Assert.Equal(pending.RecordId, Assert.Single(sent).AdminAudit.RecordId);

        // Not acknowledged: the next session sends it again.
        again.OnSessionEnded();
        sent.Clear();
        await again.OnSessionAsync(m =>
        {
            sent.Add(m);
            return Task.CompletedTask;
        });
        Assert.Single(sent);

        again.Acknowledged(new AdminAuditAck { RecordId = pending.RecordId });
        Assert.Empty(again.Pending());
    }

    [Fact]
    public async Task DEC_97_a_record_made_during_a_session_is_sent_at_once_and_a_broken_session_keeps_it()
    {
        var audit = new CoreAgentAdminAudit(state, TimeProvider.System);
        var sent = new List<AgentMessage>();
        await audit.OnSessionAsync(m =>
        {
            sent.Add(m);
            return Task.CompletedTask;
        });

        audit.Record(Record("arp-slot-2"));
        for (var waited = 0; sent.Count == 0 && waited < 5000; waited += 20)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Equal("arp-slot-2", Assert.Single(sent).AdminAudit.Slot);

        // A session whose stream broke: the record stays.
        await audit.OnSessionAsync(_ => throw new IOException("the stream broke"));
        audit.Record(Record("arp-slot-3"));
        Assert.Equal(2, audit.Pending().Count);
    }

    [Fact]
    public async Task DEC_97_the_auditing_work_hands_sessions_and_acknowledgements_to_the_outbox_and_the_rest_to_the_inner_work()
    {
        var audit = new CoreAgentAdminAudit(state, TimeProvider.System);
        audit.Record(Record());
        var inner = new RefusingWork();
        IAgentWork work = new AuditingWork(inner, audit);
        var sent = new List<AgentMessage>();

        await work.OnSessionAsync(m =>
        {
            sent.Add(m);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);
        await work.OnDispatchAsync(new Dispatch { Attempt = new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 7 } }, true, m =>
        {
            sent.Add(m);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);
        await work.OnAdminAuditAckAsync(new AdminAuditAck { RecordId = sent[0].AdminAudit.RecordId }, TestContext.Current.CancellationToken);
        work.OnSessionEnded();

        Assert.Equal([AgentMessage.BodyOneofCase.AdminAudit, AgentMessage.BodyOneofCase.Refused], sent.Select(m => m.BodyCase));
        Assert.Equal(7UL, work.LastDispatchSeq);
        Assert.Empty(work.InFlight);
        Assert.Empty(audit.Pending());
        // An acknowledgement with no valid id is ignored.
        audit.Acknowledged(new AdminAuditAck { RecordId = "../../not-a-uuid" });
    }
}
