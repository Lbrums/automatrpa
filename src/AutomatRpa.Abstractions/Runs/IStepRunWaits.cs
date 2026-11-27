namespace AutomatRpa.Abstractions.Runs;

/// <summary>Why a ready step run still waits for an agent (RF-008, CA-008.4; <c>step_runs.pending_reason</c>).</summary>
public enum StepWaitReason
{
    /// <summary>Open agents of the environment offer every capability the step needs, but none has a free slot
    /// (or each of them is draining).</summary>
    WaitingSlot,

    /// <summary>No open agent of the environment offers every capability the step needs.</summary>
    MissingCapability,
}

/// <summary>Records why a ready step run waits for an agent, owned by the orchestration module, which owns the step
/// runs (RNF-020). The dispatcher calls it on each pass that cannot place the step; the dispatch of an attempt
/// clears the reason.</summary>
public interface IStepRunWaits
{
    /// <summary>Sets the wait reason of <paramref name="stepRunId"/> when it is still pending and its reason differs.</summary>
    /// <returns>True when the reason changed.</returns>
    bool RecordWait(string stepRunId, StepWaitReason reason);
}
