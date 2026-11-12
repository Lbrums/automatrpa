namespace AutomatRpa.Abstractions.Attempts;

/// <summary>What the core knows about a step type version that the agent sessions need, from the catalog
/// module.</summary>
public interface IStepTypeFacts
{
    /// <summary>Whether the step type version declares itself idempotent; absent means not (DEC-22).</summary>
    bool IsIdempotent(string stepTypeVersionId);

    /// <summary>The manifest of the step type version, as stored (<c>step_type_versions.manifest</c>, DEC-79), or
    /// null when the version is unknown. Versions are immutable, so the answer never changes.</summary>
    string? Manifest(string stepTypeVersionId);

    /// <summary>The id of the version <paramref name="version"/> of the step type <paramref name="name"/> in the
    /// environment, or null when the catalog does not hold it (ADR-005: a flow names its step types exactly).</summary>
    string? VersionId(string environmentId, string name, string version);

    /// <summary>The content hash of the step type version (<c>step_type_versions.content_hash</c>), which goes in
    /// every dispatch so the agent checks the files it runs (CA-024.4); empty when the version is unknown.</summary>
    string ContentHash(string stepTypeVersionId) => string.Empty;
}

/// <summary>The state history of agents (CA-023.2), kept by the orchestration module with the other entities.
/// It joins the shared transaction of the caller (<c>PlatformDatabase.BeginShared</c>), so the status change and
/// its history row commit together (Data model D2).</summary>
public interface IAgentStateHistory
{
    /// <summary>Records that <paramref name="agentId"/> went from <paramref name="previousStatus"/> to <paramref name="newStatus"/>.</summary>
    void Record(string agentId, string? previousStatus, string newStatus, string cause, long resourceVersion);
}

/// <summary>One log line of an attempt, already masked by the agent (CA-011.4).</summary>
/// <param name="Seq">Position in the attempt's log, from 1 and without gaps (ADR-009).</param>
/// <param name="At">When the line was written.</param>
/// <param name="Level">debug, info, warning or error.</param>
/// <param name="Source">step, stdout, stderr or agent.</param>
/// <param name="Message">Untrusted text (T-09).</param>
/// <param name="Truncated">Cut at the size limit.</param>
public sealed record AttemptLogLine(ulong Seq, DateTimeOffset At, string Level, string Source, string Message, bool Truncated);

/// <summary>Where attempt logs are stored (the run store, Data model section 8).</summary>
public interface IAttemptLogStore
{
    /// <summary>Stores the lines not stored yet, once each by position, and returns the highest position stored
    /// without gaps, which the core acknowledges to the agent (Q-AG.2).</summary>
    ulong Append(AttemptKey attempt, IReadOnlyList<AttemptLogLine> lines);
}
