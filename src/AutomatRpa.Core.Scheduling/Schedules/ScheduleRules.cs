using AutomatRpa.Abstractions.Environments;

namespace AutomatRpa.Core.Scheduling.Schedules;

/// <summary>The calculator of a stored schedule, or why it cannot have one.</summary>
/// <param name="Calculator">The calculator, when the schedule's rule, zone and calendar are usable.</param>
/// <param name="Problem">Why not, in English, for the log and the API: an invalid rule, an unknown zone or a
/// calendar that is not available.</param>
public sealed record ScheduleCalculation(FireCalculator? Calculator, string? Problem);

/// <summary>Builds the <see cref="FireCalculator"/> of a schedule definition: its rule, its zone, its calendar,
/// read through the configuration module's contract (RF-022), and its policy (skip when none is set).</summary>
/// <param name="calendars">The calendars, or null when the host has none to give: a schedule with a calendar then
/// cannot be computed.</param>
public sealed class ScheduleRules(IBusinessCalendars? calendars)
{
    /// <summary>The policy names of <c>schedules.non_business_day_policy</c>.</summary>
    public static IReadOnlySet<string> Policies { get; } = new HashSet<string>(StringComparer.Ordinal) { "skip", "previous", "next" };

    /// <summary>The policy of a stored name: <c>skip</c> when none is set.</summary>
    public static NonBusinessDayPolicy Policy(string? name) => name switch
    {
        "previous" => NonBusinessDayPolicy.Previous,
        "next" => NonBusinessDayPolicy.Next,
        _ => NonBusinessDayPolicy.Skip,
    };

    /// <summary>The calculator of a definition, or why there is none.</summary>
    public ScheduleCalculation Calculate(string recurrenceJson, string timeZone, string? calendarId, string? policy)
    {
        if (Recurrence.Parse(recurrenceJson, out var problems) is not { } rule)
        {
            return new ScheduleCalculation(null, "the recurrence rule is invalid: " + string.Join("; ", problems.Select(p => $"{p.Path} {p.Message}".Trim())));
        }

        return Calculate(rule, timeZone, calendarId, policy);
    }

    /// <summary>The calculator of a parsed rule, or why there is none.</summary>
    public ScheduleCalculation Calculate(Recurrence rule, string timeZone, string? calendarId, string? policy)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!ScheduleTimeZones.IsKnown(timeZone))
        {
            return new ScheduleCalculation(null, $"the time zone '{timeZone}' is not in the IANA database");
        }

        BusinessCalendar? calendar = null;
        if (calendarId is not null)
        {
            calendar = calendars?.ById(calendarId);
            if (calendar is null)
            {
                return new ScheduleCalculation(null, $"the calendar {calendarId} is not available");
            }
        }
        else if (rule.NeedsCalendar)
        {
            return new ScheduleCalculation(null, "the rule needs a calendar");
        }

        return new ScheduleCalculation(new FireCalculator(rule, timeZone, calendar, Policy(policy)), null);
    }

    /// <summary>The calculator of a stored schedule, or why there is none.</summary>
    public ScheduleCalculation Calculate(ScheduleRecord schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return Calculate(schedule.RecurrenceJson, schedule.TimeZone, schedule.CalendarId, schedule.NonBusinessDayPolicy);
    }
}
