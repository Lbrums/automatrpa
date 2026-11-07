using System.Collections.Concurrent;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Scheduling.Dispatch;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>RF-008: the persistent queue with strict priority and the global limit (CA-008.1).</summary>
public class RunDispatcherTests
{
    private static void Finish(QueueDatabase db, string runId) =>
        db.Execute($"UPDATE runs SET state = 'succeeded' WHERE id = '{runId}' AND state = 'running';");

    [Fact]
    public void CA_008_1_with_the_global_limit_reached_new_runs_wait_and_leave_by_priority_then_arrival()
    {
        using var db = new QueueDatabase();
        var queue = db.Queue();
        var dispatcher = new RunDispatcher(queue, new DispatchLimits(2));
        var first = queue.Enqueue(QueueDatabase.Request(RunPriority.Normal));
        var second = queue.Enqueue(QueueDatabase.Request(RunPriority.Low));
        Assert.Equal([first, second], dispatcher.DispatchAvailable().Select(r => r.RunId));

        // The limit is reached: everything that arrives now waits, whatever its priority.
        var arrivals = new[] { RunPriority.Low, RunPriority.Normal, RunPriority.High, RunPriority.Normal, RunPriority.High, RunPriority.Low }
            .Select(p => (Priority: p, Id: queue.Enqueue(QueueDatabase.Request(p))))
            .ToList();
        Assert.Empty(dispatcher.DispatchAvailable());
        Assert.Equal(6L, db.Scalar("SELECT count(*) FROM runs WHERE state = 'queued'"));

        // Each free place takes the next run in the order priority, then arrival.
        var left = new List<string>();
        var running = new Queue<string>([first, second]);
        while (left.Count < arrivals.Count)
        {
            Finish(db, running.Dequeue());
            var started = Assert.Single(dispatcher.DispatchAvailable());
            left.Add(started.RunId);
            running.Enqueue(started.RunId);
            Assert.Equal(2L, db.Scalar("SELECT count(*) FROM runs WHERE state = 'running'"));
        }

        var expected = arrivals.Select((a, i) => (a.Priority, Arrival: i, a.Id)).OrderBy(a => a.Priority).ThenBy(a => a.Arrival).Select(a => a.Id);
        Assert.Equal(expected, left);
        Assert.Equal(8L, db.Scalar("SELECT count(*) FROM state_transitions WHERE cause = 'dispatch' AND to_state = 'running'"));
    }

    [Fact]
    public void CA_008_1_concurrent_dispatchers_never_start_more_runs_than_the_limit()
    {
        using var db = new QueueDatabase();
        var producer = db.Queue();
        var ids = Enumerable.Range(0, 20).Select(i => producer.Enqueue(QueueDatabase.Request(i % 3 == 0 ? RunPriority.High : RunPriority.Normal))).ToList();
        var queues = Enumerable.Range(0, 4).Select(_ => db.Queue()).ToList();
        var started = new ConcurrentBag<DispatchedRun>();

        for (var round = 0; round < 3; round++)
        {
            Parallel.ForEach(queues, new ParallelOptions { MaxDegreeOfParallelism = queues.Count }, queue =>
            {
                foreach (var run in new RunDispatcher(queue, new DispatchLimits(3)).DispatchAvailable())
                {
                    started.Add(run);
                }
            });

            Assert.Equal(3L, db.Scalar("SELECT count(*) FROM runs WHERE state = 'running'"));
            Assert.Equal(3 * (round + 1), started.Count);
            db.Execute("UPDATE runs SET state = 'succeeded' WHERE state = 'running';");
        }

        Assert.Equal(started.Count, started.Select(r => r.RunId).Distinct().Count());
        var expected = ids.Select((id, i) => (id, high: i % 3 == 0, i)).OrderBy(r => r.high ? 0 : 1).ThenBy(r => r.i).Take(9).Select(r => r.id);
        Assert.Equal(expected.Order(), started.Select(r => r.RunId).Order());
    }

    [Fact]
    public void RF_008_a_queued_run_is_persisted_with_its_arrival_order_and_history()
    {
        using var db = new QueueDatabase();
        var queue = db.Queue();
        var a = queue.Enqueue(QueueDatabase.Request(RunPriority.High));
        var b = queue.Enqueue(QueueDatabase.Request(RunPriority.Low));

        Assert.True(Guid.TryParse(a, out var guid) && guid.Version == 7);
        Assert.True((long)db.Scalar($"SELECT queue_seq FROM runs WHERE id = '{a}'")! < (long)db.Scalar($"SELECT queue_seq FROM runs WHERE id = '{b}'")!);
        Assert.Equal($"runs/2026/11/{a}", db.Scalar($"SELECT store_path FROM runs WHERE id = '{a}'"));
        Assert.Equal("api", db.Scalar($"SELECT trigger_kind FROM runs WHERE id = '{a}'"));
        Assert.Equal("enqueued", db.Scalar($"SELECT cause FROM state_transitions WHERE entity_id = '{a}' AND from_state IS NULL"));

        // A new connection, as after a restart of the core, sees the same queue in the same order.
        var started = new RunDispatcher(db.Queue(), new DispatchLimits(1)).DispatchAvailable();
        Assert.Equal(new DispatchedRun(a, RunPriority.High, 1), Assert.Single(started));
        Assert.Equal(db.Clock.Now.ToUnixTimeMilliseconds(), db.Scalar($"SELECT started_at FROM runs WHERE id = '{a}'"));
    }

    [Fact]
    public void RF_008_every_trigger_kind_and_priority_is_stored()
    {
        using var db = new QueueDatabase();
        var queue = db.Queue();
        foreach (var trigger in Enum.GetValues<TriggerKind>())
        {
            queue.Enqueue(QueueDatabase.Request(RunPriority.Normal) with { Trigger = trigger });
        }

        Assert.Equal(6L, db.Scalar("SELECT count(DISTINCT trigger_kind) FROM runs"));
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.Enqueue(QueueDatabase.Request((RunPriority)9)));
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.Enqueue(QueueDatabase.Request(RunPriority.Low) with { Trigger = (TriggerKind)9 }));
        Assert.Throws<ArgumentException>(() => queue.Enqueue(QueueDatabase.Request(RunPriority.Low) with { TriggeredBy = " " }));
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.StartNext(0));
        Assert.Equal(6L, db.Scalar("SELECT count(*) FROM runs"));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 5)]
    [InlineData(8, 10)]
    [InlineData(16, 20)]
    [InlineData(64, 20)]
    public void RNF_014_the_installer_default_is_one_and_a_quarter_runs_per_vcpu_up_to_20(int processors, int limit)
    {
        Assert.Equal(limit, DispatchLimits.InstallerDefault(processors).GlobalLimit);
    }

    [Fact]
    public void RF_008_limits_below_one_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DispatchLimits(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DispatchLimits.InstallerDefault(0));
    }
}
