using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Protocol.Agent.V1;
using AllowedDestination = AutomatRpa.Abstractions.Environments.AllowedDestination;
using DispatchMessage = AutomatRpa.Protocol.Agent.V1.Dispatch;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>The core side of the agent-core protocol (ADR-007 Part 1, DEC-88): Hello, heartbeats and loss,
/// ownership token, durable results, reconciliation and dispatch refusal (RF-009, RF-012).</summary>
public class AgentSessionTests
{
    private static string? AttemptState(SessionDatabase db, AttemptRef a) => db.Scalar($"SELECT state FROM attempts WHERE id = '{a.AttemptId}'") as string;

    private static string? StepState(SessionDatabase db, AttemptRef a) =>
        db.Scalar($"SELECT s.state FROM step_runs s JOIN attempts t ON t.step_run_id = s.id WHERE t.id = '{a.AttemptId}'") as string;

    [Fact]
    public void CA_012_2_an_agent_of_another_protocol_version_is_refused_with_an_explicit_message()
    {
        using var db = new SessionDatabase();

        var outcome = db.Hub.Open("fp-agent-a", SessionDatabase.Hello(protocol: 2));

        Assert.Null(outcome.Session);
        var reject = Assert.Single(outcome.Replies).Reject;
        Assert.Equal(RejectReason.ProtocolVersion, reject.Reason);
        Assert.Contains("protocol version 2 is not supported", reject.Detail, StringComparison.Ordinal);
        Assert.Equal("disconnected", db.Scalar("SELECT status FROM agents WHERE id = 'agent-a'"));
    }

    [Theory]
    [InlineData("1.4.9")]
    [InlineData("not-a-version")]
    public void CA_012_2_an_agent_older_than_the_minimum_version_is_refused_with_an_explicit_message(string version)
    {
        using var db = new SessionDatabase(new AgentSessionOptions { MinimumAgentVersion = new Version(1, 5, 0) });

        var reject = Assert.Single(db.Hub.Open("fp-agent-a", SessionDatabase.Hello(version: version)).Replies).Reject;

        Assert.Equal(RejectReason.AgentVersion, reject.Reason);
        Assert.Contains("1.5.0", reject.Detail, StringComparison.Ordinal);
        Assert.NotNull(db.Hub.Open("fp-agent-a", SessionDatabase.Hello(version: "1.5.0-rc.1+abc")).Session);
    }

    [Fact]
    public void CA_012_1_an_agent_with_a_revoked_credential_cannot_connect()
    {
        using var db = new SessionDatabase();

        Assert.Equal(RejectReason.CredentialRevoked, Assert.Single(db.Hub.Open("fp-revoked", SessionDatabase.Hello()).Replies).Reject.Reason);
        Assert.Equal(RejectReason.UnknownAgent, Assert.Single(db.Hub.Open("fp-nobody", SessionDatabase.Hello()).Replies).Reject.Reason);
        db.Clock.Now = DateTimeOffset.FromUnixTimeMilliseconds(9999999999999);
        Assert.Equal(RejectReason.CredentialRevoked, Assert.Single(db.Hub.Open("fp-agent-a", SessionDatabase.Hello()).Replies).Reject.Reason);
    }

    [Fact]
    public void RF_012_the_identity_comes_from_the_certificate_and_the_welcome_carries_the_settings()
    {
        using var db = new SessionDatabase();

        var outcome = db.Hub.Open("fp-agent-b", SessionDatabase.Hello());

        var welcome = outcome.Replies[0].Welcome;
        Assert.Equal(("agent-b", "development", 2000u, 7000u, 10000u), (welcome.AgentId, welcome.Environment, welcome.HeartbeatIntervalMs, welcome.LeaseMs, welcome.LostAfterMs));
        Assert.Equal((4u * 1024 * 1024, 1024u * 1024, 16u * 1024, 500u),
            (welcome.Limits.MaxMessageBytes, welcome.Limits.MaxOutputsBytes, welcome.Limits.MaxLogLineBytes, welcome.Limits.MaxLogBatchLines));
        Assert.Equal(("connected", "1.0.0", 2L, "[\"python-3.12\"]"), (
            db.Scalar("SELECT status FROM agents WHERE id = 'agent-b'"), db.Scalar("SELECT version FROM agents WHERE id = 'agent-b'"),
            db.Scalar("SELECT slots_total FROM agents WHERE id = 'agent-b'"), db.Scalar("SELECT capabilities FROM agents WHERE id = 'agent-b'")));
        Assert.Equal("connected", db.Scalar("SELECT to_state FROM state_transitions WHERE entity_kind = 'agent' AND entity_id = 'agent-b' AND cause = 'hello'"));
    }

