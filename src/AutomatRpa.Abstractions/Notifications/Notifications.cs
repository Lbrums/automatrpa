using System.Data.Common;

namespace AutomatRpa.Abstractions.Notifications;

/// <summary>What a notification rule of a flow reacts to (RF-015, DEC-43; Data model <c>notification_rules.event</c>).</summary>
public enum NotificationEvent
{
    /// <summary>A run of the flow ended <c>failed</c>.</summary>
    RunFailed,

    /// <summary>A run of the flow ended <c>expired</c> (its maximum queue wait passed, CA-008.6).</summary>
    RunExpired,

    /// <summary>A fire of a schedule of the flow was missed (RF-007).</summary>
    ScheduleMissed,
}

/// <summary>The stored codes of <see cref="NotificationEvent"/>.</summary>
public static class NotificationEvents
{
    /// <summary>Every event, in the order of the data model.</summary>
    public static IReadOnlyList<NotificationEvent> All { get; } = [NotificationEvent.RunFailed, NotificationEvent.RunExpired, NotificationEvent.ScheduleMissed];

    /// <summary>The code of <paramref name="value"/>: <c>run_failed</c>, <c>run_expired</c> or <c>schedule_missed</c>.</summary>
    public static string Code(NotificationEvent value) => value switch
    {
        NotificationEvent.RunFailed => "run_failed",
        NotificationEvent.RunExpired => "run_expired",
        NotificationEvent.ScheduleMissed => "schedule_missed",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    /// <summary>The event of <paramref name="code"/>, or null when it is not one.</summary>
    public static NotificationEvent? Parse(string? code) => code switch
    {
        "run_failed" => NotificationEvent.RunFailed,
        "run_expired" => NotificationEvent.RunExpired,
        "schedule_missed" => NotificationEvent.ScheduleMissed,
        _ => null,
    };
}

/// <summary>Something that happened to a flow and may have to be mailed (DEC-43).</summary>
/// <param name="Event">What happened.</param>
/// <param name="FlowId">The flow, whose rules say who is told.</param>
/// <param name="RunId">The run that failed or expired; null for a missed schedule fire.</param>
/// <param name="ScheduleId">The schedule whose fire was missed; null otherwise.</param>
public sealed record NotificationRequest(NotificationEvent Event, string FlowId, string? RunId, string? ScheduleId);

/// <summary>The durable outbox of notification mails, owned by the queue and schedule module (Data model
/// <c>notification_outbox</c>; RF-015, DEC-43). A caller enqueues inside the transaction that records what happened
/// (a run's final state, a missed schedule fire), so a crash never loses a notice and a rollback never sends one.
/// The mail is composed only when it is sent, from the flow and the run, never with output data, parameter values
/// or secrets (CA-015.5, RNF-016).</summary>
public interface INotificationOutbox
{
    /// <summary>Queues one mail for each recipient of the flow's rules for the event, in
    /// <paramref name="transaction"/>, a transaction of the platform database.</summary>
    /// <returns>How many mails were queued; 0 when the flow has no rule for the event or no recipient has an address.</returns>
    int Enqueue(DbTransaction transaction, NotificationRequest request);
}

/// <summary>The mail addresses of users, owned by the identity module (Data model <c>users.email</c>), for the
/// notification outbox (RNF-020: no module reads another module's tables).</summary>
public interface IMailRecipients
{
    /// <summary>The addresses of the active users of <paramref name="userIds"/> that have one, read in
    /// <paramref name="transaction"/>, without duplicates.</summary>
    IReadOnlyList<string> Addresses(DbTransaction transaction, IReadOnlyCollection<string> userIds);
}

/// <summary>What a notification mail says about a run: never its outputs, parameters or secrets (CA-015.5).</summary>
/// <param name="RunId">The run.</param>
/// <param name="FlowId">Its flow.</param>
/// <param name="FlowKey">The flow's key, its name in the interface.</param>
/// <param name="EnvironmentId">The run's environment.</param>
/// <param name="State">The run's state.</param>
/// <param name="FailedStep">The id, in the flow, of the first step that failed; null when none did (an expired run).</param>
/// <param name="FailureCategory">The failure category of RF-003, or null.</param>
/// <param name="RequestedAt">When it was triggered, Unix milliseconds in UTC.</param>
/// <param name="FinishedAt">When it ended, Unix milliseconds in UTC, or null.</param>
public sealed record RunNotice(
    string RunId, string FlowId, string FlowKey, string EnvironmentId, string State, string? FailedStep, string? FailureCategory, long RequestedAt,
    long? FinishedAt);

/// <summary>A flow as a notification mail names it.</summary>
/// <param name="FlowId">The flow.</param>
/// <param name="FlowKey">Its key.</param>
/// <param name="EnvironmentId">Its environment.</param>
public sealed record FlowNotice(string FlowId, string FlowKey, string EnvironmentId);

/// <summary>Reads what a notification mail says about a run or a flow, owned by the orchestration module, which owns
/// runs and flows (RNF-020).</summary>
public interface IRunNotices
{
    /// <summary>The run, or null when it no longer exists.</summary>
    RunNotice? Run(string runId);

    /// <summary>The flow, or null when it no longer exists.</summary>
    FlowNotice? Flow(string flowId);
}
