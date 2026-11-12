using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Tests;

/// <summary>The attempts' log lines on their way to the core (agent protocol, <c>LogBatch</c> and <c>LogAck</c>;
/// DEC-88; ADR-009): gapless positions from 1, the same positions when a batch is sent again, the lines of an
/// attempt before its result, and a buffer that is released and bounded.</summary>
public sealed class AttemptLogShipperTests : IDisposable
{
    private static readonly AttemptRef Attempt = new() { AttemptId = "00000000-0000-7000-8000-000000000001", DispatchSeq = 1 };

    private readonly AttemptLogShipper shipper = new(TimeProvider.System);
    private readonly List<AgentMessage> sent = [];

    public void Dispose() => shipper.Dispose();

    private Task Send(AgentMessage message)
    {
        lock (sent)
        {
            sent.Add(message);
        }

        return Task.CompletedTask;
    }

    private List<ulong> Positions() => [.. sent.Where(m => m.Logs is not null).SelectMany(m => m.Logs.Lines).Select(l => l.Seq)];

    private void Write(int count)
    {
        for (var i = 0; i < count; i++)
        {
            shipper.Write(Attempt, LogLevel.Info, LogSource.Step, $"line {i}", string.Empty);
        }
    }

    [Fact]
    public async Task DEC_88_lines_get_gapless_positions_and_batches_of_at_most_500()
    {
        Write(1201);
        await shipper.OnSessionAsync(Send);

        Assert.Equal(Enumerable.Range(1, 1201).Select(i => (ulong)i), Positions());
        Assert.All(sent, m => Assert.True(m.Logs.Lines.Count <= AttemptLogShipper.MaxBatchLines));
    }

    [Fact]
    public async Task DEC_88_unacknowledged_lines_are_sent_again_on_the_next_session_with_the_same_positions()
    {
        Write(3);
        await shipper.OnSessionAsync(Send);
        shipper.Acknowledged(new LogAck { Attempt = Attempt, StoredThroughSeq = 1 });
        shipper.OnSessionEnded();
        sent.Clear();

        Write(1);
        await shipper.OnSessionAsync(Send);

        // Lines 2 and 3 again, with their positions, then the new one: the core stores each position once.
        Assert.Equal([2UL, 3UL, 4UL], Positions());
    }

    [Fact]
    public async Task ADR_009_the_lines_of_an_attempt_leave_before_its_result_and_its_buffer_goes_with_the_result_ack()
    {
        var work = new LogShippingWork(new FakeWork(), shipper);
        await work.OnSessionAsync(Send, TestContext.Current.CancellationToken);
        Write(3);
        var result = new AgentMessage { Result = new StepResult { ResultId = "result-1", Attempt = Attempt } };

        await work.OnDispatchAsync(new Dispatch { Attempt = Attempt }, true, Send, TestContext.Current.CancellationToken);
        await FakeWork.Last!(result);

        Assert.Equal(AgentMessage.BodyOneofCase.Logs, sent[0].BodyCase);
        Assert.Equal(AgentMessage.BodyOneofCase.Result, sent[^1].BodyCase);
        // The core stored nothing (the attempt was no longer live), yet the result was recorded: nothing stays.
        shipper.Acknowledged(new LogAck { Attempt = Attempt, StoredThroughSeq = 0 });
        Assert.Equal(3, shipper.Buffered);
        await work.OnResultAckAsync(new ResultAck { ResultId = "result-1", Status = AckStatus.Accepted }, TestContext.Current.CancellationToken);
        Assert.Equal(0, shipper.Buffered);

        // A late line of a closed attempt never starts its log at position 1 again.
        Write(1);
        Assert.Equal(0, shipper.Buffered);
    }

    [Fact]
    public async Task DEC_88_the_buffer_of_an_attempt_is_bounded_and_says_how_many_lines_it_dropped()
    {
        await shipper.OnSessionAsync(_ => Task.CompletedTask);
        Write(AttemptLogShipper.MaxBufferedLines);
        await shipper.FlushAsync();
        shipper.OnSessionEnded();

        // Nothing was acknowledged: what was sent counts against the bound too.
        Write(10);

        Assert.True(shipper.Buffered <= AttemptLogShipper.MaxBufferedLines + 1, $"{shipper.Buffered} lines buffered");
        sent.Clear();
        await shipper.OnSessionAsync(Send);
        Assert.Contains(sent.SelectMany(m => m.Logs.Lines), l => l.Source == LogSource.Agent && l.Message.Contains("were dropped", StringComparison.Ordinal));
    }

    /// <summary>Work that keeps the send it was given, so the test sends the result through it.</summary>
    private sealed class FakeWork : IAgentWork
    {
        public static Func<AgentMessage, Task>? Last { get; private set; }

        public IReadOnlyList<AttemptRef> InFlight => [];

        public ulong LastDispatchSeq => 0;

        public Task OnDispatchAsync(Dispatch dispatch, bool leaseValid, Func<AgentMessage, Task> send, CancellationToken cancellation)
        {
            Last = send;
            return Task.CompletedTask;
        }

        public Task OnCancelAsync(Cancel cancel, CancellationToken cancellation) => Task.CompletedTask;

        public Task OnResultAckAsync(ResultAck ack, CancellationToken cancellation) => Task.CompletedTask;

        public Task OnSessionAsync(Func<AgentMessage, Task> send, CancellationToken cancellation) => Task.CompletedTask;

        public void OnSessionEnded()
        {
        }

        public Task OnLeaseLostAsync(CancellationToken cancellation) => Task.CompletedTask;
    }
}
