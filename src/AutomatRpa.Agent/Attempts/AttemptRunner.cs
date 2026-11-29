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
/// <param name="ArtifactsJson">The files the step kept besides its outputs, a JSON array of artifact values; empty when none.</param>
public sealed record StepOutcome(Outcome Outcome, FailureCategory FailureCategory = FailureCategory.Unspecified, string OutputsJson = "{}", string Message = "", string StateJson = "",
    string ArtifactsJson = "")
{
    /// <summary>The files the result names (RF-010), staged in <see cref="FilesDirectory"/>; empty when none.</summary>
    public IReadOnlyList<FileEntry> Files { get; init; } = [];

    /// <summary>The folder of the staged copies, each named by the hash of its path; null when there are none.</summary>
    public string? FilesDirectory { get; init; }

    /// <summary>The outputs moved to files because they went over the inline limit (Q-AG.1, CA-010.3).</summary>
    public IReadOnlyList<string> SpilledOutputs { get; init; } = [];
}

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
/// <param name="readiness">Why no attempt may start now, or null when they may, given the digest of the allowed
/// network destinations the dispatch carries: on Windows the check of the slot firewall rule (DEC-96, DEC-98,
/// DEC-141), so a dispatch is refused while the rule is missing, wrong, or applied for another list (fail closed,
/// T-03).</param>
/// <param name="uploader">Uploads the files a result names before the result goes out (RF-010); null sends results
/// without uploading.</param>
/// <param name="network">Keeps the allowed destinations each dispatch carries, for the local CLI (RF-029); null
/// keeps none.</param>
/// <param name="disk">The agent's disk quota (RF-010, DEC-147): a dispatch is refused while it is reached; null
/// checks none.</param>
/// <param name="drain">The agent's local drain (RNF-010, DEC-149): a dispatch is refused while it lasts; null drains
/// never.</param>
public sealed class AttemptRunner(
    IStepLauncher launcher, AgentStateStore store, uint slots, TimeProvider clock, Func<string, string?>? readiness = null, IAttemptFileUploader? uploader = null,
    NetworkAllowlistCache? network = null, AgentDiskQuota? disk = null, AgentDrain? drain = null) : IAgentWork
{
    private readonly ConcurrentDictionary<string, Running> running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> delivering = new(StringComparer.Ordinal);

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
        network?.Update(dispatch.NetworkAllowlist);

        // Rule 8: a new attempt of a step that still runs here ends the old one first.
        foreach (var older in running.Values.Where(r => r.StepRunId == dispatch.StepRunId && r.Attempt.AttemptId != dispatch.Attempt.AttemptId).ToList())
        {
            await older.Process.StopAsync(TimeSpan.Zero).ConfigureAwait(false);
            await older.Finished.ConfigureAwait(false);
        }

        var refusal = !leaseValid ? (RefusalReason.LeaseExpired, "the lease expired")
            : drain is { Draining: true } ? (RefusalReason.Draining, "the agent is draining for an update")
            : running.Count >= slots ? (RefusalReason.NoFreeSlot, "every slot is busy")
            : disk?.Refusal() is { } full ? (RefusalReason.DiskQuota, full)
            : readiness?.Invoke(dispatch.NetworkAllowlist?.Digest ?? string.Empty) is { } notReady ? (RefusalReason.StartFailed, notReady)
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
            if (result.Files.Count == 0)
            {
                await TrySendAsync(new AgentMessage { Result = result }).ConfigureAwait(false);
            }
            else
            {
                // Uploads take time: they never hold the session's read loop, which acknowledges heartbeats (rule 3).
                _ = Task.Run(() => DeliverAsync(result), CancellationToken.None);
            }
        }
    }

    /// <summary>Tasks of uploads in progress; tests wait on them.</summary>
    internal Task Deliveries => Task.WhenAll(deliveries.Values);

    /// <summary>How many deliveries ended, sent or left for the next session; tests wait on it.</summary>
    internal int DeliveriesEnded => Volatile.Read(ref deliveriesEnded);

    private int deliveriesEnded;

    private readonly ConcurrentDictionary<string, Task> deliveries = new(StringComparer.Ordinal);

    /// <summary>Uploads the files of <paramref name="result"/>, then sends it (RF-010). A transport failure leaves
    /// both in the outbox for the next session. A file the core refuses for good turns the result into a failure, so
    /// the attempt ends instead of being sent again forever: over the core's limits it fails as permanent (a retry
    /// writes the same file), any other refusal as internal.</summary>
    private Task DeliverAsync(StepResult result)
    {
        if (!delivering.TryAdd(result.ResultId, true))
        {
            return Task.CompletedTask;
        }

        var task = DeliverOnceAsync(result);
        deliveries[result.ResultId] = task;
        return task;
    }

    private async Task DeliverOnceAsync(StepResult result)
    {
        try
        {
            if (result.Files.Count > 0 && uploader is not null)
            {
                lock (sending)
                {
                    if (send is null)
                    {
                        return;
                    }
                }

                var folder = store.FilesOf(result.ResultId);
                try
                {
                    foreach (var file in result.Files)
                    {
                        var local = folder is null ? null : Path.Combine(folder, Steps.AttemptFileCollector.StagedName(file.Path));
                        if (local is null || !File.Exists(local))
                        {
                            result = Rewrite(result, FailureCategory.Internal, "the agent lost the files of the result");
                            break;
                        }

                        if (await uploader.UploadAsync(result.Attempt, file, local, CancellationToken.None).ConfigureAwait(false) == AckStatus.Stale)
                        {
                            // The core no longer gives the attempt to this agent: the result is refused as stale too.
                            break;
                        }
                    }
                }
                catch (Grpc.Core.RpcException e) when (e.StatusCode is Grpc.Core.StatusCode.ResourceExhausted or Grpc.Core.StatusCode.InvalidArgument
                    or Grpc.Core.StatusCode.PermissionDenied or Grpc.Core.StatusCode.Unimplemented)
                {
                    result = Rewrite(result, e.StatusCode == Grpc.Core.StatusCode.ResourceExhausted ? FailureCategory.Permanent : FailureCategory.Internal,
                        e.StatusCode == Grpc.Core.StatusCode.ResourceExhausted ? "a file of the result goes over the core's limits" : "the core refused a file of the result");
                }
                catch (Exception e) when (e is Grpc.Core.RpcException or IOException or OperationCanceledException or InvalidOperationException
                    or Credentials.CredentialException or HttpRequestException)
                {
                    // Not reachable now: the next session uploads again.
                    return;
                }
            }

            await TrySendAsync(new AgentMessage { Result = result }).ConfigureAwait(false);
        }
        finally
        {
            delivering.TryRemove(result.ResultId, out _);
            deliveries.TryRemove(result.ResultId, out _);
            Interlocked.Increment(ref deliveriesEnded);
        }
    }

    private StepResult Rewrite(StepResult result, FailureCategory category, string message)
    {
        if (result.Outcome == Outcome.Failed)
        {
            // A failure that could not deliver its evidence stays the failure the step reported, without the files.
            var plain = result.Clone();
            plain.Files.Clear();
            plain.ArtifactsJson = string.Empty;
            store.Keep(plain);
            return plain;
        }

        var failed = new StepResult
        {
            ResultId = result.ResultId,
            Attempt = result.Attempt,
            Outcome = Outcome.Failed,
            FailureCategory = category,
            Message = message,
            FinishedAtUnixMs = result.FinishedAtUnixMs,
            LastLogSeq = result.LastLogSeq,
        };
        store.Keep(failed);
        return failed;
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

        var succeeded = outcome.Outcome == Outcome.Succeeded;
        // A failure the step reported keeps the evidence it kept (CA-013.3, DEC-131); any other keeps no file.
        var evidence = !succeeded && outcome.Outcome == Outcome.Failed && outcome.Files.Count > 0
            && outcome.FailureCategory is FailureCategory.Transient or FailureCategory.Permanent;
        if (!succeeded && !evidence && outcome.FilesDirectory is { } unused && Directory.Exists(unused))
        {
            Directory.Delete(unused, recursive: true);
        }

        var result = new StepResult
        {
            ResultId = Guid.CreateVersion7(clock.GetUtcNow()).ToString(),
            Attempt = entry.Attempt,
            Outcome = outcome.Outcome,
            OutputsJson = outcome.OutputsJson,
            StateJson = succeeded ? outcome.StateJson : string.Empty,
            ArtifactsJson = succeeded || evidence ? outcome.ArtifactsJson : string.Empty,
            FailureCategory = outcome.Outcome == Outcome.Failed ? outcome.FailureCategory : FailureCategory.Unspecified,
            Message = outcome.Message,
            FinishedAtUnixMs = clock.GetUtcNow().ToUnixTimeMilliseconds(),
        };
        if (succeeded)
        {
            result.Files.AddRange(outcome.Files);
            result.SpilledOutputs.AddRange(outcome.SpilledOutputs);
        }
        else if (evidence)
        {
            result.Files.AddRange(outcome.Files);
        }

        store.Keep(result, succeeded || evidence ? outcome.FilesDirectory : null);
        running.TryRemove(entry.Attempt.AttemptId, out _);
        await DeliverAsync(result).ConfigureAwait(false);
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
