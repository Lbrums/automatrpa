using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Scheduling.Schedules;

/// <summary>The run request of a schedule's fire, or why the schedule cannot fire now.</summary>
/// <param name="Request">The request: the flow's active version, the schedule's parameters as validated against
/// it (CA-010.1), the flow's default priority, <see cref="TriggerKind.Schedule"/> and the schedule's id.</param>
/// <param name="Problem">Why there is none: the flow has no active version, or the parameters no longer fit it.</param>
public sealed record ScheduledRunRequest(RunRequest? Request, string? Problem);

/// <summary>Builds the run request of a schedule's fire. The host gives it: the flows, their versions and the
/// validation of parameters belong to the orchestration module and the single flow validator (ADR-005).</summary>
public interface IScheduledRunRequests
{
    /// <summary>The request for a fire of <paramref name="schedule"/>, read in the caller's shared transaction when
    /// one is open.</summary>
    ScheduledRunRequest Resolve(ScheduleRecord schedule);
}

/// <summary>The limits of a <see cref="Scheduler"/>.</summary>
public sealed record SchedulerOptions
{
    /// <summary>A fire handled at most this late is on time: the loop runs every 250 ms, but a busy pass or a
    /// short pause of the process must not turn a fire into a missed one. Later than this, the fire was missed
    /// (the core was stopped) and the schedule's tolerance decides (DEC-29).</summary>
    public TimeSpan OnTimeGrace { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How many nominal times of one schedule one transaction records; a longer backlog (a frequent
    /// schedule after a long stop) continues in the next transactions.</summary>
    public int MaxFiresPerTransaction { get; init; } = 1000;

    /// <summary>How many schedules one pass handles.</summary>
    public int MaxSchedulesPerPass { get; init; } = 200;

    /// <summary>How long a schedule that cannot fire (no active version, parameters that no longer fit, a calendar
    /// that is not available) waits before the next try, unless its definition changes.</summary>
    public TimeSpan BlockedRetry { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>The scheduler of RF-007: one step of the core's maintenance loop. Each pass takes the active schedules
/// whose next fire has come (index <c>schedules_due</c>) and, for each, every nominal time from the stored next
/// fire up to now.</summary>
/// <remarks>
/// <list type="bullet">
/// <item>Exactly once (CA-007.3): each nominal time leaves one row in <c>schedule_fires</c>, unique by schedule and
/// time; the row, the run it creates and the move of <c>next_fire_at</c> and <c>last_fire_at</c> commit in one
/// transaction (the queue's, <see cref="IRunQueueStore.Enqueue(RunRequest, Action{string}, Action{IReadOnlyList{string}})"/>),
/// guarded by the schedule's version and next fire, so a restart, a change or a pause in between never
/// duplicates a fire.</item>
/// <item>The shown fire is the real one (CA-007.2): <c>next_fire_at</c> is computed once and the run is created
/// when the clock reaches it, with the rule's own next time after it.</item>
/// <item>Overlap (CA-007.4): the queue applies the flow's overlap policy; a fire the policy <c>drop</c> discards
/// is recorded as <c>dropped_overlap</c>.</item>
/// <item>Missed fires (DEC-29, CA-007.5): a nominal time handled later than
/// <see cref="SchedulerOptions.OnTimeGrace"/>, or followed by a later one that has also come, was missed (the core
/// was stopped). Every missed time leaves a row and at most one run is created, for the latest time: as
/// <c>run_created</c> when that time itself is on time, as <c>run_created_late</c> when its delay is within
/// <c>missed_fire_tolerance_ms</c>; every other time is <c>missed_ignored</c>.</item>
/// <item>Business days (RF-022): a time the policy <c>skip</c> drops is recorded as
/// <c>skipped_non_business_day</c> when the scheduler passes it.</item>
/// <item>A schedule that cannot fire (its flow has no active version, its parameters no longer fit, its rule,
/// zone or calendar cannot be read) creates nothing and records nothing: its next fire stays where it is, the
/// problem is logged once, and it is tried again after <see cref="SchedulerOptions.BlockedRetry"/> or when it is
/// changed. Once it can fire, the times it could not are handled as missed fires.</item>
/// </list>
/// The scheduler keeps no state that matters: after a restart its first pass continues from what was committed.
/// </remarks>
/// <param name="connection">The connection of the scheduler, shared with <paramref name="queue"/> so that a fire
/// and its run commit together; every use takes its gate.</param>
/// <param name="queue">The run queue on the same connection.</param>
/// <param name="requests">Builds the run request of a fire.</param>
/// <param name="clock">The clock.</param>
/// <param name="calendars">The calendars, or null when none is available: a schedule with a calendar then does
/// not fire, and is logged.</param>
/// <param name="log">Where problems are written, with the schedule's id.</param>
/// <param name="options">The limits.</param>
/// <param name="notifications">The notification outbox (RF-015), or null for none: a pass that records a
/// <c>missed_ignored</c> time queues one <c>schedule_missed</c> mail per recipient of the flow's rules, in the same
/// transaction as the fire records.</param>
public sealed class Scheduler(
    SqliteConnection connection, IRunQueueStore queue, IScheduledRunRequests requests, TimeProvider clock,
    AutomatRpa.Abstractions.Environments.IBusinessCalendars? calendars = null, Action<string>? log = null, SchedulerOptions? options = null,
    AutomatRpa.Abstractions.Notifications.INotificationOutbox? notifications = null)
{
    private readonly ScheduleStore store = new(connection, clock);
    private readonly ScheduleRules rules = new(calendars);
    private readonly SchedulerOptions limits = options ?? new SchedulerOptions();
    private readonly Dictionary<string, (long Version, DateTimeOffset RetryAt, string Problem)> blocked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> calendarVersions = new(StringComparer.Ordinal);

    /// <summary>One pass: handles the due schedules.</summary>
    /// <returns>The nominal times recorded in the pass.</returns>
    public int Pass()
    {
        var recorded = 0;
        var handled = 0;
        lock (PlatformDatabase.Gate(connection))
        {
            var now = clock.GetUtcNow();
            foreach (var (id, entry) in blocked.ToList())
            {
                if (entry.RetryAt <= now)
                {
                    blocked.Remove(id);
                }
            }

            Recalculate(now);
            while (handled < limits.MaxSchedulesPerPass)
            {
                var due = store.Due(now.ToUnixTimeMilliseconds(), blocked.Keys, Math.Min(50, limits.MaxSchedulesPerPass - handled));
                if (due.Count == 0)
                {
                    break;
                }

                foreach (var schedule in due)
                {
                    handled++;
                    recorded += Handle(schedule, now);
                }
            }
        }

        return recorded;
    }

    /// <summary>CA-022.4: when a calendar changed since the last pass (or the scheduler started), the upcoming next
    /// fires of its schedules are computed again from now, so a new holiday moves them at once. A time already due is
    /// left to <see cref="Handle"/>. The calendar version is remembered only after its schedules were all handled.</summary>
    private void Recalculate(DateTimeOffset now)
    {
        if (calendars is null)
        {
            return;
        }

        var nowMs = now.ToUnixTimeMilliseconds();
        foreach (var calendarId in store.CalendarsInUse())
        {
            if (calendars.ById(calendarId) is not { } calendar
                || (calendarVersions.TryGetValue(calendarId, out var known) && known == calendar.Version))
            {
                continue;
            }

            using (var transaction = PlatformDatabase.BeginShared(connection))
            {
                foreach (var schedule in store.Upcoming(calendarId, nowMs))
                {
                    if (rules.Calculate(schedule).Calculator is not { } calculator)
                    {
                        continue;
                    }

                    var next = calculator.Next(now)?.ToUnixTimeMilliseconds();
                    if (next != schedule.NextFireAt)
                    {
                        store.Advance(schedule.Id, schedule.Version, schedule.NextFireAt!.Value, next, null);
                    }
                }

                transaction.Commit();
            }

            calendarVersions[calendarId] = calendar.Version;
        }
    }

    private int Handle(ScheduleRecord schedule, DateTimeOffset now)
    {
        var calculation = rules.Calculate(schedule);
        if (calculation.Calculator is not { } calculator)
        {
            Block(schedule, now, calculation.Problem!);
            return 0;
        }

        var due = schedule.NextFireAt!.Value;
        var nowMs = now.ToUnixTimeMilliseconds();
        // The times handled since the next fire was computed: after the latest handled one, or after the change
        // that computed it (a creation, a change or a resume), whichever is later. A time before the stored next
        // fire is one the policy skip dropped.
        var from = Math.Max(schedule.LastFireAt ?? long.MinValue, schedule.UpdatedAt);
        var events = new List<Occurrence>();
        foreach (var occurrence in calculator.Occurrences(DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(from, due - 1))))
        {
            if (occurrence.At.ToUnixTimeMilliseconds() > nowMs || events.Count > limits.MaxFiresPerTransaction)
            {
                break;
            }

            events.Add(occurrence);
        }

        var more = events.Count > limits.MaxFiresPerTransaction;
        if (more)
        {
            events.RemoveAt(events.Count - 1);
        }

        // The first fire must be the stored next fire (CA-007.2). It is not when the calendar changed since it was
        // computed (a new holiday): the stored time is then not a fire anymore, and the rule's times decide.
        var fires = events.Where(e => !e.Skipped).Select(e => e.At.ToUnixTimeMilliseconds()).ToList();
        var decisive = more || fires.Count == 0 ? (long?)null : fires[^1];
        var last = events.Count > 0 ? events[^1].At.ToUnixTimeMilliseconds() : (long?)null;
        // The next fire after everything handled: after now, or after the batch when the backlog goes on.
        var next = calculator.Next(DateTimeOffset.FromUnixTimeMilliseconds(more ? last!.Value : nowMs))?.ToUnixTimeMilliseconds();

        string? outcome = null;
        if (decisive is { } at && !store.HasFire(schedule.Id, at))
        {
            var delay = nowMs - at;
            // The latest time decides by its own delay: on time, it runs as usual even if earlier times were missed.
            var late = delay > (long)limits.OnTimeGrace.TotalMilliseconds;
            outcome = !late ? ScheduleStore.Outcomes.RunCreated
                : delay <= schedule.MissedFireToleranceMs ? ScheduleStore.Outcomes.RunCreatedLate
                : ScheduleStore.Outcomes.MissedIgnored;
        }
        else
        {
            decisive = null;
        }

        void Record(string? decisiveOutcome, string? runId)
        {
            if (!store.Advance(schedule.Id, schedule.Version, due, next, last ?? schedule.LastFireAt))
            {
                throw new ScheduleChangedException();
            }

            var missed = false;
            foreach (var e in events)
            {
                var at = e.At.ToUnixTimeMilliseconds();
                if (at == decisive)
                {
                    store.RecordFire(schedule.Id, at, nowMs, decisiveOutcome!, runId, ignoreExisting: false);
                    missed |= decisiveOutcome == ScheduleStore.Outcomes.MissedIgnored;
                }
                else
                {
                    store.RecordFire(schedule.Id, at, nowMs, e.Skipped ? ScheduleStore.Outcomes.SkippedNonBusinessDay : ScheduleStore.Outcomes.MissedIgnored, null,
                        ignoreExisting: true);
                    missed |= !e.Skipped;
                }
            }

            // RF-015: one notice per pass that ignored missed times, committed with them.
            if (missed && notifications is not null && PlatformDatabase.CurrentTransaction(connection) is { } transaction)
            {
                notifications.Enqueue(transaction, new AutomatRpa.Abstractions.Notifications.NotificationRequest(
                    AutomatRpa.Abstractions.Notifications.NotificationEvent.ScheduleMissed, schedule.FlowId, null, schedule.Id));
            }
        }

        try
        {
            if (outcome is ScheduleStore.Outcomes.RunCreated or ScheduleStore.Outcomes.RunCreatedLate)
            {
                var resolved = requests.Resolve(schedule);
                if (resolved.Request is not { } request)
                {
                    Block(schedule, now, resolved.Problem ?? "the schedule cannot fire");
                    return 0;
                }

                queue.Enqueue(request with { Trigger = TriggerKind.Schedule, ScheduleId = schedule.Id },
                    runId => Record(outcome, runId),
                    _ => Record(ScheduleStore.Outcomes.DroppedOverlap, null));
            }
            else
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                Record(outcome, null);
                transaction.Commit();
            }
        }
        catch (ScheduleChangedException)
        {
            // Changed, paused or deleted since it was read: the next pass reads it again.
            return 0;
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            // A constraint refused the fire, for example its nominal time is already recorded (CA-007.3). Nothing
            // was committed.
            Block(schedule, now, "the fire could not be recorded: " + error.Message);
            return 0;
        }

        blocked.Remove(schedule.Id);
        return events.Count;
    }

    private void Block(ScheduleRecord schedule, DateTimeOffset now, string problem)
    {
        var known = blocked.TryGetValue(schedule.Id, out var entry) && entry.Version == schedule.Version && entry.Problem == problem;
        blocked[schedule.Id] = (schedule.Version, now + limits.BlockedRetry, problem);
        if (!known)
        {
            log?.Invoke($"schedule {schedule.Id} ({schedule.Name}) did not fire at {DateTimeOffset.FromUnixTimeMilliseconds(schedule.NextFireAt!.Value):O}: {problem}");
        }
    }

    private sealed class ScheduleChangedException : Exception;
}
