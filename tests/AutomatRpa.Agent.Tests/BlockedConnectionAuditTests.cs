using AutomatRpa.Abstractions.Isolation;
using AutomatRpa.Agent.Admin;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Agent.Network;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Tests;

/// <summary>The agent's side of CA-029.1 (RF-029, DEC-143): the connections the system recorded as blocked are told
/// to belong to an attempt by its process ids and its time, kept in a durable outbox, sent on the open session and
/// again on every new one until the core acknowledges them, the first of each destination only and up to a limit
/// per attempt.</summary>
public sealed class BlockedConnectionAuditTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly string state = Directory.CreateTempSubdirectory("arp-blocked-").FullName;
    private readonly ManualClock clock = new(Start);
    private readonly FakeLog source = new();
    private readonly List<AgentMessage> sent = [];

    public void Dispose() => Directory.Delete(state, recursive: true);

    private static AttemptRef Attempt(ulong seq = 7) => new() { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = seq };

    private Task Send(AgentMessage message)
    {
        sent.Add(message);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task CA_029_1_a_block_of_an_attempt_s_process_is_sent_and_kept_until_the_core_acknowledges_it()
    {
        var processes = new AttemptProcesses(clock);
        var attempt = Attempt();
        var step = new FakeStep(100, 101);
        processes.Track(attempt, step);
        source.Newest = 10;
        var audit = new BlockedConnectionAudit(state, source, processes, clock);

        // The first poll starts from the newest record: what came before the agent is not read.
        source.Add(5, 100, "8.8.8.8", 443);
        Assert.Equal(0, await audit.PollAsync());
        await audit.OnSessionAsync(Send);

        source.Add(11, 101, "8.8.8.8", 443, "tcp", "py.exe");
        source.Add(12, 999, "8.8.4.4", 443);
        Assert.Equal(1, await audit.PollAsync());
        var record = Assert.Single(sent).ConnectionBlocked;
        Assert.Equal((attempt.AttemptId, 7ul, "8.8.8.8", 443u, "tcp", 101u), (record.Attempt.AttemptId, record.Attempt.DispatchSeq, record.Destination, record.Port, record.Protocol, record.ProcessId));
        Assert.Equal("py.exe", record.Application);
        Assert.Equal(Start.ToUnixTimeMilliseconds(), record.AtUnixMs);

        // A restarted agent still has it, sends it on the next session and drops it at the acknowledgement.
        audit.OnSessionEnded();
        var again = new BlockedConnectionAudit(state, source, processes, clock);
        sent.Clear();
        await again.OnSessionAsync(Send);
        Assert.Equal(record.RecordId, Assert.Single(sent).ConnectionBlocked.RecordId);
        again.Acknowledged(new ConnectionBlockedAck { RecordId = record.RecordId });
        again.Acknowledged(new ConnectionBlockedAck { RecordId = "not-a-uuid" });
        Assert.Empty(again.Pending());
    }

    [Fact]
    public async Task CA_029_1_each_destination_of_an_attempt_is_reported_once_and_at_most_twenty()
    {
        var processes = new AttemptProcesses(clock);
        var attempt = Attempt();
        processes.Track(attempt, new FakeStep(100));
        var audit = new BlockedConnectionAudit(state, source, processes, clock);
        await audit.PollAsync();

        source.Add(1, 100, "8.8.8.8", 443);
        source.Add(2, 100, "8.8.8.8", 443);
        source.Add(3, 100, "8.8.8.8", 80);
        source.Add(4, 100, "8.8.8.8", 53, "udp");
        Assert.Equal(3, await audit.PollAsync());
        for (var i = 0; i < 30; i++)
        {
            source.Add(10 + i, 100, $"10.0.0.{i}", 443);
        }

        Assert.Equal(BlockedConnectionAudit.PerAttempt - 3, await audit.PollAsync());
        Assert.Equal(BlockedConnectionAudit.PerAttempt, audit.Pending().Count);
        // Nothing is read twice.
        Assert.Equal(0, await audit.PollAsync());
    }

    [Fact]
    public async Task CA_029_1_a_process_id_belongs_to_an_attempt_only_while_it_runs_and_a_moment_after()
    {
        var processes = new AttemptProcesses(clock);
        var attempt = Attempt();
        var step = new FakeStep(100);
        processes.Track(attempt, step);
        Assert.True(processes.Any);

        // Before the start, a reused id is someone else's.
        Assert.Null(processes.Find(100, Start - TimeSpan.FromMinutes(1)));
        Assert.Equal(attempt.AttemptId, processes.Find(100, Start)?.AttemptId);
        Assert.Null(processes.Find(200, Start));

        clock.Advance(TimeSpan.FromSeconds(30));
        step.Exit();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(attempt.AttemptId, processes.Find(100, clock.GetUtcNow() + TimeSpan.FromSeconds(2))?.AttemptId);
        Assert.Null(processes.Find(100, clock.GetUtcNow() + TimeSpan.FromSeconds(30)));

        // A minute after its end the attempt is forgotten.
        clock.Advance(AttemptProcesses.Linger + TimeSpan.FromSeconds(1));
        Assert.False(processes.Any);
        Assert.Null(processes.Find(100, Start));
    }

    [Fact]
    public async Task CA_029_1_a_log_the_agent_may_not_read_is_said_once_and_blocks_nothing()
    {
        var processes = new AttemptProcesses(clock);
        processes.Track(Attempt(), new FakeStep(100));
        using var log = new StringWriter();
        var audit = new BlockedConnectionAudit(state, source, processes, clock, log);
        source.Refuse = true;

        Assert.Equal(0, await audit.PollAsync());
        Assert.Equal(0, await audit.PollAsync());
        Assert.Single(log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Event Log Readers", log.ToString(), StringComparison.Ordinal);

        // Once readable again, it starts from the newest record.
        source.Refuse = false;
        source.Newest = 3;
        Assert.Equal(0, await audit.PollAsync());
        source.Add(4, 100, "8.8.8.8", 443);
        Assert.Equal(1, await audit.PollAsync());
    }

    [Fact]
    public async Task CA_029_1_a_record_that_the_session_does_not_take_waits_in_the_outbox()
    {
        var processes = new AttemptProcesses(clock);
        processes.Track(Attempt(), new FakeStep(100));
        var audit = new BlockedConnectionAudit(state, source, processes, clock);
        await audit.PollAsync();
        await audit.OnSessionAsync(_ => throw new IOException("the session broke"));

        source.Add(1, 100, "8.8.8.8", 443);
        Assert.Equal(1, await audit.PollAsync());
        Assert.Single(audit.Pending());

        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        await audit.RunAsync(TimeSpan.FromSeconds(2), stop.Token);
    }

    [Fact]
    public void CA_029_1_the_outbox_keeps_its_messages_by_uuid_only()
    {
        var outbox = new DurableOutbox<ConnectionBlockedAck>(Path.Combine(state, "box"), ".ack", ConnectionBlockedAck.Parser);
        Assert.Throws<ArgumentException>(() => outbox.Add("../escape", new ConnectionBlockedAck()));
        var id = Guid.NewGuid().ToString();
        outbox.Add(id, new ConnectionBlockedAck { RecordId = id });
        Assert.Equal(1, outbox.Count);
        outbox.Remove(id);
        Assert.Equal(0, outbox.Count);
    }

    [Fact]
    public async Task CA_029_1_the_auditing_work_hands_the_session_and_the_acknowledgements_to_the_blocked_connections()
    {
        var processes = new AttemptProcesses(clock);
        processes.Track(Attempt(), new FakeStep(100));
        var blocked = new BlockedConnectionAudit(state, source, processes, clock);
        await blocked.PollAsync();
        source.Add(1, 100, "8.8.8.8", 443);
        Assert.Equal(1, await blocked.PollAsync());
        IAgentWork work = new AuditingWork(new RefusingWork(), new CoreAgentAdminAudit(state, clock), blocked);

        await work.OnSessionAsync(Send, TestContext.Current.CancellationToken);
        var record = Assert.Single(sent).ConnectionBlocked;
        await work.OnConnectionBlockedAckAsync(new ConnectionBlockedAck { RecordId = record.RecordId }, TestContext.Current.CancellationToken);
        Assert.Empty(blocked.Pending());

        // A work that reports no blocked connection ignores the acknowledgement.
        IAgentWork plain = new RefusingWork();
        await plain.OnConnectionBlockedAckAsync(new ConnectionBlockedAck { RecordId = record.RecordId }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CA_029_1_a_session_that_breaks_keeps_the_pending_records_and_the_watch_polls_until_it_stops()
    {
        var processes = new AttemptProcesses(clock);
        processes.Track(Attempt(), new FakeStep(100));
        var audit = new BlockedConnectionAudit(state, source, processes, clock);
        await audit.PollAsync();
        source.Add(1, 100, "8.8.8.8", 443);
        source.Add(2, 100, "8.8.4.4", 443);
        await audit.PollAsync();

        var tries = 0;
        await audit.OnSessionAsync(_ =>
        {
            tries++;
            throw new IOException("the session broke");
        });
        Assert.Equal(1, tries);
        Assert.Equal(2, audit.Pending().Count);

        // The watch reads what comes while it runs.
        audit.OnSessionEnded();
        source.Add(3, 100, "1.0.0.1", 443);
        using var stop = new CancellationTokenSource();
        var watch = audit.RunAsync(TimeSpan.FromMilliseconds(10), stop.Token);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (audit.Pending().Count < 3 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        await stop.CancelAsync();
        await watch;
        Assert.Equal(3, audit.Pending().Count);
    }

    [Fact]
    public async Task CA_029_1_the_destinations_already_reported_are_forgotten_past_a_thousand_attempts()
    {
        var processes = new AttemptProcesses(clock);
        var audit = new BlockedConnectionAudit(state, source, processes, clock);
        await audit.PollAsync();
        var first = Attempt();
        processes.Track(first, new FakeStep(1));
        source.Add(1, 1, "8.8.8.8", 443);
        Assert.Equal(1, await audit.PollAsync());
        for (var i = 0; i < 1001; i++)
        {
            var pid = 10 + i;
            processes.Track(Attempt(), new FakeStep(pid));
            source.Add(10 + i, pid, "8.8.8.8", 443);
        }

        Assert.Equal(1001, await audit.PollAsync());
        // The first attempt's destination was forgotten, so a new block of it is reported again.
        source.Add(5000, 1, "8.8.8.8", 443);
        Assert.Equal(1, await audit.PollAsync());
    }

    private sealed class FakeLog : IBlockedConnectionSource
    {
        private readonly List<BlockedConnection> records = [];

        public long Newest { get; set; }

        public bool Refuse { get; set; }

        public void Add(long id, int pid, string destination, int port, string protocol = "tcp", string application = "python.exe") =>
            records.Add(new BlockedConnection(id, Start, pid, application, destination, port, protocol));

        public long Latest() => Refuse ? throw new UnauthorizedAccessException("the agent's account must be in Event Log Readers") : Newest;

        public IReadOnlyList<BlockedConnection> After(long recordId, int max) =>
            Refuse ? throw new UnauthorizedAccessException("the agent's account must be in Event Log Readers")
                : [.. records.Where(r => r.RecordId > recordId).OrderBy(r => r.RecordId).Take(max)];
    }

    private sealed class FakeStep(params int[] ids) : IHostedStep
    {
        private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StreamWriter Input => throw new NotSupportedException();

        public StreamReader Output => throw new NotSupportedException();

        public StreamReader ErrorOutput => throw new NotSupportedException();

        public bool HasExited => exited.Task.IsCompleted;

        public int ExitCode => 0;

        public string? LimitExceeded => null;

        public IReadOnlyCollection<int> ProcessIds => ids;

        public void Exit() => exited.TrySetResult();

        public Task WaitForExitAsync(CancellationToken cancellation = default) => exited.Task.WaitAsync(cancellation);

        public void Kill() => Exit();

        public void Dispose()
        {
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset now = now;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
