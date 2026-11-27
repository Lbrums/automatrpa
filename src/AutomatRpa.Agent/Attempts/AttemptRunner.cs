using System.Collections.Concurrent;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Attempts;

/// <summary>How a step process ended, as the step contract reports it (ADR-007 Part 2).</summary>
/// <param name="Outcome">Succeeded, failed or cancelled.</param>
/// <param name="FailureCategory">The category when it failed (RF-003).</param>
/// <param name="OutputsJson">The outputs, a JSON object.</param>
/// <param name="Message">The error message, masked.</param>
/// <param name="StateJson">The persistent state writes of a successful step (RF-028), a JSON object; empty when none.</param>
public sealed record StepOutcome(Outcome Outcome, FailureCategory FailureCategory = FailureCategory.Unspecified, string OutputsJson = "{}", string Message = "", string StateJson = "");

/// <summary>A started step process.</summary>
public interface IStepProcess
{
    /// <summary>Completes when the process has ended, with how it ended.</summary>
    Task<StepOutcome> Completion { get; }

    /// <summary>Asks the process to stop, and ends it by force after <paramref name="grace"/> (CA-004.4).</summary>
    Task StopAsync(TimeSpan grace);
}

/// <summary>Starts step processes. The step contract implementation (ADR-007 Part 2) and, on Windows, the
/// isolation of ADR-006 sit behind it.</summary>
public interface IStepLauncher
{
    /// <summary>Starts the process of <paramref name="dispatch"/>; throws when it cannot start.</summary>
    Task<IStepProcess> StartAsync(Dispatch dispatch, CancellationToken cancellation);
}

/// <summary>The agent's attempts (ADR-007 Part 1, rules 3, 7, 8 and 9):
/// <list type="bullet">
/// <item>a dispatch is registered, and its sequence written to disk, before its process starts (rule 8);</item>
/// <item>a dispatch that cannot start is refused, and a slot counts as free only once its process ended (rule 9);</item>
/// <item>a new attempt of a step that still runs first ends the old one (rule 8);</item>
/// <item>every final result goes to the outbox before it is sent, and is sent again at each session until the core
/// answers (rule 7, CA-009.5);</item>
/// <item>when the lease expires, every attempt is stopped and none starts (rule 3).</item>
/// </list></summary>
/// <param name="launcher">Starts the step processes.</param>
/// <param name="store">The agent's durable state.</param>
/// <param name="slots">How many attempts run at once.</param>
/// <param name="clock">The clock.</param>
/// <param name="readiness">Why no attempt may start now, or null when they may: on Windows the check of the slot
/// firewall rule (DEC-96, DEC-98), so a dispatch is refused while the rule is missing or wrong (fail closed,
/// T-03).</param>
public sealed class AttemptRunner(IStepLauncher launcher, AgentStateStore store, uint slots, TimeProvider clock, Func<string?>? readiness = null) : IAgentWork
{
    private readonly ConcurrentDictionary<string, Running> running = new(StringComparer.Ordinal);

    // Dispatches received whose process is still starting. They count as in flight from before the dispatch is
    // recorded as processed until the attempt runs or is refused: otherwise a heartbeat in between reports the
    // dispatch as received but the attempt as gone, and the core interrupts a step that is starting (rule 8,
    // DEC-62; seen on Windows, where a process takes longer to start, in the core-kill test CA-009.1).
    private readonly ConcurrentDictionary<string, AttemptRef> starting = new(StringComparer.Ordinal);
    private readonly Lock sending = new();
    private Func<AgentMessage, Task>? send;

    /// <inheritdoc />
    /// <remarks>Read in the order an attempt moves (starting, running, outbox): it enters the next set before it
    /// leaves the previous one, so a read that misses it in one set finds it in the next.</remarks>
    public IReadOnlyList<AttemptRef> InFlight
    {
        get
        {
            var starts = starting.Values;
            var runs = running.Values.Select(r => r.Attempt).ToList();
            var results = store.Pending().Select(r => r.Attempt);
            return [.. starts.Concat(runs).Concat(results).DistinctBy(a => (a.AttemptId, a.DispatchSeq))];
        }
    }

    /// <inheritdoc />
    public ulong LastDispatchSeq => store.LastDispatchSeq;

    /// <summary>The attempts whose process has not ended yet.</summary>
    public int Busy => running.Count;

    /// <inheritdoc />
    public async Task OnDispatchAsync(Dispatch dispatch, bool leaseValid, Func<AgentMessage, Task> send, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        ArgumentNullException.ThrowIfNull(send);
        starting[dispatch.Attempt.AttemptId] = dispatch.Attempt;
        try
        {
            store.Processed(dispatch.Attempt.DispatchSeq);
            await StartAsync(dispatch, leaseValid, send, cancellation).ConfigureAwait(false);
        }
        finally
        {
            // After the attempt is in the running set or its refusal is sent.
            starting.TryRemove(dispatch.Attempt.AttemptId, out _);
        }
    }

