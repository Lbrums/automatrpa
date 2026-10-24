using Automatos.Poc.Common;
using Automatos.Poc.Harness;
using Automatos.Poc.Verifier;
using Xunit;
using Xunit.Abstractions;

namespace Automatos.Poc.Tests;

// RF-009 acceptance criteria and the Track B invariants, with real processes
// (core, agents, Python steps) on the local machine. Linux runs are NOT
// representative of Windows Server (pending - run on Windows).
public sealed class RecoveryTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> Databases() => TestEnv.Databases();

    // The database marks an attempt running when it is dispatched, before the
    // agent has received it. Tests that cut the agent off "while it runs a
    // step" wait for the agent's own log instead: a dispatch still in flight
    // when the partition starts never reaches the agent (seen on WS 2019).
    private static bool AgentRunsAStep(TestEnv env, string agent)
    {
        var log = env.Logs($"{agent}.log");
        int Count(string evt) => log.Split('\n').Count(l => l.Contains($"\"evt\":\"{evt}\""));
        return env.Scalar("SELECT COUNT(*) FROM attempts WHERE status = 'running' AND agent_id = @a", ("@a", agent)) > 0
               && Count("attempt_started") > Count("attempt_finished");
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_009_1_core_killed_mid_run_does_not_rerun_completed_steps(string db)
    {
        using var env = new TestEnv(db, output, o => o with { StepSleepMinMs = 300, StepSleepMaxMs = 700 });
        await env.StartCoreAsync();
        env.Cluster.StartAgent(0);
        env.Cluster.StartAgent(1);
        for (var i = 0; i < 6; i++) await env.SubmitAsync($"ca0091-{i}");

        await TestEnv.WaitUntilAsync(() => env.Scalar("SELECT COUNT(*) FROM step_runs WHERE status = 'succeeded'") >= 8
                                           && env.Scalar("SELECT COUNT(*) FROM attempts WHERE status = 'running'") > 0,
            TimeSpan.FromSeconds(60), "completed and running steps");
        var completedBefore = env.Query("SELECT run_id, step_key FROM step_runs WHERE status = 'succeeded'", r => (r.S(0), r.S(1)));

        env.Cluster.KillCore();
        env.Cluster.StartCore();
        await env.Cluster.WaitReadyAsync(TimeSpan.FromSeconds(60));
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(120));

        foreach (var (run, step) in completedBefore)
        {
            var dispatchedAfter = env.Scalar("""
                SELECT COUNT(*) FROM attempts a WHERE a.run_id = @r AND a.step_key = @k
                AND a.attempt_no > (SELECT attempt_no FROM results x WHERE x.run_id = @r AND x.step_key = @k AND x.outcome = 'succeeded')
                """, ("@r", run), ("@k", step));
            Assert.Equal(0, dispatchedAfter);
        }
        Assert.True(env.Verify().Ok);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_009_2_killed_agent_steps_marked_interrupted_within_configured_time(string db)
    {
        using var env = new TestEnv(db, output, o => o with { AgentCount = 1, StepSleepMinMs = 4000, StepSleepMaxMs = 5000 });
        await env.StartCoreAsync();
        env.Cluster.StartAgent(0);
        for (var i = 0; i < 3; i++) await env.SubmitAsync($"ca0092-{i}");
        await TestEnv.WaitUntilAsync(() => env.Scalar("SELECT COUNT(*) FROM attempts WHERE status = 'running'") >= 2,
            TimeSpan.FromSeconds(30), "running attempts");

        var running = env.Query("SELECT run_id, step_key, attempt_no FROM attempts WHERE status = 'running'", r => (r.S(0), r.S(1), r.L(2)));
        var killedAt = Clock.NowMs();
        env.Cluster.KillAgent(0);

        await TestEnv.WaitUntilAsync(() => running.All(a => env.Scalar(
                "SELECT COUNT(*) FROM attempts WHERE run_id = @r AND step_key = @k AND attempt_no = @a AND failure_category = 'interrupted'",
                ("@r", a.Item1), ("@k", a.Item2), ("@a", a.Item3)) == 1),
            TimeSpan.FromSeconds(30), "attempts interrupted");
        var lastInterruptAt = env.Scalar("SELECT MAX(finished_at) FROM attempts WHERE failure_category = 'interrupted'");
        output.WriteLine($"interrupted {running.Count} attempts {lastInterruptAt - killedAt} ms after the kill (lost timeout {env.Cluster.Options.LostMs} ms)");
        // Lost timeout counts from the last heartbeat, so it can fire slightly
        // before LostMs after the kill; allow one tick plus scheduling slack.
        Assert.InRange(lastInterruptAt - killedAt, 0, env.Cluster.Options.LostMs + 1500);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_009_3_interrupted_idempotent_step_is_retried_and_non_idempotent_fails(string db)
    {
        // Each step is interrupted while it runs alone, so the outcome is not
        // masked by a sibling failure (an unhandled sibling failure fails the
        // run and cancels a pending retry, RF-003 default policy).
        // Lease and lost timeout well above the test default: the steps are
        // interrupted by killing the agent, and a single late heartbeat ack on
        // a slow machine must not self-fence another step (seen on WS 2019).
        using var env = new TestEnv(db, output, o => o with { AgentCount = 1, StepSleepMinMs = 1500, StepSleepMaxMs = 2000, LeaseMs = 6000, LostMs = 8000 });
        await env.StartCoreAsync();
        env.Cluster.StartAgent(0);

        async Task InterruptWhileRunning(string run, string step)
        {
            await TestEnv.WaitUntilAsync(() => env.Scalar("SELECT COUNT(*) FROM step_runs WHERE run_id = @r AND step_key = @k AND status = 'running'",
                ("@r", run), ("@k", step)) == 1, TimeSpan.FromSeconds(60), $"{step} running");
            env.Cluster.KillAgent(0);
            await Task.Delay(300);
            env.Cluster.StartAgent(0);
        }

        // a is idempotent (DEC-22: declared), d is not.
        var idem = await env.SubmitAsync("ca0093-idempotent");
        await InterruptWhileRunning(idem, "a");
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(120));
        var nonIdem = await env.SubmitAsync("ca0093-non-idempotent");
        await InterruptWhileRunning(nonIdem, "d");
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(120));

        var a = env.Query("SELECT attempt_no, status, failure_category FROM attempts WHERE run_id = @r AND step_key = 'a' ORDER BY attempt_no",
            r => (No: r.L(0), Status: r.S(1), Category: r.NS(2)), ("@r", idem));
        Assert.Equal(FailureCategory.Interrupted, a[0].Category);
        Assert.Equal(AttemptStatus.Succeeded, a[^1].Status);
        Assert.True(a.Count >= 2, "idempotent step must be retried");
        Assert.Equal(RunStatus.Succeeded, env.Query("SELECT status FROM runs WHERE run_id = @r", r => r.S(0), ("@r", idem)).Single());

        var d = env.Query("SELECT status, failure_category FROM step_runs WHERE run_id = @r AND step_key = 'd'", r => (r.S(0), r.NS(1)), ("@r", nonIdem)).Single();
        Assert.Equal((StepStatus.Failed, FailureCategory.Interrupted), d);
        Assert.Equal(1, env.Scalar("SELECT COUNT(*) FROM attempts WHERE run_id = @r AND step_key = 'd'", ("@r", nonIdem)));
        Assert.Equal(RunStatus.Failed, env.Query("SELECT status FROM runs WHERE run_id = @r", r => r.S(0), ("@r", nonIdem)).Single());
        Assert.True(env.Verify().Ok);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_009_4_returning_agent_cannot_complete_reassigned_step(string db)
    {
        // Lease longer than the partition: the agent keeps running its steps,
        // so only the core-side ownership token protects the reassigned step.
        using var env = new TestEnv(db, output, o => o with { LeaseMs = 60_000, StepSleepMinMs = 3000, StepSleepMaxMs = 3500 });
        await env.StartCoreAsync();
        env.Cluster.StartAgent(0);
        env.Cluster.StartAgent(1);
        for (var i = 0; i < 4; i++) await env.SubmitAsync($"ca0094-{i}");
        await TestEnv.WaitUntilAsync(() => AgentRunsAStep(env, "agent-1"), TimeSpan.FromSeconds(30), "agent-1 running a step");

        env.Cluster.Proxy(0)!.Block();
        await TestEnv.WaitUntilAsync(() => env.Scalar("SELECT COUNT(*) FROM attempts WHERE agent_id = 'agent-1' AND failure_category = 'interrupted'") > 0,
            TimeSpan.FromSeconds(30), "agent-1 declared lost");
        await Task.Delay(4000); // agent-1's steps finish while it is cut off
        env.Cluster.Proxy(0)!.Unblock();
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(120));

        var acceptedFromInterrupted = env.Scalar("""
            SELECT COUNT(*) FROM results r JOIN attempts a
              ON a.run_id = r.run_id AND a.step_key = r.step_key AND a.attempt_no = r.attempt_no
            WHERE a.failure_category = 'interrupted'
            """);
        var rejected = env.Scalar("SELECT COUNT(*) FROM rejected_results WHERE agent_id = 'agent-1'");
        output.WriteLine($"stale results rejected from agent-1: {rejected}");
        Assert.Equal(0, acceptedFromInterrupted);
        Assert.True(rejected > 0, "agent-1 should have tried to deliver results of reassigned attempts");
        Assert.True(env.Verify().Ok);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_009_5_result_sent_during_network_loss_is_recorded_once(string db)
    {
        using var env = new TestEnv(db, output, o => o with
        {
            AgentCount = 1, LostMs = 8000, LeaseMs = 6000, StepSleepMinMs = 800, StepSleepMaxMs = 1200,
        });
        await env.StartCoreAsync();
        env.Cluster.StartAgent(0);
        for (var i = 0; i < 3; i++) await env.SubmitAsync($"ca0095-{i}");
        await TestEnv.WaitUntilAsync(() => AgentRunsAStep(env, "agent-1"), TimeSpan.FromSeconds(30), "running attempts");
        // Only attempts the agent has started: a dispatch still in flight when
        // the partition starts never reaches the agent (seen on WS 2019).
        var log = env.Logs("agent-1.log");
        var during = env.Query("SELECT run_id, step_key, attempt_no FROM attempts WHERE status = 'running'", r => (r.S(0), r.S(1), r.L(2)))
            .Where(a => log.Contains($"\"evt\":\"attempt_started\",\"fields\":{{\"agent\":\"agent-1\",\"run\":\"{a.Item1}\",\"step\":\"{a.Item2}\",\"attempt\":{a.Item3},"))
            .ToList();
        Assert.NotEmpty(during);

        env.Cluster.Proxy(0)!.Block();
        await Task.Delay(3500); // steps finish and their results wait in the outbox
        env.Cluster.Proxy(0)!.Unblock();
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(120));

        foreach (var (run, step, attempt) in during)
        {
            Assert.Equal(1, env.Scalar("SELECT COUNT(*) FROM results WHERE run_id = @r AND step_key = @k AND attempt_no = @a",
                ("@r", run), ("@k", step), ("@a", attempt)));
            Assert.Equal(0, env.Scalar("SELECT COUNT(*) FROM attempts WHERE run_id = @r AND step_key = @k AND attempt_no > @a",
                ("@r", run), ("@k", step), ("@a", attempt)));
        }
        Assert.Contains("result_acked", env.Logs("agent-1.log"));
        Assert.True(env.Verify().Ok);
    }

    // Defect C-5 (PoC-01 Track C), ADR-007 rule 8 as revised by DEC-62: an
    // attempt whose process starts long after its dispatch (saturated server)
    // is not "unknown to the agent", is not interrupted and never runs twice.
    [Theory, MemberData(nameof(Databases))]
    public async Task ADR_007_rule_8_slow_attempt_start_is_not_unknown_to_agent(string db)
    {
        // Start delay above the old fixed grace (3 s) and many heartbeats long.
        // Lease above the test default: a slow first Hello on Windows left the
        // 2 s lease almost spent at connection (seen on WS 2019 and 2025).
        using var env = new TestEnv(db, output, o => o with { AgentCount = 1, AgentStartDelayMs = 4500, LeaseMs = 6000, LostMs = 8000 });
        await env.StartCoreAsync();
        env.Cluster.StartAgent(0);
        for (var i = 0; i < 3; i++) await env.SubmitAsync($"rule8-{i}");
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(120));

        Assert.Equal(3, env.Scalar("SELECT COUNT(*) FROM runs WHERE status = 'succeeded'"));
        Assert.Equal(0, env.Scalar("SELECT COUNT(*) FROM attempts WHERE reason LIKE 'unknown_to_agent%'"));
        Assert.Equal(0, env.Scalar("SELECT COUNT(*) FROM attempts WHERE attempt_no > 1"));
        Assert.True(env.Verify().Ok);
    }

    // ADR-007 rule 9: a dispatch the agent did not start goes back to the
    // queue without counting as an attempt, for idempotent and non-idempotent
    // steps alike. With one attempt allowed, any counted refusal (or a refusal
    // treated as an interruption) would fail the run.
    [Theory, MemberData(nameof(Databases))]
    public async Task ADR_007_rule_9_refused_dispatch_returns_step_without_consuming_an_attempt(string db)
    {
        using var env = new TestEnv(db, output, o => o with { AgentCount = 1, MaxAttempts = 1, AgentRefuseFirst = 3 });
        await env.StartCoreAsync();
        env.Cluster.StartAgent(0);
        for (var i = 0; i < 3; i++) await env.SubmitAsync($"rule9-{i}");
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(120));

        Assert.Equal(3, env.Scalar("SELECT COUNT(*) FROM runs WHERE status = 'succeeded'"));
        Assert.Equal(3, env.Scalar("SELECT COUNT(*) FROM attempts WHERE status = 'refused'"));
        Assert.Equal(0, env.Scalar("SELECT COUNT(*) FROM attempts WHERE failure_category = 'interrupted'"));
        Assert.True(env.Verify().Ok);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task INV_mini_campaign_has_zero_violations(string db)
    {
        using var env = new TestEnv(db, output);
        var o = new CampaignOptions
        {
            Injections = 12,
            Seed = 42,
            Faults = [Faults.Core, Faults.Agent, Faults.Network],
            IntervalMinMs = 500,
            IntervalMaxMs = 1500,
            OutageMinMs = 300,
            OutageMaxMs = 5000,
            CsvPath = Path.Combine(env.Dir, "mini.csv"),
            DrainTimeoutSec = 120,
        };
        var violations = await new Campaign(env.Cluster, o).RunAsync();
        output.WriteLine(File.ReadAllText(o.CsvPath));
        Assert.Equal(0, violations);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task INV_verifier_detects_violations_when_ownership_check_is_disabled(string db)
    {
        // Mutation test of the verifier itself: with the ownership check off,
        // stale results get accepted and INV-5 / INV-1 must fail.
        using var env = new TestEnv(db, output, o => o with
        {
            UnsafeSkipOwnershipCheck = true, LeaseMs = 60_000, StepSleepMinMs = 2500, StepSleepMaxMs = 3000,
        });
        await env.StartCoreAsync();
        env.Cluster.StartAgent(0);
        env.Cluster.StartAgent(1);
        for (var i = 0; i < 4; i++) await env.SubmitAsync($"mut-{i}");
        await TestEnv.WaitUntilAsync(() => AgentRunsAStep(env, "agent-1"), TimeSpan.FromSeconds(30), "agent-1 running a step");
        env.Cluster.Proxy(0)!.Block();
        await TestEnv.WaitUntilAsync(() => env.Scalar("SELECT COUNT(*) FROM attempts WHERE agent_id = 'agent-1' AND failure_category = 'interrupted'") > 0,
            TimeSpan.FromSeconds(30), "agent-1 declared lost");
        await Task.Delay(4000);
        env.Cluster.Proxy(0)!.Unblock();

        // Stale results reach the core after the agent reconnects; poll until
        // the verifier reports them.
        await TestEnv.WaitUntilAsync(() => env.Verify(quiesced: false).Violations[Inv.NoUnownedResult].Count > 0,
            TimeSpan.FromSeconds(40), "verifier reports INV-5 violations");
    }
}
