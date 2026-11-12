using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Steps;

/// <summary>Sends the log lines of the attempts to the core (agent protocol, <c>LogBatch</c>; DEC-88): each line
/// gets the next position of its attempt's log, starting at 1 with no gap, and goes in batches of at most 500
/// lines. Lines stay in memory until the core says it stored them, and are sent again on the next session; they
/// do not survive an agent crash, as the protocol says, while results do. The messages are already masked by the
/// launcher (CA-011.4).</summary>
/// <remarks>The core stores the lines of an attempt only while the attempt is live on this agent, so the lines of
/// an attempt are flushed before its result leaves (<see cref="LogShippingWork"/>). The buffer of an attempt is
/// bounded: beyond the limit the oldest unsent lines are dropped and one line says how many.</remarks>
public sealed class AttemptLogShipper(TimeProvider clock) : IStepLogSink
{
    /// <summary>Most lines in one batch (DEC-88).</summary>
    public const int MaxBatchLines = 500;

    /// <summary>Most lines of one attempt kept while the core does not acknowledge them.</summary>
    public const int MaxBufferedLines = 20_000;

    private readonly Lock gate = new();
    private readonly Dictionary<string, AttemptLog> attempts = new(StringComparer.Ordinal);
    private Func<AgentMessage, Task>? send;