    private async Task StartAsync(Dispatch dispatch, bool leaseValid, Func<AgentMessage, Task> send, CancellationToken cancellation)
    {

        // Rule 8: a new attempt of a step that still runs here ends the old one first.
        foreach (var older in running.Values.Where(r => r.StepRunId == dispatch.StepRunId && r.Attempt.AttemptId != dispatch.Attempt.AttemptId).ToList())
        {
            await older.Process.StopAsync(TimeSpan.Zero).ConfigureAwait(false);
            await older.Finished.ConfigureAwait(false);
        }

        var refusal = !leaseValid ? (RefusalReason.LeaseExpired, "the lease expired")
            : running.Count >= slots ? (RefusalReason.NoFreeSlot, "every slot is busy")
            : readiness?.Invoke() is { } notReady ? (RefusalReason.StartFailed, notReady)
            : ((RefusalReason, string)?)null;
        if (refusal is null)
        {
            IStepProcess process;
            try
            {
                process = await launcher.StartAsync(dispatch, cancellation).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                refusal = (RefusalReason.StartFailed, "the step process could not start");
                process = null!;
            }

            if (refusal is null)
            {
                var entry = new Running(dispatch, process);
                running[dispatch.Attempt.AttemptId] = entry;
                // Watched before AttemptStarted goes out: when the stream breaks on that write (the core was killed,
                // CA-009.1) the process still runs, and its result must still reach the outbox (rule 7).
                entry.Finished = FinishAsync(entry);
                try
                {
                    await send(new AgentMessage { Started = new AttemptStarted { Attempt = dispatch.Attempt, StartedAtUnixMs = clock.GetUtcNow().ToUnixTimeMilliseconds() } }).ConfigureAwait(false);
                }
                catch (Exception e) when (e is Grpc.Core.RpcException or InvalidOperationException or OperationCanceledException or IOException)
                {
                    // The session broke; the next Hello reports the attempt in flight (rule 8).
                }

                return;
            }
        }

        await send(new AgentMessage { Refused = new DispatchRefused { Attempt = dispatch.Attempt, Reason = refusal.Value.Item1, Detail = refusal.Value.Item2 } }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task OnCancelAsync(Cancel cancel, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(cancel);
        if (running.TryGetValue(cancel.Attempt.AttemptId, out var entry))
        {
            await entry.Process.StopAsync(TimeSpan.FromMilliseconds(entry.Dispatch.CancelGraceMs)).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task OnResultAckAsync(ResultAck ack, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(ack);
        store.Drop(ack.ResultId);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task OnSessionAsync(Func<AgentMessage, Task> send, CancellationToken cancellation)
    {
        lock (sending)
        {
            this.send = send;
        }

        foreach (var result in store.Pending())
        {
            await TrySendAsync(new AgentMessage { Result = result }).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void OnSessionEnded()
    {
        lock (sending)
        {
            send = null;
        }
    }

    /// <inheritdoc />
    public async Task OnLeaseLostAsync(CancellationToken cancellation)
    {
        foreach (var entry in running.Values.ToList())
        {
            entry.LeaseLost = true;
            await entry.Process.StopAsync(TimeSpan.Zero).ConfigureAwait(false);
        }
    }

    /// <summary>Waits for the process, keeps its result in the outbox, frees the slot and sends the result.</summary>
    private async Task FinishAsync(Running entry)
    {
        StepOutcome outcome;
        try
        {
            outcome = await entry.Process.Completion.ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            outcome = new StepOutcome(Outcome.Failed, FailureCategory.Internal, Message: "the agent lost track of the step process");
        }

        if (entry.LeaseLost && outcome.Outcome != Outcome.Succeeded)
        {
            // Stopped because the lease expired: the step did not fail by itself (RF-003).
            outcome = new StepOutcome(Outcome.Failed, FailureCategory.Interrupted, Message: "the agent lost its lease");
        }

        var result = new StepResult
        {
            ResultId = Guid.CreateVersion7(clock.GetUtcNow()).ToString(),
            Attempt = entry.Attempt,
            Outcome = outcome.Outcome,
            OutputsJson = outcome.OutputsJson,
            StateJson = outcome.Outcome == Outcome.Succeeded ? outcome.StateJson : string.Empty,
            FailureCategory = outcome.Outcome == Outcome.Failed ? outcome.FailureCategory : FailureCategory.Unspecified,
            Message = outcome.Message,
            FinishedAtUnixMs = clock.GetUtcNow().ToUnixTimeMilliseconds(),
        };
        store.Keep(result);
        running.TryRemove(entry.Attempt.AttemptId, out _);
        await TrySendAsync(new AgentMessage { Result = result }).ConfigureAwait(false);
    }

    /// <summary>Sends on the current session, if any; a result left unsent waits in the outbox for the next one.</summary>
    private async Task TrySendAsync(AgentMessage message)
    {
        Func<AgentMessage, Task>? current;
        lock (sending)
        {
            current = send;
        }

        if (current is null)
        {
            return;
        }

        try
        {
            await current(message).ConfigureAwait(false);
        }
        catch (Exception e) when (e is Grpc.Core.RpcException or InvalidOperationException or OperationCanceledException or IOException)
        {
            // The session broke; the outbox keeps the result.
        }
    }

    private sealed class Running(Dispatch dispatch, IStepProcess process)
    {
        public Dispatch Dispatch { get; } = dispatch;

        public AttemptRef Attempt => Dispatch.Attempt;

        public string StepRunId => Dispatch.StepRunId;

        public IStepProcess Process { get; } = process;

        public Task Finished { get; set; } = Task.CompletedTask;

        public bool LeaseLost { get; set; }
    }
}
