using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Protocol.Agent.V1;
using Google.Protobuf;
using DispatchMessage = AutomatRpa.Protocol.Agent.V1.Dispatch;

namespace AutomatRpa.Core.Scheduling.Dispatch;

/// <summary>Protocol values of a dispatch, set by the installation. Defaults from DEC-92.</summary>
public sealed record StepDispatchOptions
{
    /// <summary>A step that sends no heartbeat for this long ends as a timeout (CA-004.5). The SDK sends one every
    /// third of it.</summary>
    public TimeSpan StepHeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Time between a cancel request and the forced stop of the step (CA-004.4).</summary>
    public TimeSpan CancelGrace { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>Sends the steps the run engine offers to agents (Architecture v0, "Fluxo de execução de uma etapa";
/// RF-008, ADR-007). For each ready step it picks an open session of the run's environment that offers every
/// capability the step needs and has a free slot, the one with the fewest attempts running, and dispatches the
/// attempt there: the attempt is recorded before the message is sent (rule 6). A step with no agent able to take
/// it stays pending and is offered again on the next pass; <paramref name="waits"/> records why (CA-008.4):
/// <c>missing_capability</c> when no open agent of the environment offers the step's capabilities,
/// <c>waiting_slot</c> when some do but none of them can take it now.</summary>
/// <remarks>Credentials (RF-011): once an agent is chosen, the vault releases the credentials the step declares
/// and the flow binds, and they go into the dispatch, the only message that carries them (DEC-88). A refusal fails
/// the step before any attempt (CA-011.3); without a vault, a step that needs a credential fails as internal. The
/// released arrays are zeroed as soon as they are copied into the message. The message's own copy is an
/// immutable protobuf buffer that cannot be zeroed: it lives until the message is written to the agent's stream
/// and collected (ADR-012, decision 7, covers the vault's own buffers).</remarks>
/// <remarks>Cancellations (RF-002, DEC-58, RF-008): after moving a run, the steps the engine says must stop get one
/// cancel each through <paramref name="cancel"/>; a cancel that could not be sent (the agent is not connected) is
/// tried again on the next pass, and the lease rules end the attempt if the agent never comes back.</remarks>
public sealed class StepDispatcher(
    IRunEngine engine, AgentSessionHub hub, IStepTypeFacts stepTypes, Func<string, string, DispatchMessage, Task<bool>> send, StepDispatchOptions? options = null,
    ISecretDelivery? secrets = null, Func<string, string, Task<bool>>? cancel = null, IStepRunWaits? waits = null, IConfigValues? config = null, INetworkAllowlists? network = null)
{
    /// <summary>The configuration value of an environment that lists the folders the standard file steps may use
    /// (RF-014, CA-014.4): a JSON array of absolute paths.</summary>
    public const string AllowedPathsKey = "files_allowed_paths";

    private readonly StepDispatchOptions settings = options ?? new StepDispatchOptions();
    private readonly HashSet<string> cancelled = new(StringComparer.Ordinal);

    /// <summary>One pass: moves every running run forward and dispatches what can go now.</summary>
    /// <returns>The step runs dispatched in this pass.</returns>
    public async Task<IReadOnlyList<string>> DispatchReadyAsync()
    {
        var sent = new List<string>();
        // One snapshot: an agent that connects during the pass waits for the next one.
        var open = hub.OpenSessions();
        var running = open.ToDictionary(s => s.Session.AgentId, s => s.Running, StringComparer.Ordinal);
        var sessions = open.Select(s => s.Session).ToList();
        var stopping = new HashSet<string>(StringComparer.Ordinal);
        foreach (var runId in engine.RunningRuns())
        {
            var ready = engine.Advance(runId);
            foreach (var stop in engine.Cancellations(runId))
            {
                stopping.Add(stop.StepRunId);
                if (cancel is not null && !cancelled.Contains(stop.StepRunId) && await cancel(stop.StepRunId, stop.Reason).ConfigureAwait(false))
                {
                    cancelled.Add(stop.StepRunId);
                }
            }

            foreach (var step in ready)
            {
                var agent = sessions
                    .Where(s => s.IsOpen && !s.Draining && !s.DiskFull && s.EnvironmentId == step.EnvironmentId && running[s.AgentId] < s.Slots &&
                        step.Capabilities.All(c => s.Capabilities.Contains(c, StringComparer.Ordinal)))
                    .OrderBy(s => running[s.AgentId])
                    .ThenBy(s => s.AgentId, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (agent is null)
                {
                    waits?.RecordWait(step.StepRunId, sessions.Any(s => s.IsOpen && s.EnvironmentId == step.EnvironmentId &&
                        step.Capabilities.All(c => s.Capabilities.Contains(c, StringComparer.Ordinal)))
                        ? StepWaitReason.WaitingSlot : StepWaitReason.MissingCapability);
                    continue;
                }

                var message = Message(step);
                if (!AddCredentials(step, message))
                {
                    continue;
                }

                if (await send(agent.AgentId, step.StepRunId, message).ConfigureAwait(false))
                {
                    running[agent.AgentId]++;
                    sent.Add(step.StepRunId);
                }
            }
        }

        // A step that no longer has to stop (it ended) leaves the set of cancels already sent.
        cancelled.IntersectWith(stopping);
        return sent;
    }

    /// <summary>Puts the step's credentials into <paramref name="message"/>.</summary>
    /// <returns>False when the step failed because a credential was refused.</returns>
    private bool AddCredentials(ReadyStep step, DispatchMessage message)
    {
        if (step.Credentials is not { Count: > 0 } credentials)
        {
            return true;
        }

        if (secrets is null)
        {
            engine.FailBeforeDispatch(step.RunId, step.StepRunId, "internal", "vault_unavailable",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["credential"] = credentials[0].Name });
            return false;
        }

        var delivery = secrets.Deliver(new SecretDeliveryRequest(step.RunId, step.StepRunId, step.StepId, step.EnvironmentId, step.FlowId, credentials));
        try
        {
            if (delivery.Refusal is { } refusal)
            {
                engine.FailBeforeDispatch(step.RunId, step.StepRunId, refusal.Category, refusal.Code,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["credential"] = refusal.Credential });
                return false;
            }

            foreach (var credential in delivery.Credentials)
            {
                message.Credentials.Add(new Credential { Name = credential.Name, Kind = credential.Kind, ValueJson = ByteString.CopyFrom(credential.Value) });
            }

            return true;
        }
        finally
        {
            delivery.Wipe();
        }
    }

    /// <summary>The allowed folders of an environment; a value that is not an array of absolute paths gives none,
    /// so a mistake narrows what the steps may touch, never widens it.</summary>
    private IEnumerable<string> AllowedPaths(string environmentId)
    {
        if (config?.Values(environmentId).GetValueOrDefault(AllowedPathsKey) is not { } json)
        {
            return [];
        }

        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonArray paths
                && paths.All(p => p is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var text) && Path.IsPathFullyQualified(text))
                ? [.. paths.Select(p => (string)p!).Take(64)]
                : [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private DispatchMessage Message(ReadyStep step)
    {
        var message = new DispatchMessage
        {
            StepType = new StepTypeRef { Name = step.StepType, Version = step.StepVersion, ContentHash = stepTypes.ContentHash(step.StepTypeVersionId) },
            ContractVersion = step.ContractVersion,
            InputsJson = step.InputsJson,
            Idempotent = stepTypes.IsIdempotent(step.StepTypeVersionId),
            TimeoutMs = step.TimeoutMs,
            HeartbeatTimeoutMs = (uint)settings.StepHeartbeatTimeout.TotalMilliseconds,
            CancelGraceMs = (uint)settings.CancelGrace.TotalMilliseconds,
        };
        message.RequiredCapabilities.AddRange(step.Capabilities);
        message.AllowedPaths.AddRange(AllowedPaths(step.EnvironmentId));
        if (network is not null)
        {
            message.NetworkAllowlist = NetworkAllowlistMessage.Of(network.Allowed(step.EnvironmentId));
        }

        return message;
    }
}

/// <summary>The core's scheduling loop (M1): each pass takes runs out of the queue under the global limit
/// (RF-008), moves running runs forward and dispatches their ready steps, and marks silent agents lost (rule 2).
/// The loop holds no state: after a restart of the core its first pass continues every run from what was
/// committed (RF-009), and agents that come back reconcile their attempts on Hello (rule 8).</summary>
/// <remarks>A pass that fails is reported to <paramref name="failed"/> and the loop goes on: the next pass starts
/// again from the committed state.</remarks>
/// <remarks><paramref name="maintain"/> runs first in each pass: the work of the orchestration module that no
/// agent message starts, such as queueing the retries of whole runs whose delay has passed (RF-003).</remarks>
public sealed class SchedulingLoop(RunDispatcher runs, StepDispatcher steps, Func<Task> checkLost, Action<Exception>? failed = null, Action? maintain = null)
{
    /// <summary>One pass of the loop.</summary>
    public async Task PassAsync()
    {
        maintain?.Invoke();
        runs.DispatchAvailable();
        await steps.DispatchReadyAsync().ConfigureAwait(false);
        await checkLost().ConfigureAwait(false);
    }

    /// <summary>Runs passes every <paramref name="interval"/> until <paramref name="cancellation"/> fires.</summary>
    public async Task RunAsync(TimeSpan interval, CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await PassAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                failed?.Invoke(error);
            }
        }
        while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false));
    }
}
