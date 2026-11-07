using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Integration.Tests;

/// <summary>Durable results and reconciliation across the real transport (ADR-007 rules 7 and 8, RF-009).</summary>
public sealed class AgentOutboxTests : IDisposable
{
    // Fast heartbeats so sessions open quickly, but the default lease: these tests are about results and
    // reconciliation, and a lease of 1.4 s ran out on a loaded Windows runner, so the agent interrupted the attempt
    // (rule 3) before the test finished it. Lease expiry has tests of its own.
    private static readonly AgentSessionOptions Fast = new() { HeartbeatIntervalMs = 200, LeaseMs = 7000, LostAfterMs = 10000 };

    private readonly string state = Directory.CreateTempSubdirectory("arp-agent-state-").FullName;

    public void Dispose() => Directory.Delete(state, recursive: true);

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"timed out waiting until {what}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ADR_007_rule_3_a_dispatch_outside_the_lease_is_refused_without_a_try()
    {
        // A lease of 1 ms has always run out when a dispatch arrives: the agent must refuse it before any process
        // starts, and the step goes back to pending without consuming a try (rules 3 and 9).
        await using var core = await CoreServer.StartAsync(new AgentSessionOptions { HeartbeatIntervalMs = 60000, LeaseMs = 1, LostAfterMs = 80000 });
        var launcher = new ControlledLauncher();
        var agent = core.Agent(CoreServer.AgentA, new AttemptRunner(launcher, new AgentStateStore(state), 2, TimeProvider.System));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var running = agent.RunAsync(stop.Token);
        try
        {
            await Until(() => agent.Session is not null && core.Channel.ConnectedAgents.Contains("agent-a"), "the session is open on both sides");

            Assert.True(await core.Channel.DispatchAsync("agent-a", "step-1", new Dispatch()));

            await Until(() => (string?)core.Scalar("SELECT state FROM attempts") == "refused", "the dispatch is refused");
            Assert.Empty(launcher.Started);
            Assert.Equal("pending", core.Scalar("SELECT state FROM step_runs WHERE id = 'step-1'"));
            Assert.Equal(0L, core.Scalar("SELECT attempts_used FROM step_runs WHERE id = 'step-1'"));
            Assert.Equal(1UL, new AgentStateStore(state).LastDispatchSeq);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task CA_009_5_a_result_sent_again_after_its_acknowledgement_was_lost_is_recorded_once()
    {
        await using var core = await CoreServer.StartAsync(Fast);
        var launcher = new ControlledLauncher();
        var runner = new AckLosingWork(new AttemptRunner(launcher, new AgentStateStore(state), 2, TimeProvider.System));

        // First connection: the step runs and finishes, but the core's answer never reaches the agent.
        using (var first = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
        {
            var agent = core.Agent(CoreServer.AgentA, runner);
            var running = agent.RunAsync(first.Token);
            // Rule 3: the agent starts nothing before its first heartbeat is acknowledged; it would refuse the
            // dispatch with LEASE_EXPIRED, as it must.
            await Until(() => agent.Session is not null && agent.LeaseValid, "the agent is connected with a valid lease");
            Assert.True(await core.Channel.DispatchAsync("agent-a", "step-1", new Dispatch { CancelGraceMs = 1000 }));
            await Until(() => launcher.Started.Count == 1, "the step process starts");
            launcher.Started.Values.Single().Finish(new StepOutcome(Outcome.Succeeded, OutputsJson: "{}"));
            await Until(() => (string?)core.Scalar("SELECT state FROM attempts") == "succeeded", "the core records the result");
            await Until(() => runner.LostAcks == 1, "the acknowledgement is lost");
            await first.CancelAsync();
            await running;
        }

        Assert.Single(new AgentStateStore(state).Pending());

        // The agent reconnects and sends the result again: the core recognises it and the outbox empties.
        using var second = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var again = core.Agent(CoreServer.AgentA, runner);
        var rerun = again.RunAsync(second.Token);
        await Until(() => new AgentStateStore(state).Pending().Count == 0, "the duplicate is acknowledged");

        Assert.Equal(AckStatus.Duplicate, runner.Acks.Last());
        Assert.Equal(1L, core.Scalar("SELECT count(*) FROM state_transitions WHERE entity_kind = 'attempt' AND to_state = 'succeeded'"));
        Assert.Equal(0L, core.Scalar("SELECT count(*) FROM attempt_rejected_results"));
        Assert.Equal("succeeded", core.Scalar("SELECT state FROM step_runs WHERE id = 'step-1'"));
        await second.CancelAsync();
        await rerun;
    }

    [Fact]
    public async Task ADR_007_rule_8_an_agent_that_restarted_loses_its_attempts_and_the_core_interrupts_them()
    {
        await using var core = await CoreServer.StartAsync(Fast);

        using (var crash = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
        {
            var launcher = new ControlledLauncher();
            var agent = core.Agent(CoreServer.AgentA, new AttemptRunner(launcher, new AgentStateStore(state), 2, TimeProvider.System));
            var running = agent.RunAsync(crash.Token);
            await Until(() => agent.Session is not null && agent.LeaseValid, "the agent is connected with a valid lease");
            Assert.True(await core.Channel.DispatchAsync("agent-a", "step-1", new Dispatch()));
            await Until(() => (string?)core.Scalar("SELECT state FROM attempts") == "running", "the attempt runs");

            // The agent process dies; its step process dies with it (the Job Object of ADR-006 on Windows).
            await crash.CancelAsync();
            await running;
        }

        // A new agent process: it has no running attempt, but its disk says which dispatch it had processed.
        using var restart = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var reborn = core.Agent(CoreServer.AgentA, new AttemptRunner(new ControlledLauncher(), new AgentStateStore(state), 2, TimeProvider.System));
        var back = reborn.RunAsync(restart.Token);

        await Until(() => (string?)core.Scalar("SELECT state FROM attempts") == "failed", "the core interrupts the lost attempt");
        Assert.Equal("interrupted", core.Scalar("SELECT failure_category FROM attempts"));
        Assert.Equal("failed", core.Scalar("SELECT state FROM step_runs WHERE id = 'step-1'"));
        await restart.CancelAsync();
        await back;
    }

    /// <summary>The agent's work, except that the first result acknowledgement never arrives.</summary>
    private sealed class AckLosingWork(IAgentWork inner) : IAgentWork
    {
        public int LostAcks { get; private set; }

        public List<AckStatus> Acks { get; } = [];

        public IReadOnlyList<AttemptRef> InFlight => inner.InFlight;

        public ulong LastDispatchSeq => inner.LastDispatchSeq;

        public Task OnDispatchAsync(Dispatch dispatch, bool leaseValid, Func<AgentMessage, Task> send, CancellationToken cancellation) =>
            inner.OnDispatchAsync(dispatch, leaseValid, send, cancellation);

        public Task OnCancelAsync(Cancel cancel, CancellationToken cancellation) => inner.OnCancelAsync(cancel, cancellation);

        public Task OnResultAckAsync(ResultAck ack, CancellationToken cancellation)
        {
            Acks.Add(ack.Status);
            if (LostAcks == 0)
            {
                LostAcks++;
                return Task.CompletedTask;
            }

            return inner.OnResultAckAsync(ack, cancellation);
        }

        public Task OnSessionAsync(Func<AgentMessage, Task> send, CancellationToken cancellation) => inner.OnSessionAsync(send, cancellation);

        public void OnSessionEnded() => inner.OnSessionEnded();

        public Task OnLeaseLostAsync(CancellationToken cancellation) => inner.OnLeaseLostAsync(cancellation);
    }

    private sealed class ControlledProcess : IStepProcess
    {
        private readonly TaskCompletionSource<StepOutcome> done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<StepOutcome> Completion => done.Task;

        public void Finish(StepOutcome outcome) => done.TrySetResult(outcome);

        public Task StopAsync(TimeSpan grace)
        {
            done.TrySetResult(new StepOutcome(Outcome.Cancelled));
            return Task.CompletedTask;
        }
    }

    private sealed class ControlledLauncher : IStepLauncher
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, ControlledProcess> Started { get; } = new(StringComparer.Ordinal);

        public Task<IStepProcess> StartAsync(Dispatch dispatch, CancellationToken cancellation)
        {
            var process = new ControlledProcess();
            Started[dispatch.Attempt.AttemptId] = process;
            return Task.FromResult<IStepProcess>(process);
        }
    }
}
