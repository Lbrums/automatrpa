using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Orchestration.Idempotency;
using AutomatRpa.Core.Orchestration.Queue;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Dispatch;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>RF-008: the limit of each flow, the overlap policies, the maximum wait in the queue and the queue across a
/// restart of the core (CA-008.2, CA-008.5, CA-008.6, CA-008.7), on the orchestration module's queue over a real
/// SQLite file, as the host wires it.</summary>
public sealed class RunQueuePolicyTests
{
    private static void Finish(QueueDatabase db, string runId) =>
        db.Execute($"UPDATE runs SET state = 'succeeded' WHERE id = '{runId}' AND state = 'running';");

    private static List<string> Started(RunDispatcher dispatcher) => [.. dispatcher.DispatchAvailable().Select(r => r.RunId)];

    private static long Count(QueueDatabase db, string where) => (long)db.Scalar("SELECT count(*) FROM runs WHERE " + where)!;

    [Fact]
    public void CA_008_2_the_limit_of_a_flow_holds_while_other_flows_take_the_free_places()
    {
        using var db = new QueueDatabase();
        db.Settings("flow-test", "allow", limit: 2);
        db.Settings("flow-other", "allow");
        var queue = db.Queue();
        var dispatcher = new RunDispatcher(queue, new DispatchLimits(5));
        var limited = Enumerable.Range(0, 4).Select(_ => queue.Enqueue(QueueDatabase.Request(RunPriority.High))).ToList();
        var others = Enumerable.Range(0, 2).Select(_ => queue.Enqueue(QueueDatabase.Request(RunPriority.Low, "flow-other"))).ToList();

        // Two of the limited flow leave first (priority), then the low runs of the other flow skip the two that wait.
        Assert.Equal([limited[0], limited[1], others[0], others[1]], Started(dispatcher));
        // A global place is free, but the flow is at its limit.
        Assert.Empty(Started(dispatcher));
        Assert.Equal(2L, Count(db, "flow_id = 'flow-test' AND state = 'running'"));
        Assert.True(queue.FlowAtLimit("flow-test"));
        Assert.False(queue.FlowAtLimit("flow-other"));

        Finish(db, others[0]);
        Assert.Empty(Started(dispatcher));
        Finish(db, limited[0]);
        Assert.Equal([limited[2]], Started(dispatcher));
        Finish(db, limited[1]);
        Assert.Equal([limited[3]], Started(dispatcher));
        Assert.Equal(2L, Count(db, "flow_id = 'flow-test' AND state = 'running'"));
    }

    [Fact]
    public void CA_008_2_without_a_limit_of_the_flow_only_the_global_limit_applies()
    {
        using var db = new QueueDatabase();
        var queue = db.Queue();
        var ids = Enumerable.Range(0, 4).Select(_ => queue.Enqueue(QueueDatabase.Request(RunPriority.Normal))).ToList();

        Assert.Equal(ids[..3], Started(new RunDispatcher(queue, new DispatchLimits(3))));
        Assert.False(queue.FlowAtLimit("flow-test"));
        Assert.Equal(1L, Count(db, "state = 'queued'"));
    }

    [Fact]
    public void CA_008_5_allow_queues_every_request_and_runs_them_side_by_side_up_to_the_limit_of_the_flow()
    {
        using var db = new QueueDatabase();
        db.Settings("flow-test", "allow", limit: 2);
        var queue = db.Queue();
        var dispatcher = new RunDispatcher(queue, new DispatchLimits(10));
        var ids = Enumerable.Range(0, 3).Select(_ => queue.Enqueue(QueueDatabase.Request(RunPriority.Normal))).ToList();

        Assert.Equal(ids[..2], Started(dispatcher));
        Assert.Equal("queued", db.Scalar($"SELECT state FROM runs WHERE id = '{ids[2]}'"));
        Finish(db, ids[0]);
        Assert.Equal([ids[2]], Started(dispatcher));

        // The record: every request is a run with its creation in the state history, by who asked.
        Assert.Equal(3L, db.Scalar("SELECT count(*) FROM state_transitions WHERE from_state IS NULL AND cause = 'enqueued' AND actor = 'service:test-client'"));
        Assert.Equal(3L, db.Scalar("SELECT count(*) FROM state_transitions WHERE to_state = 'running' AND cause = 'dispatch'"));
    }

