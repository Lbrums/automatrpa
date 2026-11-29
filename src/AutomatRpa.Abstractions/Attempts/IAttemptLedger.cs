namespace AutomatRpa.Abstractions.Attempts;

/// <summary>An attempt as the protocol names it: its id and its ownership token (ADR-007 rule 6, AP-05).</summary>
/// <param name="AttemptId">The attempt (UUIDv7).</param>
/// <param name="DispatchSeq">Unique, increasing across the installation; allocated when the dispatch is recorded.</param>
public readonly record struct AttemptKey(string AttemptId, ulong DispatchSeq);

/// <summary>An attempt recorded for an agent, with what the dispatch message needs.</summary>
/// <param name="Key">The attempt.</param>
/// <param name="RunId">Its run.</param>
/// <param name="StepRunId">Its step run.</param>
/// <param name="Number">1 for the first try of the step run.</param>
public sealed record DispatchedAttempt(AttemptKey Key, string RunId, string StepRunId, int Number);

/// <summary>Where an attempt belongs, for its audit records (DEC-143).</summary>
/// <param name="RunId">Its run.</param>
/// <param name="StepRunId">Its step run.</param>
/// <param name="EnvironmentId">The run's environment.</param>
/// <param name="StepNodeId">The step's id in the flow.</param>
public sealed record AttemptOrigin(string RunId, string StepRunId, string EnvironmentId, string StepNodeId);

/// <summary>How an attempt ended, as the agent reports it.</summary>
public enum AttemptOutcome
{
    /// <summary>The step returned its outputs.</summary>
    Succeeded,

    /// <summary>The step failed; the category says how (RF-003).</summary>
    Failed,

    /// <summary>The step stopped after a cancel request.</summary>
    Cancelled,
}

/// <summary>The final result of an attempt (ADR-007 rule 7).</summary>
/// <param name="ResultId">Stable id from the agent's outbox: the same result sent again has the same id.</param>
/// <param name="Attempt">The attempt.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="FailureCategory">RF-003 category when <see cref="Outcome"/> is failed: transient, timeout,
/// permanent, interrupted or internal.</param>
/// <param name="FinishedAt">When the step finished, as the agent reports it.</param>
/// <param name="OutputsJson">The outputs of a successful step, one JSON object in the value encoding (DEC-89);
/// the core checks them against the manifest (CA-004.6). Empty when there are none.</param>
/// <param name="Message">The error message of a failed step, masked by the agent (CA-003.6). Untrusted text.</param>
/// <param name="DetailsJson">The error details of a failed step, a JSON object; empty when absent.</param>
/// <param name="StateJson">The persistent state writes of a successful step (RF-028), a JSON object; the core
/// applies them with the result, all or none. Empty when there are none.</param>
/// <param name="Files">The files the agent uploaded for this result (RF-010): every path its table and artifact
/// outputs and its kept artifacts name. Null or empty when none.</param>
/// <param name="ArtifactsJson">The files the step kept besides its outputs, a JSON array of artifact values; empty
/// when none.</param>
/// <param name="SpilledOutputs">Outputs the agent moved to a file because they went over the inline limit (Q-AG.1,
/// CA-010.3); their value is an artifact value.</param>
public sealed record AttemptResult(
    string ResultId, AttemptKey Attempt, AttemptOutcome Outcome, string? FailureCategory, DateTimeOffset FinishedAt, string OutputsJson = "",
    string Message = "", string DetailsJson = "", string StateJson = "", IReadOnlyList<AttemptFileEntry>? Files = null, string ArtifactsJson = "",
    IReadOnlyList<string>? SpilledOutputs = null);

/// <summary>One file an attempt uploaded: its path in the attempt directory, its size and its SHA-256 (lowercase
/// hexadecimal).</summary>
public sealed record AttemptFileEntry(string Path, long SizeBytes, string Sha256);

/// <summary>The answer to a result (ADR-007 rule 7).</summary>
public enum ResultStatus
{
    /// <summary>Recorded now.</summary>
    Accepted,

    /// <summary>Already recorded under the same result id: nothing changed (CA-009.5).</summary>
    Duplicate,

    /// <summary>Not the current attempt of its step on this agent: refused and recorded as such (rule 6, DEC-59, CA-009.4).</summary>
    Stale,
}

/// <summary>The attempts of the orchestration module as the agent sessions see them (ADR-007 Part 1). Every
/// change is persisted, with its state history, before the method returns (AP-05). The session module never
/// reads the attempts table itself (RNF-020).</summary>
public interface IAttemptLedger
{
    /// <summary>Records a new attempt of a pending step run for <paramref name="agentId"/> (step run: pending →
    /// running; attempt: dispatched), with the next ownership token.</summary>
    DispatchedAttempt Dispatch(string stepRunId, string agentId);

    /// <summary>The attempts the core considers live on <paramref name="agentId"/> (dispatched or running).</summary>
    IReadOnlyList<AttemptKey> Live(string agentId);

    /// <summary>The live (dispatched or running) attempt of a step run and its agent, or null when it has none.</summary>
    (string AgentId, AttemptKey Attempt)? LiveOf(string stepRunId);

    /// <summary>The process of the attempt started (dispatched → running). False when the attempt is not
    /// the current one on this agent.</summary>
    bool Started(string agentId, AttemptKey attempt);

    /// <summary>Records the result when the attempt is the current one on this agent; otherwise refuses it as
    /// stale and records the refusal.</summary>
    ResultStatus Complete(string agentId, AttemptResult result);

    /// <summary>The agent did not start the dispatch (rule 9): the attempt is refused and the step returns to
    /// pending without consuming a try. False when the attempt is not the current one on this agent or no longer
    /// waits for its start.</summary>
    /// <param name="agentId">The agent the attempt was dispatched to.</param>
    /// <param name="attempt">The attempt.</param>
    /// <param name="cause">The cause recorded in the state history: <c>dispatch_refused</c> when the agent
    /// refused it, <c>agent_disk_quota</c> when it refused for its disk quota (DEC-147), <c>agent_draining</c> while it drains for an update (DEC-149), <c>dispatch_undelivered</c> when the
    /// dispatch never reached the agent.</param>
    bool Refused(string agentId, AttemptKey attempt, string cause = "dispatch_refused");

    /// <summary>Ends a live attempt the agent can no longer finish (agent lost, or the attempt is unknown to
    /// it): the attempt fails as interrupted (RF-003). An idempotent step is repeated; another fails with the
    /// category interrupted (CA-009.3).</summary>
    void Interrupt(string agentId, AttemptKey attempt);

    /// <summary>The run, step run and environment of an attempt dispatched to <paramref name="agentId"/>, live or
    /// ended, or null when no such attempt was dispatched to it (DEC-143).</summary>
    AttemptOrigin? Origin(string agentId, AttemptKey attempt);
}
