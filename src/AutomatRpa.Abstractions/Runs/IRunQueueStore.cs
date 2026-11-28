namespace AutomatRpa.Abstractions.Runs;

/// <summary>Priority of a run: strict, with no aging (RF-008, DEC-24).</summary>
public enum RunPriority
{
    /// <summary>Leaves the queue before every normal and low run.</summary>
    High,

    /// <summary>The default.</summary>
    Normal,

    /// <summary>Leaves the queue only when no high or normal run waits.</summary>
    Low,
}

/// <summary>What starts a run (<c>runs.trigger_kind</c>).</summary>
public enum TriggerKind
{
    /// <summary>A person, from the web UI.</summary>
    Manual,

    /// <summary>A schedule (RF-007).</summary>
    Schedule,

    /// <summary>The public API (RF-017).</summary>
    Api,

    /// <summary>A subflow step of another run.</summary>
    Subflow,

    /// <summary>A retry of a whole run (RF-003).</summary>
    RetryRun,

    /// <summary>The IDE (RF-025).</summary>
    Ide,
}

/// <summary>A request to run a flow version.</summary>
/// <param name="EnvironmentId">The environment of the flow.</param>
/// <param name="FlowId">The flow.</param>
/// <param name="FlowVersionId">The version that runs.</param>
/// <param name="Priority">Its priority in the queue.</param>
/// <param name="Trigger">What started it.</param>
/// <param name="TriggeredBy">Label of the principal or schedule, kept as a snapshot.</param>
/// <param name="ParametersHash">Hash of the parameters; the values live in the run store.</param>
/// <param name="Parameters">The parameters as validated at the trigger, written to the run store before the run
/// is committed (CA-010.1, Data model D3). Null means none.</param>
/// <param name="TriggeredByUserId">The person who triggered the run, when a person did
/// (<c>runs.triggered_by_user_id</c>): a Developer controls only the runs they triggered (Q-AP.3).</param>
/// <param name="ScheduleId">The schedule that fired the run (<c>runs.schedule_id</c>, RF-007), for a run of
/// <see cref="TriggerKind.Schedule"/>.</param>
/// <param name="Isolated">One step of the version to run alone, with its inputs (RF-025, CA-025.4), instead of the
/// whole flow; only in the development environment.</param>
public sealed record RunRequest(
    string EnvironmentId, string FlowId, string FlowVersionId, RunPriority Priority, TriggerKind Trigger, string TriggeredBy, string ParametersHash,
    IReadOnlyList<RunParameterValue>? Parameters = null, string? TriggeredByUserId = null, string? ScheduleId = null, IsolatedStep? Isolated = null);

/// <summary>A step of a flow version run alone (RF-025, CA-025.4).</summary>
/// <param name="NodeId">The step's id in the flow.</param>
/// <param name="InputsJson">Its inputs, one JSON object in the value encoding (DEC-89), given or captured from an
/// earlier step run; never a secret.</param>
public sealed record IsolatedStep(string NodeId, string InputsJson);

/// <summary>A run parameter: its name, its declared type and its value in the value encoding (DEC-89).</summary>
public sealed record RunParameterValue(string Name, string Type, string ValueJson);

/// <summary>A run that left the queue.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Priority">Its priority.</param>
/// <param name="QueueSeq">Its arrival order, unique in the installation.</param>
public sealed record DispatchedRun(string RunId, RunPriority Priority, long QueueSeq);

/// <summary>A request the overlap policy <c>drop</c> of its flow discarded (RF-008, CA-008.5): the flow already had
/// a run queued or running, and no run was created.</summary>
public sealed class RunDroppedException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public RunDroppedException(string flowId, IReadOnlyList<string> activeRunIds)
        : base($"the flow {flowId} already has a run queued or running and its overlap policy is drop: the request was discarded")
    {
        FlowId = flowId;
        ActiveRunIds = activeRunIds;
    }

    /// <summary>The flow.</summary>
    public string FlowId { get; }

    /// <summary>The runs of the flow, queued or running, that caused the drop.</summary>
    public IReadOnlyList<string> ActiveRunIds { get; }
}

/// <summary>The persistent run queue (RF-008), exposed by the orchestration module, which owns the runs. The
/// queue is the set of queued runs: there is no queue table (Data model, section 6.5).</summary>
public interface IRunQueueStore
{
    /// <summary>Records a new queued run and its arrival order, and commits before returning (AP-05). The run's
    /// deadline in the queue comes from the flow's maximum wait (CA-008.6).</summary>
    /// <returns>The run id.</returns>
    /// <exception cref="RunDroppedException">The flow's overlap policy is <c>drop</c> and it already has a run
    /// queued or running (CA-008.5): nothing was created, and the caller records the drop (the API in the audit
    /// trail, a schedule in its fire record).</exception>
    string Enqueue(RunRequest request);

    /// <summary>Records a new queued run as <see cref="Enqueue(RunRequest)"/>, with the caller's own writes in the same
    /// transaction (<c>PlatformDatabase.BeginShared</c>): <paramref name="created"/> is called with the new run's
    /// id before the commit, and <paramref name="dropped"/> with the active runs when the overlap policy
    /// <c>drop</c> discards the request (CA-008.5). A callback that throws rolls everything back. A schedule
    /// records its fire this way, so that the fire and its run commit together (RF-007, CA-007.4).</summary>
    /// <returns>The run id, or null when the request was dropped.</returns>
    string? Enqueue(RunRequest request, Action<string> created, Action<IReadOnlyList<string>> dropped);

    /// <summary>In one transaction: if fewer than <paramref name="globalLimit"/> runs of the installation are
    /// running, moves the next queued run (priority, then arrival) whose flow is under its own limit to running
    /// (CA-008.1, CA-008.2). A run past its queue deadline never starts.</summary>
    /// <returns>The run that left the queue, or null when the limit is reached or nothing eligible waits.</returns>
    DispatchedRun? StartNext(int globalLimit);

    /// <summary>Ends every queued run past its queue deadline as <c>expired</c> (CA-008.6), each with its result in
    /// the run store and its transition in the state history.</summary>
    /// <returns>The runs that expired, in queue order.</returns>
    IReadOnlyList<string> ExpireOverdue();
}