    /// <inheritdoc />
    public void Write(AttemptRef attempt, LogLevel level, LogSource source, string message, string fieldsJson)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        lock (gate)
        {
            if (!attempts.TryGetValue(attempt.AttemptId, out var log))
            {
                attempts[attempt.AttemptId] = log = new AttemptLog(attempt);
            }

            if (log.Pending.Count >= MaxBufferedLines)
            {
                log.Pending.Dequeue();
                log.Dropped++;
            }

            log.Pending.Enqueue(new Line(clock.GetUtcNow().ToUnixTimeMilliseconds(), level, source, message ?? string.Empty, fieldsJson ?? string.Empty));
        }
    }

    /// <summary>A session started: everything not acknowledged is sent again.</summary>
    public async Task OnSessionAsync(Func<AgentMessage, Task> sender)
    {
        lock (gate)
        {
            send = sender;
            foreach (var log in attempts.Values)
            {
                // What was sent and not acknowledged goes back to the head of the queue, in order.
                if (log.Sent.Count > 0)
                {
                    var again = new Queue<Line>(log.Sent.Select(s => s.Line).Concat(log.Pending));
                    log.NextSeq = log.Sent[0].Seq;
                    log.Sent.Clear();
                    log.Pending = again;
                }
            }
        }

        await FlushAsync().ConfigureAwait(false);
    }

    /// <summary>The session ended: nothing is sent until the next one.</summary>
    public void OnSessionEnded()
    {
        lock (gate)
        {
            send = null;
        }
    }

    /// <summary>The core stored lines of an attempt.</summary>
    public void Acknowledged(LogAck ack)
    {
        ArgumentNullException.ThrowIfNull(ack);
        lock (gate)
        {
            if (ack.Attempt is not null && attempts.TryGetValue(ack.Attempt.AttemptId, out var log))
            {
                log.Sent.RemoveAll(s => s.Seq <= ack.StoredThroughSeq);
                if (log.Finished && log.Sent.Count == 0 && log.Pending.Count == 0)
                {
                    attempts.Remove(ack.Attempt.AttemptId);
                }
            }
        }
    }

    /// <summary>Sends every line waiting, of every attempt or of <paramref name="attemptId"/> alone.</summary>
    public async Task FlushAsync(string? attemptId = null)
    {
        while (true)
        {
            LogBatch? batch = null;
            Func<AgentMessage, Task>? sender;
            lock (gate)
            {
                sender = send;
                if (sender is null)
                {
                    return;
                }

                foreach (var log in attempts.Values)
                {
                    if ((attemptId is not null && log.Attempt.AttemptId != attemptId) || (log.Pending.Count == 0 && log.Dropped == 0))
                    {
                        continue;
                    }

                    batch = new LogBatch { Attempt = log.Attempt };
                    if (log.Dropped > 0)
                    {
                        log.Pending = new Queue<Line>(log.Pending.Prepend(new Line(clock.GetUtcNow().ToUnixTimeMilliseconds(), LogLevel.Warning, LogSource.Agent,
                            $"{log.Dropped} log lines were dropped: the agent's buffer for this attempt was full", string.Empty)));
                        log.Dropped = 0;
                    }

                    while (log.Pending.Count > 0 && batch.Lines.Count < MaxBatchLines)
                    {
                        var line = log.Pending.Dequeue();
                        var seq = log.NextSeq++;
                        log.Sent.Add((seq, line));
                        batch.Lines.Add(new LogLine { Seq = seq, AtUnixMs = line.At, Level = line.Level, Source = line.Source, Message = line.Message, FieldsJson = line.Fields });
                    }

                    break;
                }
            }

            if (batch is null)
            {
                return;
            }

            try
            {
                await sender(new AgentMessage { Logs = batch }).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException or Grpc.Core.RpcException)
            {
                // The session is going away: the lines stay in Sent and go again on the next one.
                return;
            }
        }
    }

    /// <summary>The attempt ended: its buffer goes once the core acknowledged its last line.</summary>
    public void Finished(string attemptId)
    {
        lock (gate)
        {
            if (attempts.TryGetValue(attemptId, out var log))
            {
                log.Finished = true;
                if (log.Sent.Count == 0 && log.Pending.Count == 0)
                {
                    attempts.Remove(attemptId);
                }
            }
        }
    }

    /// <summary>Flushes on an interval until <paramref name="cancellation"/> fires.</summary>
    public async Task RunAsync(TimeSpan interval, CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
            {
                await FlushAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed record Line(long At, LogLevel Level, LogSource Source, string Message, string Fields);

    private sealed class AttemptLog(AttemptRef attempt)
    {
        public AttemptRef Attempt => attempt;

        public Queue<Line> Pending { get; set; } = new();

        public List<(ulong Seq, Line Line)> Sent { get; } = [];

        public ulong NextSeq { get; set; } = 1;

        public int Dropped { get; set; }

        public bool Finished { get; set; }
    }
}

/// <summary>Work that also carries the attempts' logs: it hands each session to <see cref="AttemptLogShipper"/>,
/// flushes the lines of an attempt before its result or refusal leaves, and gives everything else to
/// <paramref name="inner"/>.</summary>
public sealed class LogShippingWork(IAgentWork inner, AttemptLogShipper logs) : IAgentWork
{
    /// <inheritdoc />
    public IReadOnlyList<AttemptRef> InFlight => inner.InFlight;

    /// <inheritdoc />
    public ulong LastDispatchSeq => inner.LastDispatchSeq;

    /// <inheritdoc />
    public Task OnDispatchAsync(Dispatch dispatch, bool leaseValid, Func<AgentMessage, Task> send, CancellationToken cancellation) =>
        inner.OnDispatchAsync(dispatch, leaseValid, Ordered(send), cancellation);

    /// <inheritdoc />
    public Task OnCancelAsync(Cancel cancel, CancellationToken cancellation) => inner.OnCancelAsync(cancel, cancellation);

    /// <inheritdoc />
    public Task OnResultAckAsync(ResultAck ack, CancellationToken cancellation) => inner.OnResultAckAsync(ack, cancellation);

    /// <inheritdoc />
    public async Task OnSessionAsync(Func<AgentMessage, Task> send, CancellationToken cancellation)
    {
        await logs.OnSessionAsync(send).ConfigureAwait(false);
        await inner.OnSessionAsync(Ordered(send), cancellation).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void OnSessionEnded()
    {
        logs.OnSessionEnded();
        inner.OnSessionEnded();
    }

    /// <inheritdoc />
    public Task OnLeaseLostAsync(CancellationToken cancellation) => inner.OnLeaseLostAsync(cancellation);

    /// <inheritdoc />
    public Task OnAdminAuditAckAsync(AdminAuditAck ack, CancellationToken cancellation) => inner.OnAdminAuditAckAsync(ack, cancellation);

    /// <inheritdoc />
    public Task OnLogAckAsync(LogAck ack, CancellationToken cancellation)
    {
        logs.Acknowledged(ack);
        return Task.CompletedTask;
    }

    /// <summary>The lines of an attempt leave before its result: the core stores them only while the attempt is
    /// live.</summary>
    private Func<AgentMessage, Task> Ordered(Func<AgentMessage, Task> send) => async message =>
    {
        if (message.BodyCase == AgentMessage.BodyOneofCase.Result && message.Result.Attempt is { } attempt)
        {
            await logs.FlushAsync(attempt.AttemptId).ConfigureAwait(false);
            logs.Finished(attempt.AttemptId);
        }

        await send(message).ConfigureAwait(false);
    };
}
