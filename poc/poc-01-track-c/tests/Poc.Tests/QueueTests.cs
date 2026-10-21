using Automatos.Poc.Common;
using Xunit;
using Xunit.Abstractions;

namespace Automatos.Poc.Tests;

// RF-008 queue rules exercised by the Track B prototype, plus CA-012.2.
public sealed class QueueTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> Databases() => TestEnv.Databases();

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_008_1_with_global_limit_reached_runs_leave_by_priority_then_arrival(string db)
    {
        using var env = new TestEnv(db, output, o => o with { GlobalLimit = 1, AgentCount = 1 });
        await env.StartCoreAsync();
        var blocker = await env.SubmitAsync("blocker");
        await TestEnv.WaitUntilAsync(() => env.Scalar("SELECT COUNT(*) FROM runs WHERE status = 'running'") == 1, TimeSpan.FromSeconds(10), "blocker running");

        var order = new[] { ("low-1", Priority.Low), ("normal-1", Priority.Normal), ("high-1", Priority.High), ("high-2", Priority.High), ("normal-2", Priority.Normal) };
        var ids = new Dictionary<string, string>();
        foreach (var (key, p) in order) ids[await env.SubmitAsync(key, "flow-beta", p)] = key;

        env.Cluster.StartAgent(0);
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(120));
        var started = env.Query("SELECT run_id FROM runs WHERE run_id <> @b ORDER BY started_at, seq", r => r.S(0), ("@b", blocker)).Select(r => ids[r]).ToList();
        output.WriteLine(string.Join(" > ", started));
        Assert.Equal(["high-1", "high-2", "normal-1", "normal-2", "low-1"], started);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_008_2_per_flow_limit_is_respected_while_other_flows_proceed(string db)
    {
        using var env = new TestEnv(db, output, o => o with { FlowLimit = 1, GlobalLimit = 6 });
        await env.StartCoreAsync();
        for (var i = 0; i < 3; i++) await env.SubmitAsync($"alpha-{i}", "flow-alpha");
        await env.SubmitAsync("beta-0", "flow-beta");
        env.Cluster.StartAgent(0);
        env.Cluster.StartAgent(1);
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(120));

        var runs = env.Query("SELECT flow, started_at, finished_at FROM runs", r => (Flow: r.S(0), Start: r.L(1), End: r.L(2)));
        foreach (var flow in runs.GroupBy(r => r.Flow))
            foreach (var r in flow)
                Assert.DoesNotContain(flow, x => x != r && x.Start < r.End && r.Start < x.End); // never two at once per flow
        var beta = runs.Single(r => r.Flow == "flow-beta");
        Assert.True(beta.Start < runs.Where(r => r.Flow == "flow-alpha").Max(r => r.Start), "flow-beta must not wait for flow-alpha's queue");
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_008_3_agent_never_receives_more_steps_than_its_slots(string db)
    {
        using var env = new TestEnv(db, output, o => o with { Slots = 2, AgentCount = 1, GlobalLimit = 6, FlowLimit = 6 });
        await env.StartCoreAsync();
        env.Cluster.StartAgent(0);
        for (var i = 0; i < 6; i++) await env.SubmitAsync($"slots-{i}");
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(120));

        var intervals = env.Query("SELECT dispatched_at, finished_at FROM attempts", r => (r.L(0), r.L(1)));
        var events = intervals.SelectMany(i => new[] { (T: i.Item1, D: 1), (T: i.Item2, D: -1) }).OrderBy(e => e.T).ThenBy(e => e.D);
        var max = 0;
        var cur = 0;
        foreach (var e in events) max = Math.Max(max, cur += e.D);
        output.WriteLine($"max concurrent attempts on agent-1: {max}");
        Assert.InRange(max, 1, 2);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_008_6_run_exceeding_max_wait_ends_expired(string db)
    {
        using var env = new TestEnv(db, output, o => o with { GlobalLimit = 1 });
        await env.StartCoreAsync();
        await env.SubmitAsync("blocker"); // no agent: the blocker keeps the only slot
        var late = await env.SubmitAsync("late", maxWaitMs: 500);
        await TestEnv.WaitUntilAsync(() => env.Query("SELECT status FROM runs WHERE run_id = @r", r => r.S(0), ("@r", late)).Single() == RunStatus.Expired,
            TimeSpan.FromSeconds(10), "late run expired");
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_008_7_queue_survives_core_restart_without_loss_or_duplicates(string db)
    {
        using var env = new TestEnv(db, output, o => o with { GlobalLimit = 1 });
        await env.StartCoreAsync();
        var ids = new List<string>();
        for (var i = 0; i < 10; i++) ids.Add(await env.SubmitAsync($"q-{i}"));

        env.Cluster.KillCore();
        env.Cluster.StartCore();
        await env.Cluster.WaitReadyAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(10, env.Scalar("SELECT COUNT(*) FROM runs"));
        for (var i = 0; i < 10; i++) Assert.Equal(ids[i], await env.SubmitAsync($"q-{i}")); // same key, same run

        env.Cluster.StartAgent(0);
        env.Cluster.StartAgent(1);
        await env.WaitAllFinalAsync(TimeSpan.FromSeconds(180));
        Assert.Equal(10, env.Scalar("SELECT COUNT(*) FROM runs WHERE status = 'succeeded'"));
        Assert.True(env.Verify().Ok);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task CA_012_2_agent_with_incompatible_protocol_version_is_rejected(string db)
    {
        using var env = new TestEnv(db, output, o => o with { AgentProtocolVersion = 99, AgentCount = 1 });
        await env.StartCoreAsync();
        env.Cluster.StartAgent(0);
        await TestEnv.WaitUntilAsync(() => env.Logs("agent-1.log").Contains("rejected_by_core"), TimeSpan.FromSeconds(20), "agent rejected");
        Assert.Contains("incompatible protocol version", env.Logs("agent-1.log"));
        Assert.Equal(0, (await env.Cluster.WaitReadyAsync(TimeSpan.FromSeconds(5))).ConnectedAgents);
    }
}