    [Fact]
    public void CA_008_5_queue_holds_a_new_request_until_the_earlier_run_of_the_flow_ends()
    {
        using var db = new QueueDatabase();
        // flow-other has no settings: queue is the default (Data model, flow_settings.overlap_policy).
        var queue = db.Queue();
        var dispatcher = new RunDispatcher(queue, new DispatchLimits(10));
        var first = queue.Enqueue(QueueDatabase.Request(RunPriority.Low, "flow-other"));
        Assert.Equal([first], Started(dispatcher));
        var second = queue.Enqueue(QueueDatabase.Request(RunPriority.High, "flow-other"));
        var third = queue.Enqueue(QueueDatabase.Request(RunPriority.Normal, "flow-other"));
        var elsewhere = queue.Enqueue(QueueDatabase.Request(RunPriority.Low));

        // The new requests of the flow wait, whatever their priority; another flow's run starts at once.
        Assert.Equal([elsewhere], Started(dispatcher));
        Assert.True(queue.FlowAtLimit("flow-other"));
        Finish(db, first);
        Assert.Equal([second], Started(dispatcher));
        Assert.Empty(Started(dispatcher));
        Finish(db, second);
        Assert.Equal([third], Started(dispatcher));

        // A later limit of the flow does not change the policy: one run at a time.
        db.Settings("flow-other", "queue", limit: 5);
        var fourth = queue.Enqueue(QueueDatabase.Request(RunPriority.High, "flow-other"));
        Assert.Empty(Started(dispatcher));
        Finish(db, third);
        Assert.Equal([fourth], Started(dispatcher));

        // The record: each run of the flow is created on request and started only after the one before it ended.
        Assert.Equal(4L, db.Scalar("SELECT count(*) FROM state_transitions WHERE entity_id IN (SELECT id FROM runs WHERE flow_id = 'flow-other') AND cause = 'enqueued'"));
        Assert.Equal(0L, Count(db, "flow_id = 'flow-other' AND state = 'queued'"));
    }

