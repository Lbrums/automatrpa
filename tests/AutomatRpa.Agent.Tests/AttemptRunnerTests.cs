using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Tests;

/// <summary>The agent's attempts (ADR-007 Part 1, rules 3, 7, 8 and 9; RF-009).</summary>
public sealed class AttemptRunnerTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("arp-agent-").FullName;
    private readonly FakeLauncher launcher = new();

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private AttemptRunner Runner(uint slots = 2) => new(launcher, new AgentStateStore(directory), slots, TimeProvider.System);

    private static Dispatch Dispatch(ulong seq, string step = "step-1", uint graceMs = 5000) => new()
    {
        Attempt = new AttemptRef { AttemptId = $"attempt-{seq}", DispatchSeq = seq },
        StepRunId = step,
        CancelGraceMs = graceMs,
    };

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(condition());
    }

    [Fact]
    public async Task ADR_007_rule_8_a_dispatch_is_recorded_on_disk_before_its_process_starts()
    {
        var runner = Runner();
        var sent = new Sent();
        await runner.OnSessionAsync(sent.Send, TestContext.Current.CancellationToken);

        await runner.OnDispatchAsync(Dispatch(7), true, sent.Send, TestContext.Current.CancellationToken);

        Assert.Equal(7UL, new AgentStateStore(directory).LastDispatchSeq);
        Assert.Equal([AgentMessage.BodyOneofCase.Started], sent.Kinds());
        Assert.Equal(["attempt-7"], runner.InFlight.Select(a => a.AttemptId));
        Assert.Equal(1, runner.Busy);
    }

    [Fact]
    public async Task ADR_007_rule_8_an_attempt_whose_process_is_starting_is_in_flight_once_its_dispatch_counts_as_received()
    {
        // A heartbeat sent while the process starts must not report the dispatch as received and the attempt as
        // gone: the core would interrupt a step that is starting (CA-009.1 on Windows).
        var runner = Runner();
        var sent = new Sent();
        await runner.OnSessionAsync(sent.Send, TestContext.Current.CancellationToken);
        launcher.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var dispatching = runner.OnDispatchAsync(Dispatch(5), true, sent.Send, TestContext.Current.CancellationToken);
        await Until(() => runner.LastDispatchSeq == 5);

        Assert.Equal(["attempt-5"], runner.InFlight.Select(a => a.AttemptId));
        Assert.Equal(0, runner.Busy);
        launcher.Gate.SetResult();
        await dispatching;
        Assert.Equal(["attempt-5"], runner.InFlight.Select(a => a.AttemptId));
        Assert.Equal(1, runner.Busy);
    }

    [Fact]
    public async Task ADR_007_rule_8_an_attempt_moving_between_starting_running_and_the_outbox_is_always_in_flight()
    {
        // A heartbeat reads the attempts while they move from starting to running to the outbox. Whatever the
        // timing, every dispatch the agent has processed is either reported in flight or answered (rule 8).
        var runner = Runner(slots: 1000);
        var sent = new Sent();
        await runner.OnSessionAsync(sent.Send, TestContext.Current.CancellationToken);
        using var done = new CancellationTokenSource();
        var missed = 0;
        var reader = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                var seq = runner.LastDispatchSeq;
                var inFlight = runner.InFlight.Select(a => a.DispatchSeq).ToHashSet();
                for (var s = 1UL; s <= seq; s++)
                {
                    if (!inFlight.Contains(s))
                    {
                        Interlocked.Increment(ref missed);
                    }
                }
            }
        }, TestContext.Current.CancellationToken);

        for (var i = 1UL; i <= 300; i++)
        {
            await runner.OnDispatchAsync(Dispatch(i, $"step-{i}"), true, sent.Send, TestContext.Current.CancellationToken);
            launcher.Started[$"attempt-{i}"].Finish(new StepOutcome(Outcome.Succeeded));
        }

        await Until(() => runner.Busy == 0);

        await done.CancelAsync();
        await reader;
        Assert.Equal(0, missed);
    }

    [Fact]
    public async Task CA_009_5_a_result_waits_in_the_outbox_until_the_core_answers()
    {
        var runner = Runner();
        var sent = new Sent();
        await runner.OnSessionAsync(sent.Send, TestContext.Current.CancellationToken);
        await runner.OnDispatchAsync(Dispatch(1), true, sent.Send, TestContext.Current.CancellationToken);

        launcher.Started["attempt-1"].Finish(new StepOutcome(Outcome.Succeeded, OutputsJson: """{"status":200}"""));
        await Until(() => sent.Kinds().Contains(AgentMessage.BodyOneofCase.Result));

        var result = sent.Messages.Single(m => m.Result is not null).Result;
        Assert.Equal((Outcome.Succeeded, """{"status":200}""", "attempt-1"), (result.Outcome, result.OutputsJson, result.Attempt.AttemptId));
        Assert.Equal(0, runner.Busy);
        Assert.Single(new AgentStateStore(directory).Pending());
        Assert.Equal(["attempt-1"], runner.InFlight.Select(a => a.AttemptId));

        await runner.OnResultAckAsync(new ResultAck { ResultId = result.ResultId, Status = AckStatus.Accepted }, TestContext.Current.CancellationToken);
        Assert.Empty(new AgentStateStore(directory).Pending());
        Assert.Empty(runner.InFlight);
    }

    [Fact]
    public async Task CA_009_5_a_result_finished_without_a_session_is_sent_at_the_next_one_and_survives_a_restart()
    {
        var runner = Runner();
        var first = new Sent();
        await runner.OnSessionAsync(first.Send, TestContext.Current.CancellationToken);
        await runner.OnDispatchAsync(Dispatch(3), true, first.Send, TestContext.Current.CancellationToken);
        runner.OnSessionEnded();

        launcher.Started["attempt-3"].Finish(new StepOutcome(Outcome.Failed, FailureCategory.Permanent, Message: "bad input"));
        await Until(() => runner.Busy == 0);
        Assert.DoesNotContain(AgentMessage.BodyOneofCase.Result, first.Kinds());

        // A new agent process over the same disk sends it again, with the same result id.
        var restarted = Runner();
        Assert.Equal(["attempt-3"], restarted.InFlight.Select(a => a.AttemptId));
        Assert.Equal(3UL, restarted.LastDispatchSeq);
        var second = new Sent();
        await restarted.OnSessionAsync(second.Send, TestContext.Current.CancellationToken);
        var result = Assert.Single(second.Messages).Result;
        Assert.Equal((Outcome.Failed, FailureCategory.Permanent, "bad input"), (result.Outcome, result.FailureCategory, result.Message));

        var again = new Sent();
        await restarted.OnSessionAsync(again.Send, TestContext.Current.CancellationToken);
        Assert.Equal(result.ResultId, Assert.Single(again.Messages).Result.ResultId);
    }

    [Fact]
    public async Task CA_009_1_a_stream_that_breaks_while_the_start_is_reported_leaves_the_attempt_running_and_its_result_kept()
    {
        // The core is killed while the agent reports AttemptStarted: the write fails, the process still runs, and
        // its result must reach the outbox for the next session. Before, the attempt stayed busy for ever.
        var runner = Runner();
        var broken = new Sent { Broken = true };
        await runner.OnSessionAsync(broken.Send, TestContext.Current.CancellationToken);

        await runner.OnDispatchAsync(Dispatch(4), true, broken.Send, TestContext.Current.CancellationToken);
        Assert.Equal(["attempt-4"], runner.InFlight.Select(a => a.AttemptId));
        launcher.Started["attempt-4"].Finish(new StepOutcome(Outcome.Succeeded));
        await Until(() => runner.Busy == 0);

        var result = Assert.Single(new AgentStateStore(directory).Pending());
        Assert.Equal(("attempt-4", Outcome.Succeeded), (result.Attempt.AttemptId, result.Outcome));
        Assert.Equal(["attempt-4"], runner.InFlight.Select(a => a.AttemptId));
    }

    [Fact]
    public async Task CA_009_5_a_broken_stream_keeps_the_result()
    {
        var runner = Runner();
        var broken = new Sent();
        await runner.OnSessionAsync(broken.Send, TestContext.Current.CancellationToken);
        await runner.OnDispatchAsync(Dispatch(1), true, broken.Send, TestContext.Current.CancellationToken);
        broken.Broken = true;

        launcher.Started["attempt-1"].Finish(new StepOutcome(Outcome.Succeeded));
        await Until(() => runner.Busy == 0);

        Assert.Single(new AgentStateStore(directory).Pending());
    }

    [Fact]
    public async Task ADR_007_rule_9_a_dispatch_that_cannot_start_is_refused_with_its_reason()
    {
        var runner = Runner(slots: 1);
        var sent = new Sent();
        await runner.OnDispatchAsync(Dispatch(1), true, sent.Send, TestContext.Current.CancellationToken);

        await runner.OnDispatchAsync(Dispatch(2, "step-2"), true, sent.Send, TestContext.Current.CancellationToken);
        await runner.OnDispatchAsync(Dispatch(3, "step-3"), false, sent.Send, TestContext.Current.CancellationToken);
        launcher.Started["attempt-1"].Finish(new StepOutcome(Outcome.Succeeded));
        await Until(() => runner.Busy == 0);
        launcher.FailNext = true;
        await runner.OnDispatchAsync(Dispatch(4, "step-4"), true, sent.Send, TestContext.Current.CancellationToken);

        var refusals = sent.Messages.Where(m => m.Refused is not null).Select(m => (m.Refused.Attempt.DispatchSeq, m.Refused.Reason)).ToList();
        Assert.Equal([(2UL, RefusalReason.NoFreeSlot), (3UL, RefusalReason.LeaseExpired), (4UL, RefusalReason.StartFailed)], refusals);
        Assert.Equal(4UL, runner.LastDispatchSeq);
        Assert.Equal(0, runner.Busy);
    }

    [Fact]
    public async Task RF_010_while_the_agent_is_over_its_disk_quota_every_dispatch_is_refused_before_any_process_starts()
    {
        var clock = new ManualClock();
        long? free = 10L << 30;
        var quota = new AgentDiskQuota(directory, new AgentDiskLimits { WorkBytes = 4, MinFreeBytes = 1L << 30 }, clock, _ => free);
        var runner = new AttemptRunner(launcher, new AgentStateStore(directory), 2, TimeProvider.System, disk: quota);
        var sent = new Sent();
        var files = Directory.CreateDirectory(Path.Combine(directory, "attempt-files", "old")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(files, "kept.bin"), new byte[5], TestContext.Current.CancellationToken);

        await runner.OnDispatchAsync(Dispatch(1), true, sent.Send, TestContext.Current.CancellationToken);

        var refused = Assert.Single(sent.Messages).Refused;
        Assert.Equal(RefusalReason.DiskQuota, refused.Reason);
        Assert.Contains("over its disk quota of 4", refused.Detail, StringComparison.Ordinal);
        Assert.Empty(launcher.Started);

        // The measure is kept a few seconds; then the space freed counts, and a full volume refuses on its own.
        File.Delete(Path.Combine(files, "kept.bin"));
        free = 1L << 20;
        Assert.NotNull(quota.Refusal());
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Contains("bytes free", quota.Refusal(), StringComparison.Ordinal);
        free = null;
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Null(quota.Refusal());
        await runner.OnDispatchAsync(Dispatch(2, "step-2"), true, sent.Send, TestContext.Current.CancellationToken);
        Assert.Single(launcher.Started);
        Assert.Equal(0, AgentDiskQuota.DirectorySize(Path.Combine(directory, "missing")));
    }

    /// <summary>A monotonic clock that moves only when told.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => ticks;

        public void Advance(TimeSpan by) => ticks += by.Ticks;
    }

    [Fact]
    public async Task DEC_98_while_the_slot_firewall_rule_is_not_in_place_every_dispatch_is_refused_before_any_process_starts()
    {
        string? notReady = "the firewall rule 'AutomatRPA slot egress' of the slots does not exist";
        var runner = new AttemptRunner(launcher, new AgentStateStore(directory), 2, TimeProvider.System, _ => notReady);
        var sent = new Sent();

        await runner.OnDispatchAsync(Dispatch(1), true, sent.Send, TestContext.Current.CancellationToken);

        var refused = Assert.Single(sent.Messages).Refused;
        Assert.Equal((RefusalReason.StartFailed, notReady), (refused.Reason, refused.Detail));
        Assert.Empty(launcher.Started);
        Assert.Equal(1UL, runner.LastDispatchSeq);

        // Fail closed only while it is missing: once the rule is back, the next dispatch starts.
        notReady = null;
        await runner.OnDispatchAsync(Dispatch(2, "step-2"), true, sent.Send, TestContext.Current.CancellationToken);
        Assert.Single(launcher.Started);
    }

    [Fact]
    public async Task DEC_141_the_readiness_is_checked_for_the_digest_of_the_dispatch_and_the_agent_keeps_the_list_for_the_cli()
    {
        var asked = new List<string>();
        var network = new NetworkAllowlistCache(TimeProvider.System);
        var runner = new AttemptRunner(launcher, new AgentStateStore(directory), 2, TimeProvider.System,
            digest =>
            {
                asked.Add(digest);
                return digest == "sha256:applied" ? null : "the environment's allowed list changed since the firewall rule was applied";
            },
            network: network);
        var sent = new Sent();

        // A core before M7 sends no list: no rule names it, and nothing starts (fail closed, DEC-96).
        await runner.OnDispatchAsync(Dispatch(1), true, sent.Send, TestContext.Current.CancellationToken);
        Assert.Null(network.Latest);

        var stale = Dispatch(2, "step-2");
        stale.NetworkAllowlist = new NetworkAllowlist { Digest = "sha256:new" };
        stale.NetworkAllowlist.Destinations.Add(new AllowedDestination { Host = "erp.fake.example", Port = 443 });
        await runner.OnDispatchAsync(stale, true, sent.Send, TestContext.Current.CancellationToken);
        Assert.Equal("sha256:new", network.Latest!.Value.List.Digest);
        Assert.Equal("erp.fake.example", network.Latest.Value.List.Destinations[0].Host);

        var current = Dispatch(3, "step-3");
        current.NetworkAllowlist = new NetworkAllowlist { Digest = "sha256:applied" };
        await runner.OnDispatchAsync(current, true, sent.Send, TestContext.Current.CancellationToken);

        Assert.Equal([string.Empty, "sha256:new", "sha256:applied"], asked);
        Assert.Equal([RefusalReason.StartFailed, RefusalReason.StartFailed], sent.Messages.Where(m => m.Refused is not null).Select(m => m.Refused.Reason));
        Assert.Single(launcher.Started);
        Assert.Equal("sha256:applied", network.Latest!.Value.List.Digest);
    }

    [Fact]
    public async Task ADR_007_rule_8_a_new_attempt_of_a_running_step_ends_the_old_one_first()
    {
        var runner = Runner();
        var sent = new Sent();
        await runner.OnSessionAsync(sent.Send, TestContext.Current.CancellationToken);
        await runner.OnDispatchAsync(Dispatch(1, "step-x"), true, sent.Send, TestContext.Current.CancellationToken);

        await runner.OnDispatchAsync(Dispatch(2, "step-x"), true, sent.Send, TestContext.Current.CancellationToken);

        Assert.Equal([TimeSpan.Zero], launcher.Started["attempt-1"].StopRequests);
        Assert.Equal(["attempt-2"], [.. runner.InFlight.Where(a => a.DispatchSeq == 2).Select(a => a.AttemptId)]);
        var kinds = sent.Kinds();
        Assert.True(kinds.IndexOf(AgentMessage.BodyOneofCase.Result) < kinds.LastIndexOf(AgentMessage.BodyOneofCase.Started));
    }

    [Fact]
    public async Task CA_004_4_a_cancel_stops_the_process_with_the_grace_of_the_dispatch()
    {
        var runner = Runner();
        var sent = new Sent();
        await runner.OnSessionAsync(sent.Send, TestContext.Current.CancellationToken);
        await runner.OnDispatchAsync(Dispatch(1, graceMs: 1500), true, sent.Send, TestContext.Current.CancellationToken);

        await runner.OnCancelAsync(new Cancel { Attempt = Dispatch(1).Attempt, Reason = CancelReason.Requested }, TestContext.Current.CancellationToken);
        await runner.OnCancelAsync(new Cancel { Attempt = Dispatch(99).Attempt }, TestContext.Current.CancellationToken);
        await Until(() => sent.Kinds().Contains(AgentMessage.BodyOneofCase.Result));

        Assert.Equal([TimeSpan.FromMilliseconds(1500)], launcher.Started["attempt-1"].StopRequests);
        Assert.Equal(Outcome.Cancelled, sent.Messages.Single(m => m.Result is not null).Result.Outcome);
    }

    [Fact]
    public async Task ADR_007_rule_3_when_the_lease_expires_every_attempt_is_stopped_as_interrupted()
    {
        var runner = Runner();
        var sent = new Sent();
        await runner.OnSessionAsync(sent.Send, TestContext.Current.CancellationToken);
        await runner.OnDispatchAsync(Dispatch(1), true, sent.Send, TestContext.Current.CancellationToken);
        await runner.OnDispatchAsync(Dispatch(2, "step-2"), true, sent.Send, TestContext.Current.CancellationToken);

        await runner.OnLeaseLostAsync(TestContext.Current.CancellationToken);
        await Until(() => runner.Busy == 0);

        var results = new AgentStateStore(directory).Pending();
        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Equal((Outcome.Failed, FailureCategory.Interrupted), (r.Outcome, r.FailureCategory)));
    }

    [Fact]
    public async Task ADR_007_a_process_that_crashes_is_an_internal_failure()
    {
        var launcherOfFaults = new FaultingLauncher();
        var runner = new AttemptRunner(launcherOfFaults, new AgentStateStore(directory), 1, TimeProvider.System);
        var sent = new Sent();
        await runner.OnSessionAsync(sent.Send, TestContext.Current.CancellationToken);

        await runner.OnDispatchAsync(Dispatch(1), true, sent.Send, TestContext.Current.CancellationToken);
        await Until(() => sent.Kinds().Contains(AgentMessage.BodyOneofCase.Result));

        var result = sent.Messages.Single(m => m.Result is not null).Result;
        Assert.Equal((Outcome.Failed, FailureCategory.Internal), (result.Outcome, result.FailureCategory));
    }

    [Fact]
    public void ADR_007_the_store_keeps_the_highest_sequence_and_names_files_only_from_result_ids()
    {
        var store = new AgentStateStore(directory);
        Assert.Equal(0UL, store.LastDispatchSeq);
        store.Processed(5);
        store.Processed(3);
        Assert.Equal(5UL, new AgentStateStore(directory).LastDispatchSeq);

        Assert.Throws<ArgumentException>(() => store.Keep(new StepResult { ResultId = "../escape", Attempt = new AttemptRef() }));
        store.Drop(Guid.NewGuid().ToString());
        Assert.Throws<ArgumentException>(() => new AgentStateStore(" "));
    }

    private sealed class FaultingLauncher : IStepLauncher
    {
        public Task<IStepProcess> StartAsync(Dispatch dispatch, CancellationToken cancellation) => Task.FromResult<IStepProcess>(new Faulting());

        private sealed class Faulting : IStepProcess
        {
            public Task<StepOutcome> Completion => Task.FromException<StepOutcome>(new InvalidOperationException("gone"));

            public Task StopAsync(TimeSpan grace) => Task.CompletedTask;
        }
    }
}
