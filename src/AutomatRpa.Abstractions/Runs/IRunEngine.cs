using AutomatRpa.Abstractions.Secrets;

namespace AutomatRpa.Abstractions.Runs;

/// <summary>A step whose attempt can be dispatched now: its inputs are resolved and kept in the run store.</summary>
/// <param name="RunId">The run.</param>
/// <param name="EnvironmentId">The run's environment: only its agents may take the step (DEC-12).</param>
/// <param name="StepRunId">The step run.</param>
/// <param name="StepType">The step type's name.</param>
/// <param name="StepVersion">Its exact version.</param>
/// <param name="StepTypeVersionId">The catalog id of that version.</param>
/// <param name="InputsJson">The resolved inputs, one JSON object in the value encoding (DEC-89); never a secret.</param>
/// <param name="TimeoutMs">The attempt's time limit (RF-003).</param>
/// <param name="Capabilities">What the agent must offer (RF-008, the manifest's capabilities).</param>
/// <param name="ContractVersion">The step contract version the manifest declares (ADR-007 Part 2).</param>
/// <param name="FlowId">The run's flow, which the vault checks against each secret's authorized flows (CA-011.3).</param>
/// <param name="StepId">The step's id in the flow.</param>
/// <param name="Credentials">The credentials the manifest declares and the flow binds, by vault name; never a
/// value (RF-011, CA-004.7). Null or empty when the step needs none.</param>
public sealed record ReadyStep(
    string RunId, string EnvironmentId, string StepRunId, string StepType, string StepVersion, string StepTypeVersionId, string InputsJson, uint TimeoutMs,
    IReadOnlyList<string> Capabilities, string ContractVersion, string FlowId = "", string StepId = "", IReadOnlyList<CredentialRequest>? Credentials = null);

/// <summary>A running step whose attempt must stop.</summary>
/// <param name="RunId">The run.</param>
/// <param name="StepRunId">The step run whose live attempt is cancelled.</param>
/// <param name="Reason">Why: <c>cancel_requested</c>, <c>run_timeout</c>, <c>sibling_failed</c> or <c>subflow_timeout</c>.</param>
public sealed record StepCancellation(string RunId, string StepRunId, string Reason);

/// <summary>Drives a running run through its flow (RF-002, RF-023), owned by the orchestration module. Every call
/// works from the persisted state only, so it is safe to call again at any time, after any crash (AP-05,
/// RF-009): it moves the run forward as far as the recorded results allow and says which steps can be
/// dispatched.</summary>
public interface IRunEngine
{
    /// <summary>Moves <paramref name="runId"/> forward: creates its step runs on the first call, resolves the
    /// inputs of the next step, and ends the run when its last step ended or a step failed.</summary>
    /// <returns>The steps that can be dispatched now; empty while a step runs or when the run has ended.</returns>
    IReadOnlyList<ReadyStep> Advance(string runId);

    /// <summary>The runs in state running, the ones <see cref="Advance"/> may still move.</summary>
    IReadOnlyList<string> RunningRuns();

    /// <summary>The running steps of <paramref name="runId"/> whose attempts must stop, as found by the last
    /// <see cref="Advance"/> of that run: the run was cancelled or reached its time limit, or a sibling branch
    /// failed (RF-002, DEC-58, RF-008). The dispatcher sends each a cancel; the attempt's result then moves the step.</summary>
    IReadOnlyList<StepCancellation> Cancellations(string runId);

    /// <summary>Fails a ready step before any attempt, when its dispatch cannot be prepared (a secret refused,
    /// CA-011.3): the step fails with <paramref name="category"/> and the run ends as failed, as for an input
    /// that cannot be resolved.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepRunId">The step run, still pending.</param>
    /// <param name="category">RF-003 category: <c>permanent</c> or <c>internal</c>.</param>
    /// <param name="cause">A stable code, recorded as the cause in the state history and in the run's result.</param>
    /// <param name="details">Non-secret details for the run's result.</param>
    /// <returns>False when the run no longer runs or the step is no longer pending: nothing changed.</returns>
    bool FailBeforeDispatch(string runId, string stepRunId, string category, string cause, IReadOnlyDictionary<string, string> details);
}