    [Fact]
    public void CA_008_5_drop_discards_a_request_while_the_flow_has_a_run_and_records_the_drop()
    {
        using var db = new QueueDatabase();
        db.Settings("flow-other", "drop");
        var (queue, connection) = db.QueueWithConnection();
        var audit = new AuditTrail(connection, db.Clock);
        var dispatcher = new RunDispatcher(queue, new DispatchLimits(10));
        var request = QueueDatabase.Request(RunPriority.Normal, "flow-other");
        RunTrigger Trigger(RunRequest r) => queue.Trigger(r, null, dropped: active => audit.Append(new AuditEntry("service_account", "sa-1", "service:test-client",
            "run.dropped", "flow", r.FlowId, "other_flow", "env-test", "api", "allowed", "corr-1", $"{{\"activeRunIds\":[\"{string.Join("\",\"", active)}\"]}}")));

        var first = Trigger(request);
        Assert.False(first.Dropped);
        var queued = Trigger(request);
        Assert.Equal([first.RunId], Started(dispatcher));
        var running = Trigger(request);

        // Dropped while the first run was queued and while it ran: no run, no run directory, one audit record each.
        foreach (var dropped in new[] { queued, running })
        {
            Assert.True(dropped.Dropped);
            Assert.Equal(string.Empty, dropped.RunId);
            Assert.Equal([first.RunId], dropped.DroppedBecauseOf);
        }

        Assert.Equal(1L, Count(db, "flow_id = 'flow-other'"));
        Assert.Single(Directory.GetDirectories(Path.Combine(db.DataDirectory, "runs"), "*", SearchOption.AllDirectories), d => Path.GetFileName(d).Length == 36);
        Assert.Equal(2L, db.Scalar($"SELECT count(*) FROM audit_events WHERE action = 'run.dropped' AND target_id = 'flow-other' AND detail LIKE '%{first.RunId}%'"));
        var thrown = Assert.Throws<RunDroppedException>(() => queue.Enqueue(request));
        Assert.Equal("flow-other", thrown.FlowId);
        Assert.Equal([first.RunId], thrown.ActiveRunIds);

        // A subflow call is never dropped (its parent waits for it); once the flow has no run, a request is taken.
        var subflow = Trigger(request with { Trigger = TriggerKind.Subflow });
        Assert.False(subflow.Dropped);
        Finish(db, first.RunId);
        Assert.True(Trigger(request).Dropped);
        Assert.Equal([subflow.RunId], Started(dispatcher));
        Finish(db, subflow.RunId);
        var later = Trigger(request);
        Assert.False(later.Dropped);
        Assert.Equal(3L, Count(db, "flow_id = 'flow-other'"));
        Assert.Equal(3L, db.Scalar("SELECT count(*) FROM audit_events WHERE action = 'run.dropped'"));
    }

    [Fact]
    public void CA_008_6_a_run_that_waits_longer_than_the_maximum_ends_as_expired()
    {
        using var db = new QueueDatabase();
        db.Settings("flow-other", "allow", waitMs: 60_000);
        var queue = db.Queue();
        var dispatcher = new RunDispatcher(queue, new DispatchLimits(1));
        var busy = queue.Enqueue(QueueDatabase.Request(RunPriority.Normal));
        Assert.Equal([busy], Started(dispatcher));
        var start = db.Clock.Now;
        var early = queue.Enqueue(QueueDatabase.Request(RunPriority.High, "flow-other"));
        db.Clock.Now = start.AddSeconds(30);
        var late = queue.Enqueue(QueueDatabase.Request(RunPriority.High, "flow-other"));
        var unlimited = queue.Enqueue(QueueDatabase.Request(RunPriority.Low));
        Assert.Equal(start.AddMinutes(1).ToUnixTimeMilliseconds(), db.Scalar($"SELECT queue_deadline_at FROM runs WHERE id = '{early}'"));
        Assert.Equal(DBNull.Value, db.Scalar($"SELECT queue_deadline_at FROM runs WHERE id = '{unlimited}'"));

        // At the deadline the run still waits; one millisecond later it expires, even if a place frees in that pass.
        db.Clock.Now = start.AddMinutes(1);
        Assert.Empty(Started(dispatcher));
        Assert.Equal("queued", db.Scalar($"SELECT state FROM runs WHERE id = '{early}'"));
        db.Clock.Now = start.AddMinutes(1).AddMilliseconds(1);
        Finish(db, busy);
        Assert.Equal([late], Started(dispatcher));

        Assert.Equal("expired", db.Scalar($"SELECT state FROM runs WHERE id = '{early}'"));
        Assert.Equal(db.Clock.Now.ToUnixTimeMilliseconds(), db.Scalar($"SELECT finished_at FROM runs WHERE id = '{early}'"));
        Assert.Equal(DBNull.Value, db.Scalar($"SELECT started_at FROM runs WHERE id = '{early}'"));
        Assert.Equal(("queued", RunQueueStore.ExpiredCause, "system"), (
            db.Scalar($"SELECT from_state FROM state_transitions WHERE entity_id = '{early}' AND to_state = 'expired'"),
            db.Scalar($"SELECT cause FROM state_transitions WHERE entity_id = '{early}' AND to_state = 'expired'"),
            db.Scalar($"SELECT actor FROM state_transitions WHERE entity_id = '{early}' AND to_state = 'expired'")));
        using (var store = RunStore.Open(new RunDataRoot(db.DataDirectory).RunDirectory((string)db.Scalar($"SELECT store_path FROM runs WHERE id = '{early}'")!)))
        {
            var result = store.Result();
            Assert.Equal(("expired", """{"code":"queue_wait_exceeded"}"""), (result!.Value.Status, result.Value.Message));
        }

        // A run without a maximum wait never expires; an expired run is never started.
        db.Clock.Now = start.AddDays(30);
        Assert.Empty(queue.ExpireOverdue());
        Finish(db, late);
        Assert.Equal([unlimited], Started(dispatcher));
        Assert.Equal(1L, Count(db, "state = 'expired'"));
    }

    [Fact]
    public void RF_008_settings_outside_their_ranges_are_refused_and_a_change_is_versioned()
    {
        using var db = new QueueDatabase();
        using var connection = PlatformDatabase.Open(db.Path);
        var store = new FlowSettingsStore(connection, db.Clock);
        Assert.Equal((FlowSettingsRecord.Defaults, 0L), (store.Read("flow-other").Settings, store.Read("flow-other").Version));
        foreach (var bad in new[]
        {
            new FlowSettingsRecord(0, "allow", null, "normal"), new FlowSettingsRecord(null, "allow", 0, "normal"),
            new FlowSettingsRecord(null, "skip", null, "normal"), new FlowSettingsRecord(null, "queue", null, "urgent"),
        })
        {
            Assert.Throws<ArgumentException>(() => store.Write("flow-other", bad, null, "tester"));
        }

        var written = store.Write("flow-other", new FlowSettingsRecord(2, "allow", 1000, "high"), 0, "tester")!;
        Assert.Equal((1L, "tester", db.Clock.Now.ToUnixTimeMilliseconds()), (written.Version, written.UpdatedBy, written.UpdatedAt));
        Assert.Null(store.Write("flow-other", FlowSettingsRecord.Defaults, 0, "tester"));
        Assert.Equal(2L, store.Write("flow-other", FlowSettingsRecord.Defaults, 1, "tester")!.Version);
        Assert.Throws<ArgumentOutOfRangeException>(() => new StepRunWaits(connection).RecordWait("step", (StepWaitReason)9));
    }

    [Fact]
    public void CA_008_7_the_queue_survives_a_restart_of_the_core_without_losing_or_duplicating_requests()
    {
        using var db = new QueueDatabase();
        var before = db.Queue();
        var priorities = new[] { RunPriority.Low, RunPriority.High, RunPriority.Normal, RunPriority.High, RunPriority.Low, RunPriority.Normal };
        var claim = new IdempotencyClaim("user:u-1:runs.create", "fake-key-0001", "sha256:01", TimeSpan.FromHours(24));
        var claimed = before.Trigger(QueueDatabase.Request(RunPriority.Normal), claim).RunId;
        var arrivals = new List<(RunPriority Priority, string Id)> { (RunPriority.Normal, claimed) };
        arrivals.AddRange(priorities.Select(p => (p, before.Enqueue(QueueDatabase.Request(p)))));
        var first = Assert.Single(Started(new RunDispatcher(before, new DispatchLimits(1))));
        Assert.Equal(arrivals.First(a => a.Priority == RunPriority.High).Id, first);

        // The core stops: every connection closes. A new core opens the same file.
        db.CloseQueues();
        var after = db.Queue();

        // The client repeats its request after the restart: the same run, nothing new.
        var repeated = after.Trigger(QueueDatabase.Request(RunPriority.Normal), claim);
        Assert.Equal((claimed, true), (repeated.RunId, repeated.Replayed));
        var newcomer = after.Enqueue(QueueDatabase.Request(RunPriority.Normal));
        Assert.True((long)db.Scalar($"SELECT queue_seq FROM runs WHERE id = '{newcomer}'")! > arrivals.Max(a => (long)db.Scalar($"SELECT queue_seq FROM runs WHERE id = '{a.Id}'")!));
        Assert.Equal((long)(arrivals.Count + 1), Count(db, "1 = 1"));
        Assert.Equal(1L, Count(db, "state = 'running'"));

        // Every request leaves the queue once, in the order priority, then arrival.
        var left = Started(new RunDispatcher(after, new DispatchLimits(20)));
        var expected = arrivals.Where(a => a.Id != first).Append((Priority: RunPriority.Normal, Id: newcomer)).Select((a, i) => (a.Priority, Arrival: i, a.Id))
            .OrderBy(a => a.Priority).ThenBy(a => a.Arrival).Select(a => a.Id);
        Assert.Equal(expected, left);
        Assert.Equal(left.Count, left.Distinct().Count());
        Assert.Empty(Started(new RunDispatcher(after, new DispatchLimits(20))));
        Assert.Equal((long)(arrivals.Count + 1), Count(db, "state = 'running'"));
        Assert.Equal((long)(arrivals.Count + 1), db.Scalar("SELECT count(*) FROM state_transitions WHERE to_state = 'running' AND cause = 'dispatch'"));
    }
}