    [Fact]
    public void RF_029_the_welcome_carries_the_allowed_destinations_of_the_agent_environment()
    {
        using var db = new SessionDatabase();
        var network = new StepDispatcherTests.FakeNetwork(new AllowedDestination("erp.fake.example", 443));
        var hub = new AgentSessionHub(db.Connection, db.Ledger, new AutomatRpa.Core.Orchestration.Attempts.AgentStateHistory(db.Connection, db.Clock), db.Logs, new AgentSessionOptions(), db.Clock, network: network);

        var list = hub.Open("fp-agent-b", SessionDatabase.Hello()).Replies[0].Welcome.NetworkAllowlist;

        Assert.Equal(("erp.fake.example", 443u, NetworkAllowlistDigest.Of([("erp.fake.example", 443)])), (Assert.Single(list.Destinations).Host, list.Destinations[0].Port, list.Digest));
        Assert.Equal(["env-dev"], network.Asked);
        // Without the configuration module the welcome carries no list, and the agent starts no attempt (DEC-96).
        Assert.Null(db.Hub.Open("fp-agent-a", SessionDatabase.Hello()).Replies[0].Welcome.NetworkAllowlist);
    }

    [Fact]
    public void ADR_007_the_first_message_must_be_hello()
    {
        using var db = new SessionDatabase();

        var outcome = db.Hub.Open("fp-agent-a", SessionDatabase.Heartbeat(1, 0));

        Assert.Equal(RejectReason.BadMessage, Assert.Single(outcome.Replies).Reject.Reason);
        var session = db.Connect();
        Assert.Equal(RejectReason.BadMessage, Assert.Single(db.Hub.Receive(session, SessionDatabase.Hello())).Reject.Reason);
        Assert.False(session.IsOpen);
    }

    [Fact]
    public void ADR_007_a_new_session_of_the_same_agent_supersedes_the_old_one()
    {
        using var db = new SessionDatabase();
        var old = db.Connect();

        var outcome = db.Hub.Open("fp-agent-a", SessionDatabase.Hello());

        Assert.Same(old, outcome.Superseded);
        Assert.Equal(RejectReason.Superseded, outcome.SupersededReply!.Reject.Reason);
        Assert.False(old.IsOpen);
        Assert.Equal(RejectReason.Superseded, Assert.Single(db.Hub.Receive(old, SessionDatabase.Heartbeat(1, 0))).Reject.Reason);
        Assert.Throws<InvalidOperationException>(() => db.Hub.Dispatch(old, db.NewStepRun(), new DispatchMessage()));
    }

    [Fact]
    public void ADR_007_a_heartbeat_is_acknowledged_with_the_agent_send_time()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();

        var ack = Assert.Single(db.Hub.Acknowledge(session, SessionDatabase.Heartbeat(123456, 0).Heartbeat)).HeartbeatAck;

