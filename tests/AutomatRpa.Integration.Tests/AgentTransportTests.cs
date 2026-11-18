using System.Reflection;
using AutomatRpa.Agent.Admin;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Protocol.Agent.V1;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace AutomatRpa.Integration.Tests;

/// <summary>The agent and the core over gRPC with mutual TLS (ADR-007 Part 1, DEC-56, RF-012).</summary>
public class AgentTransportTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"timed out waiting until {what}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task CA_012_3_the_agent_connects_out_to_the_core_and_keeps_a_valid_lease()
    {
        await using var core = await CoreServer.StartAsync(new AgentSessionOptions { HeartbeatIntervalMs = 200, LeaseMs = 1400, LostAfterMs = 2000 });
        var agent = core.Agent(CoreServer.AgentA, new RefusingWork());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var running = agent.RunAsync(stop.Token);
        await Until(() => agent.Session is not null && agent.LeaseValid, "the agent has a session and a valid lease");

        Assert.Equal(("agent-a", "development", 200u), (agent.Session!.AgentId, agent.Session.Environment, agent.Session.HeartbeatIntervalMs));
        Assert.Equal("connected", core.Scalar("SELECT status FROM agents WHERE id = 'agent-a'"));
        Assert.Contains("agent-a", core.Channel.ConnectedAgents);

        // Heartbeats keep the session alive past the time to loss.
        await Task.Delay(2500, TestContext.Current.CancellationToken);
        Assert.Empty(await core.Channel.CheckLostAsync());
        Assert.True(agent.LeaseValid);

        await stop.CancelAsync();
        Assert.Equal(RejectReason.Unspecified, (await running).Reason);
        await Until(() => (string?)core.Scalar("SELECT status FROM agents WHERE id = 'agent-a'") == "disconnected", "the core sees the stream closed");
    }

    [Fact]
    public void CA_012_3_the_agent_has_no_network_listener()
    {
        // The agent only opens outbound connections (AP-03). Its one server is the local administration channel
        // of ADR-013 item 9, on a named pipe or a Unix socket, never a network port (see the next test).
        var agent = typeof(AgentConnection).Assembly;
        var references = agent.GetReferencedAssemblies().Select(a => a.Name!).ToList();
        Assert.DoesNotContain(references, r => r is "System.Net.HttpListener");
        var listeners = agent.GetTypes()
            .SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(f => f.FieldType == typeof(System.Net.Sockets.TcpListener) || f.FieldType == typeof(System.Net.Sockets.UdpClient))
            .ToList();
        Assert.Empty(listeners);
    }

    [Fact]
    public async Task CA_012_3_the_agents_local_administration_channel_listens_on_no_network_port()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("on Windows the channel is the agent's named pipe; this checks the Linux development transport");
            return;
        }

        var directory = Directory.CreateTempSubdirectory("arp-agent-admin-").FullName;
        try
        {
            var socket = Path.Combine(directory, "admin", "agent.sock");
            await using var host = await AgentAdminHost.StartUnixSocketAsync(socket, new AgentAdminOptions("0.0.0-test", new NoSlots()),
                new LogAgentAdminAudit(TextWriter.Null, TimeProvider.System), cancellation: TestContext.Current.CancellationToken);

            var addresses = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
            Assert.NotEmpty(addresses);
            Assert.All(addresses, a => Assert.StartsWith("http://unix:", a, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class NoSlots : ISlotPasswords
    {
        public IReadOnlyCollection<string> Slots => [];

        public (bool HasPassword, bool RotationPending) State(string slot) => (false, false);

        public void Stage(string slot, ReadOnlySpan<char> password) => throw new NotSupportedException();

        public bool Commit(string slot) => throw new NotSupportedException();
    }

    [Fact]
    public async Task CA_012_2_an_agent_of_an_incompatible_version_is_refused_with_an_explicit_message()
    {
        await using var core = await CoreServer.StartAsync(new AgentSessionOptions { MinimumAgentVersion = new Version(2, 0) });

        var stop = await core.Agent(CoreServer.AgentA, new RefusingWork(), version: "1.9.0").RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(RejectReason.AgentVersion, stop.Reason);
        Assert.Contains("2.0", stop.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RF_012_a_certificate_of_no_agent_is_refused()
    {
        await using var core = await CoreServer.StartAsync();

        var stop = await core.Agent(CoreServer.Stranger, new RefusingWork()).RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(RejectReason.UnknownAgent, stop.Reason);
    }

    [Fact]
    public async Task T_01_the_agent_talks_only_to_the_core_it_trusts()
    {
        await using var core = await CoreServer.StartAsync();
        var options = new AgentConnectionOptions(core.Address, CoreServer.AgentA, "sha256:" + new string('0', 64), "1.0.0", 1, [])
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
        };
        var agent = new AgentConnection(options, new RefusingWork(), TimeProvider.System);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(2));

        var result = await agent.RunAsync(stop.Token);

        Assert.Equal(RejectReason.Unspecified, result.Reason);
        Assert.Null(agent.Session);
        Assert.Equal("disconnected", core.Scalar("SELECT status FROM agents WHERE id = 'agent-a'"));
    }

    [Fact]
    public async Task ADR_007_a_dispatch_travels_to_the_agent_and_its_refusal_back_to_the_core()
    {
        await using var core = await CoreServer.StartAsync(new AgentSessionOptions { HeartbeatIntervalMs = 200, LeaseMs = 1400, LostAfterMs = 2000 });
        var work = new RefusingWork();
        var agent = core.Agent(CoreServer.AgentA, work);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var running = agent.RunAsync(stop.Token);
        await Until(() => agent.Session is not null && agent.LeaseValid, "the agent is connected");

        Assert.True(await core.Channel.DispatchAsync("agent-a", "step-1", new Dispatch()));

        await Until(() => (string?)core.Scalar("SELECT state FROM attempts") == "refused", "the refusal reaches the core");
        Assert.Equal("pending", core.Scalar("SELECT state FROM step_runs WHERE id = 'step-1'"));
        await Until(() => work.LastDispatchSeq == 1, "the agent records the dispatch it processed");
        Assert.False(await core.Channel.DispatchAsync("agent-nobody", "step-1", new Dispatch()));
        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public async Task ADR_007_a_new_connection_of_the_same_agent_supersedes_the_old_one()
    {
        await using var core = await CoreServer.StartAsync(new AgentSessionOptions { HeartbeatIntervalMs = 200, LeaseMs = 1400, LostAfterMs = 2000 });
        var first = core.Agent(CoreServer.AgentA, new RefusingWork());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var firstRun = first.RunAsync(stop.Token);
        await Until(() => first.Session is not null, "the first session opens");

        var second = core.Agent(CoreServer.AgentA, new RefusingWork());
        var secondRun = second.RunAsync(stop.Token);

        Assert.Equal(RejectReason.Superseded, (await firstRun.WaitAsync(Patience, TestContext.Current.CancellationToken)).Reason);
        await Until(() => second.Session is not null, "the second session opens");
        await stop.CancelAsync();
        await secondRun;
    }

    [Fact]
    public async Task CA_009_2_an_agent_that_stops_answering_is_lost_and_its_stream_closed()
    {
        await using var core = await CoreServer.StartAsync(new AgentSessionOptions { HeartbeatIntervalMs = 200, LeaseMs = 700, LostAfterMs = 1000 });
        var agent = core.Agent(CoreServer.AgentA, new RefusingWork());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var running = agent.RunAsync(stop.Token);
        await Until(() => agent.Session is not null, "the agent is connected");

        await stop.CancelAsync();
        await running;
        await Task.Delay(1200, TestContext.Current.CancellationToken);

        Assert.Equal(["agent-a"], await core.Channel.CheckLostAsync());
        Assert.Equal("lost", core.Scalar("SELECT status FROM agents WHERE id = 'agent-a'"));
        Assert.DoesNotContain("agent-a", core.Channel.ConnectedAgents);
    }

    [Fact]
    public async Task CA_009_1_a_write_broken_by_the_transport_makes_the_agent_reconnect()
    {
        // When the core dies, a write on the open stream can fail with the transport's IOException instead of an
        // RpcException (Windows). The agent must treat it like any broken stream and connect again.
        await using var core = await CoreServer.StartAsync(new AgentSessionOptions { HeartbeatIntervalMs = 200, LeaseMs = 1400, LostAfterMs = 2000 });
        var work = new BrokenOnceWork();
        var agent = core.Agent(CoreServer.AgentA, work);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var running = agent.RunAsync(stop.Token);
        await Until(() => work.Sessions >= 2 && agent.Session is not null, "the agent reconnects after the broken write");

        await stop.CancelAsync();
        Assert.Equal(RejectReason.Unspecified, (await running).Reason);
    }

    private sealed class BrokenOnceWork : IAgentWork
    {
        private readonly RefusingWork inner = new();
        private int sessions;

        public int Sessions => Volatile.Read(ref sessions);

        public ulong LastDispatchSeq => inner.LastDispatchSeq;

        public IReadOnlyList<AttemptRef> InFlight => inner.InFlight;

        public Task OnDispatchAsync(Dispatch dispatch, bool leaseValid, Func<AgentMessage, Task> send, CancellationToken cancellation) =>
            inner.OnDispatchAsync(dispatch, leaseValid, send, cancellation);

        public Task OnCancelAsync(Cancel cancel, CancellationToken cancellation) => inner.OnCancelAsync(cancel, cancellation);

        public Task OnResultAckAsync(ResultAck ack, CancellationToken cancellation) => inner.OnResultAckAsync(ack, cancellation);

        public Task OnSessionAsync(Func<AgentMessage, Task> send, CancellationToken cancellation) =>
            Interlocked.Increment(ref sessions) == 1
                ? throw new IOException("Unable to write data to the transport connection: fake reset.")
                : inner.OnSessionAsync(send, cancellation);

        public void OnSessionEnded() => inner.OnSessionEnded();

        public Task OnLeaseLostAsync(CancellationToken cancellation) => inner.OnLeaseLostAsync(cancellation);
    }
}
