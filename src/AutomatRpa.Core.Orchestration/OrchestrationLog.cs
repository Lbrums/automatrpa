using Microsoft.Extensions.Logging;

namespace AutomatRpa.Core.Orchestration;

/// <summary>Structured log messages of the orchestration module (RNF-006). They live in one class on purpose: the
/// logging source generator writes the classes of an assembly in an order that changes from one compilation to the
/// next, so two classes would make the build not reproducible (RNF-012, provisional DEC-150).</summary>
internal static partial class OrchestrationLog
{
    [LoggerMessage(EventId = 2101, EventName = "AttemptOutputsRefused", Level = LogLevel.Warning,
        Message = "Attempt {AttemptId} of step run {StepRunId} failed: its outputs do not match step type version {StepTypeVersionId} ({Cause}): {Problems}")]
    public static partial void OutputsRefused(ILogger logger, string attemptId, string stepRunId, string stepTypeVersionId, string cause, string problems);

    [LoggerMessage(EventId = 2102, EventName = "RunStoreMissing", Level = LogLevel.Error,
        Message = "The run of step run {StepRunId} has no run store: the result data of attempt {AttemptId} was not kept (Data model, section 8.2)")]
    public static partial void RunStoreMissing(ILogger logger, string stepRunId, string attemptId);

    [LoggerMessage(EventId = 2103, EventName = "AttemptStateRefused", Level = LogLevel.Warning,
        Message = "Attempt {AttemptId} of step run {StepRunId} failed: its state write was refused ({Cause}, variable {Variable})")]
    public static partial void StateRefused(ILogger logger, string attemptId, string stepRunId, string cause, string variable);

    [LoggerMessage(EventId = 2104, EventName = "AttemptFilesRefused", Level = LogLevel.Warning,
        Message = "Attempt {AttemptId} of step run {StepRunId} failed: its files do not match its outputs ({Cause}): {Details}")]
    public static partial void FilesRefused(ILogger logger, string attemptId, string stepRunId, string cause, string details);

    [LoggerMessage(EventId = 2201, EventName = "StepInputUnresolved", Level = LogLevel.Warning,
        Message = "Run {RunId}: input {Input} of step {StepId} could not be resolved ({Problem}); the step fails as permanent")]
    public static partial void InputUnresolved(ILogger logger, string runId, string stepId, string input, string problem);

    [LoggerMessage(EventId = 2202, EventName = "StepFailedBeforeDispatch", Level = LogLevel.Warning,
        Message = "Run {RunId}: step {StepId} cannot be dispatched ({Cause}); it fails before any attempt")]
    public static partial void StepFailedBeforeDispatch(ILogger logger, string runId, string stepId, string cause);

    [LoggerMessage(EventId = 2203, EventName = "RunFailed", Level = LogLevel.Information,
        Message = "Run {RunId} failed ({Category}, {Code})")]
    public static partial void RunFailed(ILogger logger, string runId, string category, string code);

    [LoggerMessage(EventId = 2301, EventName = "StateTransitionRefused", Level = LogLevel.Error,
        Message = "Internal error: transition of {EntityKind} {EntityId} from {FromState} to {ToState} is not in the state machine (CA-023.1)")]
    public static partial void TransitionRefused(ILogger logger, Exception? exception, string entityKind, string entityId, string fromState, string toState);
}