        Assert.Equal((123456L, db.Clock.Now.ToUnixTimeMilliseconds()), (ack.EchoSentAtAgentMs, ack.CoreTimeUnixMs));
    }

    [Fact]
    public void DEC_155_the_heartbeat_handled_in_order_only_reconciles_and_a_closed_session_gets_no_acknowledgement()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();

        Assert.DoesNotContain(db.Hub.Receive(session, SessionDatabase.Heartbeat(123456, 0)), reply => reply.BodyCase == CoreMessage.BodyOneofCase.HeartbeatAck);

        var old = session;
        db.Hub.Open("fp-agent-a", SessionDatabase.Hello());
        Assert.Empty(db.Hub.Acknowledge(old, SessionDatabase.Heartbeat(1, 0).Heartbeat));
    }

    [Fact]
    public void DEC_155_an_acknowledged_heartbeat_keeps_the_session_from_being_lost()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        var start = db.Clock.Now;

        db.Clock.Now = start.AddMilliseconds(9000);
        db.Hub.Acknowledge(session, SessionDatabase.Heartbeat(9000, 0).Heartbeat);
        db.Clock.Now = start.AddMilliseconds(15000);

        Assert.Empty(db.Hub.CheckLost());
        Assert.Equal("running", AttemptState(db, attempt));
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void CA_009_2_a_killed_agent_has_its_attempts_interrupted_within_the_configured_time()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        var start = db.Clock.Now;

        db.Clock.Now = start.AddMilliseconds(9999);
        Assert.Empty(db.Hub.CheckLost());
        Assert.Equal("running", AttemptState(db, attempt));

        db.Clock.Now = start.AddMilliseconds(10000);
        Assert.Equal(["agent-a"], db.Hub.CheckLost());

        Assert.Equal(("failed", "interrupted"), (AttemptState(db, attempt), db.Scalar($"SELECT failure_category FROM attempts WHERE id = '{attempt.AttemptId}'")));
        Assert.Equal("lost", db.Scalar("SELECT status FROM agents WHERE id = 'agent-a'"));
        Assert.False(session.IsOpen);
        Assert.Equal(1L, db.Scalar("SELECT count(*) FROM state_transitions WHERE entity_kind = 'agent' AND to_state = 'lost'"));
    }

    [Fact]
    public void CA_009_2_an_agent_that_never_comes_back_after_a_core_restart_is_lost_and_its_attempts_interrupted()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        db.Connect("fp-agent-b");

        // The core dies with both agents connected; only agent-a had a live attempt. Neither comes back.
        db.Restart();
        var restart = db.Clock.Now;
        db.Clock.Now = restart.AddMilliseconds(9999);
        Assert.Empty(db.Hub.CheckLost());
        Assert.Equal("running", AttemptState(db, attempt));

        db.Clock.Now = restart.AddMilliseconds(10000);
        Assert.Equal(["agent-a"], db.Hub.CheckLost());
        Assert.Equal(("failed", "interrupted"), (AttemptState(db, attempt), db.Scalar($"SELECT failure_category FROM attempts WHERE id = '{attempt.AttemptId}'")));
        Assert.Equal(("lost", "disconnected"), (db.Scalar("SELECT status FROM agents WHERE id = 'agent-a'"), db.Scalar("SELECT status FROM agents WHERE id = 'agent-b'")));
        Assert.Equal(2L, db.Scalar("SELECT count(*) FROM state_transitions WHERE entity_kind = 'agent' AND cause = 'not_reconnected'"));
        Assert.Empty(db.Hub.CheckLost());
    }

    [Fact]
    public void CA_009_2_an_agent_that_comes_back_after_a_core_restart_keeps_its_attempts()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);

        db.Restart();
        db.Clock.Now = db.Clock.Now.AddSeconds(3);
        var back = db.Hub.Open("fp-agent-a", SessionDatabase.Hello(lastDispatchSeq: attempt.DispatchSeq, inFlight: attempt)).Session!;
        db.Clock.Now = db.Clock.Now.AddSeconds(8);
        db.Hub.Receive(back, SessionDatabase.Heartbeat(1, attempt.DispatchSeq, attempt));

        Assert.Empty(db.Hub.CheckLost());
        Assert.Equal(("running", "connected"), (AttemptState(db, attempt), db.Scalar("SELECT status FROM agents WHERE id = 'agent-a'")));
    }

    [Fact]
    public void CA_009_2_heartbeats_keep_the_agent_alive_and_a_closed_stream_still_counts_down()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        for (var i = 0; i < 10; i++)
        {
            db.Clock.Now = db.Clock.Now.AddSeconds(2);
            db.Hub.Receive(session, SessionDatabase.Heartbeat(i, attempt.DispatchSeq, attempt));
            Assert.Empty(db.Hub.CheckLost());
        }

        db.Hub.Close(session);
        Assert.Equal("disconnected", db.Scalar("SELECT status FROM agents WHERE id = 'agent-a'"));
        Assert.Equal("running", AttemptState(db, attempt));
        db.Clock.Now = db.Clock.Now.AddSeconds(10);
        Assert.Equal(["agent-a"], db.Hub.CheckLost());
        Assert.Equal("failed", AttemptState(db, attempt));
        db.Hub.Close(session);
        Assert.Equal("lost", db.Scalar("SELECT status FROM agents WHERE id = 'agent-a'"));
    }

    [Fact]
    public void CA_009_3_an_interrupted_idempotent_step_is_repeated_and_another_fails_as_interrupted()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var idempotent = db.Running(session, SessionDatabase.Idempotent);
        var plain = db.Running(session, SessionDatabase.NotIdempotent);

        db.Clock.Now = db.Clock.Now.AddSeconds(10);
        db.Hub.CheckLost();

        Assert.Equal("pending", StepState(db, idempotent));
        Assert.Equal(("failed", "interrupted"), (StepState(db, plain),
            db.Scalar($"SELECT s.failure_category FROM step_runs s JOIN attempts t ON t.step_run_id = s.id WHERE t.id = '{plain.AttemptId}'")));

        // The repeated step can be dispatched again, as a new try with a new ownership token.
        var b = db.Connect("fp-agent-b");
        var stepRun = (string)db.Scalar($"SELECT step_run_id FROM attempts WHERE id = '{idempotent.AttemptId}'")!;
        var again = db.Hub.Dispatch(b, stepRun, new DispatchMessage()).Dispatch;
        Assert.Equal(2u, again.AttemptNumber);
        Assert.True(again.Attempt.DispatchSeq > plain.DispatchSeq);
    }

    [Fact]
    public void CA_009_4_an_agent_back_after_being_lost_cannot_complete_a_reassigned_step()
    {
        using var db = new SessionDatabase();
        var a = db.Connect();
        var first = db.Running(a, SessionDatabase.Idempotent);
        db.Clock.Now = db.Clock.Now.AddSeconds(10);
        db.Hub.CheckLost();
        var b = db.Connect("fp-agent-b");
        var stepRun = (string)db.Scalar($"SELECT step_run_id FROM attempts WHERE id = '{first.AttemptId}'")!;
        var second = db.Hub.Dispatch(b, stepRun, new DispatchMessage()).Dispatch.Attempt;
        db.Hub.Receive(b, new AgentMessage { Started = new AttemptStarted { Attempt = second } });

        // Agent A comes back still holding the first attempt: the core cancels it there...
        var back = db.Hub.Open("fp-agent-a", SessionDatabase.Hello(lastDispatchSeq: first.DispatchSeq, inFlight: first));
        var cancel = Assert.Single(back.Replies, r => r.BodyCase == CoreMessage.BodyOneofCase.Cancel).Cancel;
        Assert.Equal((first.AttemptId, CancelReason.Reconciliation), (cancel.Attempt.AttemptId, cancel.Reason));

        // ...and refuses its result as stale, recording the refusal (DEC-59).
        var ack = Assert.Single(db.Hub.Receive(back.Session!, SessionDatabase.Result("r-old", first))).ResultAck;
        Assert.Equal(AckStatus.Stale, ack.Status);
        Assert.Equal("obsolete", db.Scalar($"SELECT reason FROM attempt_rejected_results WHERE attempt_id = '{first.AttemptId}'"));
        Assert.Equal(("failed", "running"), (AttemptState(db, first), StepState(db, second)));

        // Only the current attempt completes the step.
        Assert.Equal(AckStatus.Accepted, Assert.Single(db.Hub.Receive(b, SessionDatabase.Result("r-new", second))).ResultAck.Status);
        Assert.Equal("succeeded", StepState(db, second));
        Assert.Equal(AckStatus.Stale, Assert.Single(db.Hub.Receive(back.Session!, SessionDatabase.Result("r-old", first))).ResultAck.Status);
        Assert.Equal(1L, db.Scalar($"SELECT count(*) FROM attempt_rejected_results WHERE attempt_id = '{first.AttemptId}'"));
    }

    [Fact]
    public void CA_015_7_a_result_refused_after_the_attempt_was_reassigned_shows_in_the_attempt_with_the_time_it_was_received()
    {
        using var db = new SessionDatabase();
        var a = db.Connect();
        var first = db.Running(a, SessionDatabase.Idempotent);
        db.Clock.Now = db.Clock.Now.AddSeconds(10);
        db.Hub.CheckLost();
        var b = db.Connect("fp-agent-b");
        var stepRun = (string)db.Scalar($"SELECT step_run_id FROM attempts WHERE id = '{first.AttemptId}'")!;
        var second = db.Hub.Dispatch(b, stepRun, new DispatchMessage()).Dispatch.Attempt;
        db.Hub.Receive(b, new AgentMessage { Started = new AttemptStarted { Attempt = second } });

        // Agent A comes back and delivers the result of the attempt it lost: refused, and recorded with its time.
        var back = db.Hub.Open("fp-agent-a", SessionDatabase.Hello(lastDispatchSeq: first.DispatchSeq, inFlight: first));
        db.Clock.Now = db.Clock.Now.AddSeconds(3);
        var received = db.Clock.Now;
        Assert.Equal(AckStatus.Stale, Assert.Single(db.Hub.Receive(back.Session!, SessionDatabase.Result("r-late", first))).ResultAck.Status);

        // The attempt detail (GET /attempts/{id} and GET /runs/{id}/step-runs read it here) shows the refusal, and
        // only on the reassigned attempt (DEC-59: no new state, the current attempt carries on).
        var runId = (string)db.Scalar($"SELECT run_id FROM step_runs WHERE id = '{stepRun}'")!;
        var attempts = new AutomatRpa.Core.Orchestration.Runs.RunQueries(db.Connection).StepRuns(runId).Single(s => s.Id == stepRun).Attempts;
        var late = Assert.Single(attempts, x => x.Id == first.AttemptId);
        var refusal = Assert.Single(late.RejectedResults);
        Assert.Equal(("obsolete", received.ToUnixTimeMilliseconds()), (refusal.Reason, refusal.ReceivedAt));
        Assert.Empty(Assert.Single(attempts, x => x.Id == second.AttemptId).RejectedResults);
        Assert.Equal("running", StepState(db, second));
    }

    [Fact]
    public void CA_009_5_a_result_sent_again_after_a_network_loss_is_recorded_once()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);

        var first = Assert.Single(db.Hub.Receive(session, SessionDatabase.Result("result-1", attempt))).ResultAck;
        // The stream broke before the ack arrived; the agent reconnects and sends the result from its outbox again.
        db.Hub.Close(session);
        var again = db.Hub.Open("fp-agent-a", SessionDatabase.Hello(lastDispatchSeq: attempt.DispatchSeq, inFlight: attempt));
        var second = Assert.Single(db.Hub.Receive(again.Session!, SessionDatabase.Result("result-1", attempt))).ResultAck;

        Assert.Equal((AckStatus.Accepted, AckStatus.Duplicate), (first.Status, second.Status));
        Assert.Equal(("succeeded", "result-1"), (AttemptState(db, attempt), db.Scalar($"SELECT result_id FROM attempts WHERE id = '{attempt.AttemptId}'")));
        Assert.Equal(1L, db.Scalar($"SELECT count(*) FROM state_transitions WHERE entity_id = '{attempt.AttemptId}' AND to_state = 'succeeded'"));
        Assert.Equal(0L, db.Scalar("SELECT count(*) FROM attempt_rejected_results"));
    }

    [Fact]
    public void ADR_007_rule_8_an_attempt_is_interrupted_only_when_the_agent_had_processed_its_dispatch()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Hub.Dispatch(session, db.NewStepRun(), new DispatchMessage()).Dispatch.Attempt;

        // A heartbeat built before the agent processed the dispatch does not list it: nothing happens (DEC-62).
        db.Hub.Receive(session, SessionDatabase.Heartbeat(1, attempt.DispatchSeq - 1));
        Assert.Equal("dispatched", AttemptState(db, attempt));

        // Once the agent says it processed that dispatch and still does not list it, the attempt is interrupted.
        db.Hub.Receive(session, SessionDatabase.Heartbeat(2, attempt.DispatchSeq));
        Assert.Equal(("failed", "failed"), (AttemptState(db, attempt), StepState(db, attempt)));
    }

    [Fact]
    public void CA_009_1_a_dispatch_the_agent_never_received_returns_to_pending_on_its_next_hello()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        // Recorded, then the stream ended (or the core stopped) before the agent received it.
        var lost = db.Hub.Dispatch(session, db.NewStepRun(), new DispatchMessage()).Dispatch.Attempt;

        var again = db.Hub.Open("fp-agent-a", SessionDatabase.Hello(lastDispatchSeq: lost.DispatchSeq - 1));

        Assert.Equal(("refused", "pending"), (AttemptState(db, lost), StepState(db, lost)));
        Assert.Equal(0L, db.Scalar($"SELECT s.attempts_used FROM step_runs s JOIN attempts t ON t.step_run_id = s.id WHERE t.id = '{lost.AttemptId}'"));
        Assert.Equal("dispatch_undelivered", db.Scalar($"SELECT cause FROM state_transitions WHERE entity_id = '{lost.AttemptId}' AND to_state = 'refused'"));
        // A later dispatch moves the agent past that sequence number: the old attempt is no longer live, so it
        // cannot be taken for one the agent received and lost.
        var next = db.Hub.Dispatch(again.Session!, db.NewStepRun(), new DispatchMessage()).Dispatch.Attempt;
        db.Hub.Receive(again.Session!, SessionDatabase.Heartbeat(1, next.DispatchSeq, next));
        Assert.Equal(("refused", "dispatched"), (AttemptState(db, lost), AttemptState(db, next)));
    }

    [Fact]
    public void ADR_007_rule_9_a_refused_dispatch_returns_the_step_to_pending_without_a_try()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Hub.Dispatch(session, db.NewStepRun(), new DispatchMessage()).Dispatch.Attempt;

        db.Hub.Receive(session, new AgentMessage { Refused = new DispatchRefused { Attempt = attempt, Reason = RefusalReason.NoFreeSlot } });

        Assert.Equal(("refused", "pending"), (AttemptState(db, attempt), StepState(db, attempt)));
        Assert.Null(db.Scalar($"SELECT number FROM attempts WHERE id = '{attempt.AttemptId}'"));
        Assert.Equal(0L, db.Scalar($"SELECT s.attempts_used FROM step_runs s JOIN attempts t ON t.step_run_id = s.id WHERE t.id = '{attempt.AttemptId}'"));
        // A refusal after the process started is not a refusal: the attempt is no longer dispatched.
        var running = db.Running(session);
        db.Hub.Receive(session, new AgentMessage { Refused = new DispatchRefused { Attempt = running } });
        Assert.Equal("running", AttemptState(db, running));
    }

    [Theory]
    [InlineData(RefusalReason.DiskQuota, "agent_disk_quota")]
    [InlineData(RefusalReason.Draining, "agent_draining")]
    public void RF_010_an_agent_that_refuses_for_its_disk_quota_or_its_drain_gets_no_new_step_for_a_while(RefusalReason reason, string cause)
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Hub.Dispatch(session, db.NewStepRun(), new DispatchMessage()).Dispatch.Attempt;

        db.Hub.Receive(session, new AgentMessage { Refused = new DispatchRefused { Attempt = attempt, Reason = reason } });

        Assert.Equal(("refused", "pending"), (AttemptState(db, attempt), StepState(db, attempt)));
        Assert.Equal(cause, db.Scalar($"SELECT cause FROM state_transitions WHERE entity_id = '{attempt.AttemptId}' AND to_state = 'refused'"));
        Assert.True(Assert.Single(db.Hub.OpenSessions()).Session.Paused);
        db.Clock.Now += new AgentSessionOptions().RefusalPause;
        Assert.False(Assert.Single(db.Hub.OpenSessions()).Session.Paused);
    }

    [Fact]
    public void ADR_007_rule_6_only_the_agent_that_holds_the_attempt_completes_it()
    {
        using var db = new SessionDatabase();
        var a = db.Connect();
        var b = db.Connect("fp-agent-b");
        var attempt = db.Running(a);

        Assert.Equal(AckStatus.Stale, Assert.Single(db.Hub.Receive(b, SessionDatabase.Result("from-b", attempt))).ResultAck.Status);
        Assert.Equal("wrong_agent", db.Scalar("SELECT reason FROM attempt_rejected_results WHERE result_id = 'from-b'"));
        var forged = new AttemptRef { AttemptId = attempt.AttemptId, DispatchSeq = attempt.DispatchSeq + 100 };
        Assert.Equal(AckStatus.Stale, Assert.Single(db.Hub.Receive(a, SessionDatabase.Result("forged", forged))).ResultAck.Status);
        Assert.Equal("obsolete", db.Scalar("SELECT reason FROM attempt_rejected_results WHERE result_id = 'forged'"));
        var unknown = new AttemptRef { AttemptId = "no-such-attempt", DispatchSeq = 1 };
        Assert.Equal(AckStatus.Stale, Assert.Single(db.Hub.Receive(a, SessionDatabase.Result("ghost", unknown))).ResultAck.Status);

        Assert.Equal(AckStatus.Accepted, Assert.Single(db.Hub.Receive(a, SessionDatabase.Result("ok", attempt, Outcome.Failed))).ResultAck.Status);
        Assert.Equal(("failed", "internal"), (AttemptState(db, attempt), db.Scalar($"SELECT failure_category FROM attempts WHERE id = '{attempt.AttemptId}'")));
        Assert.Equal(AckStatus.Stale, Assert.Single(db.Hub.Receive(a, SessionDatabase.Result("late", attempt))).ResultAck.Status);
        Assert.Equal("wrong_state", db.Scalar("SELECT reason FROM attempt_rejected_results WHERE result_id = 'late'"));
    }

    [Theory]
    [InlineData(Outcome.Cancelled, FailureCategory.Unspecified, "cancelled", null)]
    [InlineData(Outcome.Failed, FailureCategory.Transient, "failed", "transient")]
    [InlineData(Outcome.Failed, FailureCategory.Timeout, "failed", "timeout")]
    [InlineData(Outcome.Failed, FailureCategory.Permanent, "failed", "permanent")]
    [InlineData(Outcome.Failed, FailureCategory.Interrupted, "failed", "interrupted")]
    public void RF_003_a_result_carries_its_outcome_and_category(Outcome outcome, FailureCategory category, string state, string? recorded)
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Hub.Dispatch(session, db.NewStepRun(), new DispatchMessage()).Dispatch.Attempt;
        var message = SessionDatabase.Result("r", attempt, outcome);
        message.Result.FailureCategory = category;

        // The result may overtake AttemptStarted: the attempt still goes through running.
        db.Hub.Receive(session, message);

        Assert.Equal((state, recorded), (AttemptState(db, attempt), db.Scalar($"SELECT failure_category FROM attempts WHERE id = '{attempt.AttemptId}'") as string));
        Assert.Equal(state, StepState(db, attempt));
    }

    [Fact]
    public void ADR_007_logs_are_stored_only_for_attempts_of_the_agent()
    {
        using var db = new SessionDatabase();
        var a = db.Connect();
        var b = db.Connect("fp-agent-b");
        var attempt = db.Running(a);
        var batch = new LogBatch { Attempt = attempt };
        batch.Lines.Add(new LogLine { Seq = 1, Message = "one", Level = LogLevel.Info, Source = LogSource.Step });
        batch.Lines.Add(new LogLine { Seq = 2, Message = "two", Level = LogLevel.Error, Source = LogSource.Stderr });
        batch.Lines.Add(new LogLine { Seq = 4, Message = "four", Level = LogLevel.Debug, Source = LogSource.Agent });

        Assert.Equal(0UL, Assert.Single(db.Hub.Receive(b, new AgentMessage { Logs = batch })).LogAck.StoredThroughSeq);
        Assert.False(db.Logs.Lines.ContainsKey(attempt.AttemptId));
        Assert.Equal(2UL, Assert.Single(db.Hub.Receive(a, new AgentMessage { Logs = batch })).LogAck.StoredThroughSeq);
        Assert.Equal(["info:step:one", "error:stderr:two", "debug:agent:four"], db.Logs.Lines[attempt.AttemptId].Values.Select(l => $"{l.Level}:{l.Source}:{l.Message}"));
    }

    [Fact]
    public void ADR_007_the_lease_is_shorter_than_the_time_to_loss()
    {
        Assert.Throws<ArgumentException>(() => new SessionDatabase(new AgentSessionOptions { LeaseMs = 10000, LostAfterMs = 10000 }));
    }

    [Theory]
    [InlineData("""{"total":"10.50","at":"2026-11-05T09:00:00-03:00[America/Sao_Paulo]","tags":["a","b"]}""", "succeeded", null, "result")]
    [InlineData("""{"total":10.5,"at":"2026-11-05T09:00:00Z","tags":[]}""", "failed", "permanent", "outputs_mismatch")]
    [InlineData("""{"total":"1","at":"2026-11-05 09:00","tags":[]}""", "failed", "permanent", "outputs_mismatch")]
    [InlineData("""{"total":"1","at":"2026-11-05T09:00:00Z"}""", "failed", "permanent", "outputs_mismatch")]
    [InlineData("""{"total":"1","at":"2026-11-05T09:00:00Z","tags":[],"extra":1}""", "failed", "permanent", "outputs_mismatch")]
    [InlineData("""[1,2]""", "failed", "permanent", "outputs_mismatch")]
    public void CA_004_6_an_output_that_does_not_match_its_declared_type_fails_the_step_as_permanent(string outputs, string state, string? category, string cause)
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.Typed);

        var ack = Assert.Single(db.Hub.Receive(session, SessionDatabase.Result("r-1", attempt, outputsJson: outputs))).ResultAck;

        // The result itself is accepted (the agent's outbox empties); the step fails, it is not retried as transient.
        Assert.Equal(AckStatus.Accepted, ack.Status);
        Assert.Equal((state, category), (AttemptState(db, attempt), db.Scalar($"SELECT failure_category FROM attempts WHERE id = '{attempt.AttemptId}'") as string));
        Assert.Equal((state, category), (StepState(db, attempt), db.Scalar($"SELECT failure_category FROM step_runs WHERE id = (SELECT step_run_id FROM attempts WHERE id = '{attempt.AttemptId}')") as string));
        Assert.Equal(cause, db.Scalar($"SELECT cause FROM state_transitions WHERE entity_id = '{attempt.AttemptId}' ORDER BY id DESC LIMIT 1"));
    }

    [Fact]
    public void CA_004_6_a_step_whose_manifest_the_core_cannot_read_fails_as_internal()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.Unknown);

        Assert.Equal(AckStatus.Accepted, Assert.Single(db.Hub.Receive(session, SessionDatabase.Result("r-1", attempt))).ResultAck.Status);

        Assert.Equal(("failed", "internal"), (AttemptState(db, attempt), db.Scalar($"SELECT failure_category FROM attempts WHERE id = '{attempt.AttemptId}'") as string));
        Assert.Equal("manifest_unavailable", db.Scalar($"SELECT cause FROM state_transitions WHERE entity_id = '{attempt.AttemptId}' ORDER BY id DESC LIMIT 1"));
    }

    [Fact]
    public void CA_004_6_failed_and_cancelled_results_are_not_checked_against_the_manifest()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var failed = db.Running(session, SessionDatabase.Typed);
        var cancelled = db.Running(session, SessionDatabase.Typed);
        var failure = SessionDatabase.Result("r-f", failed, Outcome.Failed, outputsJson: "not json");
        failure.Result.FailureCategory = FailureCategory.Transient;

        db.Hub.Receive(session, failure);
        db.Hub.Receive(session, SessionDatabase.Result("r-c", cancelled, Outcome.Cancelled, outputsJson: "not json"));

        Assert.Equal(("failed", "transient"), (AttemptState(db, failed), db.Scalar($"SELECT failure_category FROM attempts WHERE id = '{failed.AttemptId}'") as string));
        Assert.Equal("cancelled", AttemptState(db, cancelled));
    }
}
