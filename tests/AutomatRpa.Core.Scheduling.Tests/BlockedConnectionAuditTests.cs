using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>The connections the slot rule blocked reach the core's audit trail (RF-029, CA-029.1, DEC-143): once
/// per record id, named by the attempt's run, step and environment, only for an attempt dispatched to the agent
/// that reports it, with the values checked as untrusted text.</summary>
public sealed class BlockedConnectionAuditTests
{
    private static AgentMessage Blocked(string id, AttemptRef attempt, string destination = "8.8.8.8", uint port = 443, string protocol = "tcp",
        string application = "python.exe") => new()
        {
            ConnectionBlocked = new ConnectionBlocked
            {
                RecordId = id,
                Attempt = attempt,
                AtUnixMs = 1_800_000_000_000,
                Destination = destination,
                Port = port,
                Protocol = protocol,
                Application = application,
                ProcessId = 4242,
            },
        };

    [Fact]
    public void CA_029_1_a_blocked_connection_of_an_attempt_is_audited_once_with_its_run_step_and_destination()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        var id = Guid.NewGuid().ToString();

        var first = db.Hub.Receive(session, Blocked(id, attempt));
        var again = db.Hub.Receive(session, Blocked(id, attempt));

        Assert.Equal(id, Assert.Single(first).ConnectionBlockedAck.RecordId);
        Assert.Equal(id, Assert.Single(again).ConnectionBlockedAck.RecordId);
        Assert.Equal(1L, db.Scalar("SELECT COUNT(*) FROM audit_events WHERE action = 'network.connection_blocked'"));
        Assert.Equal($"agent|agent-a|attempt|{attempt.AttemptId}|env-dev|agent|denied",
            db.Scalar("SELECT actor_kind || '|' || actor_id || '|' || target_kind || '|' || target_id || '|' || environment_id || '|' || source || '|' || result FROM audit_events WHERE action = 'network.connection_blocked'"));
        var run = db.Scalar($"SELECT s.run_id FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE a.id = '{attempt.AttemptId}'");
        Assert.Equal(run, db.Scalar("SELECT correlation_id FROM audit_events WHERE action = 'network.connection_blocked'"));
        Assert.Equal("8.8.8.8|443|tcp|python.exe|4242", db.Scalar(
            "SELECT json_extract(detail, '$.destination') || '|' || json_extract(detail, '$.port') || '|' || json_extract(detail, '$.protocol') || '|' || json_extract(detail, '$.application') || '|' || json_extract(detail, '$.process_id') FROM audit_events WHERE action = 'network.connection_blocked'"));
        Assert.True(session.IsOpen);

        // An IPv6 destination is kept in its canonical form; UDP has its port.
        Assert.Single(db.Hub.Receive(session, Blocked(Guid.NewGuid().ToString(), attempt, "2001:DB8::0:1", 53, "udp")));
        Assert.Equal("2001:db8::1", db.Scalar("SELECT json_extract(detail, '$.destination') FROM audit_events WHERE action = 'network.connection_blocked' ORDER BY id DESC LIMIT 1"));
    }

    [Fact]
    public void CA_029_1_a_block_of_an_attempt_the_agent_never_had_is_acknowledged_and_not_recorded()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        var foreign = new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = attempt.DispatchSeq };

        var reply = Assert.Single(db.Hub.Receive(session, Blocked(Guid.NewGuid().ToString(), foreign)));

        Assert.Equal(CoreMessage.BodyOneofCase.ConnectionBlockedAck, reply.BodyCase);
        Assert.Equal(0L, db.Scalar("SELECT COUNT(*) FROM audit_events WHERE action = 'network.connection_blocked'"));
        Assert.True(session.IsOpen);
    }

    [Theory]
    [InlineData("not-a-uuid", "8.8.8.8", 443u, "tcp", "python.exe")]
    [InlineData(null, "8.8.8.8/32", 443u, "tcp", "python.exe")]
    [InlineData(null, "example.test", 443u, "tcp", "python.exe")]
    [InlineData(null, "8.8.8.8", 65536u, "tcp", "python.exe")]
    [InlineData(null, "8.8.8.8", 443u, "tcp ", "python.exe")]
    [InlineData(null, "8.8.8.8", 443u, "1234", "python.exe")]
    [InlineData(null, "8.8.8.8", 443u, "tcp", "python\n.exe")]
    public void CA_029_1_a_malformed_block_record_ends_the_session_and_records_nothing(string? id, string destination, uint port, string protocol, string application)
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);

        var reply = Assert.Single(db.Hub.Receive(session, Blocked(id ?? Guid.NewGuid().ToString(), attempt, destination, port, protocol, application)));

        Assert.Equal(RejectReason.BadMessage, reply.Reject.Reason);
        Assert.False(session.IsOpen);
        Assert.Equal(0L, db.Scalar("SELECT COUNT(*) FROM audit_events WHERE action = 'network.connection_blocked'"));
    }

    [Fact]
    public void CA_029_1_without_an_audit_trail_the_block_is_not_acknowledged_so_the_agent_keeps_it()
    {
        using var db = new SessionDatabase(withAudit: false);
        var session = db.Connect();
        var attempt = db.Running(session);

        Assert.Empty(db.Hub.Receive(session, Blocked(Guid.NewGuid().ToString(), attempt)));
        Assert.True(session.IsOpen);
    }
}
