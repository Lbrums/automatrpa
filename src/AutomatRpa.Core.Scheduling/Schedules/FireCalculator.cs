using AutomatRpa.Abstractions.Environments;
using NodaTime;

namespace AutomatRpa.Core.Scheduling.Schedules;

/// <summary>A nominal time of a schedule: a fire, or a fire that its non-business-day policy skips (it is
/// recorded as <c>skipped_non_business_day</c>, RF-022).</summary>
/// <param name="At">The instant, with the offset of the schedule's zone at that instant.</param>
/// <param name="Skipped">True when the policy <c>skip</c> drops it.</param>
public sealed record Occurrence(DateTimeOffset At, bool Skipped);

/// <summary>The pure next-occurrence calculator of the schedules (RF-007, RF-022, RNF-007): given a rule, a named
/// zone, an optional calendar and an instant, the nominal times after it, in UTC instants. It reads no clock.</summary>
/// <remarks>
/// <para>Times are local wall-clock times of the zone, from the IANA database embedded in NodaTime (the same rules
/// on every server). A local time that does not exist, in the gap of a change to summer time, fires at the first
/// valid instant after it, the end of the gap; a local time that happens twice, when the clocks go back, fires
/// once, at its first instant (CA-007.3). Two local times that land on the same instant are one fire.</para>
/// <para>With a calendar, a rule restricted to business days (<see cref="Recurrence.BusinessDaysOnly"/>) and the
/// N-th business day rule never land on other days. For the other rules the <see cref="NonBusinessDayPolicy"/>
/// applies to a nominal date that is not a business day: <c>skip</c> yields it as a skipped occurrence,
/// <c>previous</c> and <c>next</c> move its times to the business day before or after, and a move that lands on
/// a time the rule already has there is one fire.</para>
/// <para>Bounded: the search ends after <see cref="SearchDays"/> days without an occurrence, and a policy looks at
/// most <see cref="PolicyReachDays"/> days away for the day it moves from.</para>
/// </remarks>
public sealed class FireCalculator
{
    /// <summary>How far the search for the next occurrence goes: ten years, as the calendars (a rule on 29
    /// February fires at least every eight years).</summary>
    public const int SearchDays = 3660;

    /// <summary>How many days before or after a business day a policy looks for the non-business days it moves
    /// from.</summary>
    public const int PolicyReachDays = 366;

    private readonly Recurrence rule;
    private readonly DateTimeZone zone;
    private readonly BusinessCalendar? calendar;
    private readonly NonBusinessDayPolicy policy;

    /// <summary>Creates the calculator.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="timeZone">The IANA name of the zone (<see cref="ScheduleTimeZones"/>).</param>
    /// <param name="calendar">The schedule's calendar, or null.</param>
    /// <param name="policy">The non-business-day policy; used only with a calendar.</param>
    /// <exception cref="ArgumentException">The zone is unknown, or the rule needs a calendar and none is given.</exception>
    public FireCalculator(Recurrence rule, string timeZone, BusinessCalendar? calendar = null, NonBusinessDayPolicy policy = NonBusinessDayPolicy.Skip)
    {
        ArgumentNullException.ThrowIfNull(rule);
        this.rule = rule;
        zone = ScheduleTimeZones.Find(timeZone) ?? throw new ArgumentException($"unknown time zone '{timeZone}'", nameof(timeZone));
        if (rule.NeedsCalendar && calendar is null)
        {
            throw new ArgumentException("the rule needs a calendar", nameof(calendar));
        }

        this.calendar = calendar;
        this.policy = policy;
    }

    /// <summary>The next fire strictly after <paramref name="after"/>, skipped occurrences left out; null when the
    /// rule has none within the search.</summary>
    public DateTimeOffset? Next(DateTimeOffset after) => Occurrences(after).FirstOrDefault(o => !o.Skipped)?.At;

    /// <summary>The next <paramref name="count"/> fires after <paramref name="after"/>, skipped occurrences left out.</summary>
    public IReadOnlyList<DateTimeOffset> NextFires(DateTimeOffset after, int count) =>
        [.. Occurrences(after).Where(o => !o.Skipped).Take(count).Select(o => o.At)];

    /// <summary>The nominal times strictly after <paramref name="after"/>, ascending, skipped occurrences included.
    /// Lazy: callers take what they need. Ends after <see cref="SearchDays"/> days without any occurrence.</summary>
    public IEnumerable<Occurrence> Occurrences(DateTimeOffset after)
    {
        var start = Instant.FromDateTimeOffset(after);
        // The day before the local date of the instant: a time of that day can still map after it (never in practice,
        // but the walk is cheap).
        var day = start.InZone(zone).Date.PlusDays(-1);
        var idle = 0;
        while (idle <= SearchDays)
        {
            var any = false;
            foreach (var occurrence in OnDay(day))
            {
                if (occurrence.Instant > start)
                {
                    any = true;
                    yield return new Occurrence(occurrence.Instant.InZone(zone).ToDateTimeOffset(), occurrence.Skipped);
                }
            }

            if (rule.Kind == RecurrenceKind.Once && day > ToLocal(rule.OnceDate).PlusDays(PolicyReachDays))
            {
                yield break;
            }

            idle = any ? 0 : idle + 1;
            day = day.PlusDays(1);
        }
    }

    /// <summary>The occurrences whose effective local date is <paramref name="day"/>, ascending.</summary>
    private List<(Instant Instant, bool Skipped)> OnDay(LocalDate day)
    {
        var date = ToDate(day);
        bool fires;
        var skipped = false;
        if (calendar is null)
        {
            fires = rule.Matches(date, null);
        }
        else if (rule.NeedsCalendar)
        {
            fires = calendar.IsBusinessDay(date) && rule.Matches(date, calendar);
        }
        else if (!calendar.IsBusinessDay(date))
        {
            // A non-business day fires nothing of its own: under skip its nominal times are recorded as skipped,
            // under previous and next they move to a business day.
            fires = policy == NonBusinessDayPolicy.Skip && rule.Matches(date, calendar);
            skipped = fires;
        }
        else
        {
            fires = rule.Matches(date, calendar) || policy switch
            {
                NonBusinessDayPolicy.Next => MovedHere(date, -1),
                NonBusinessDayPolicy.Previous => MovedHere(date, 1),
                _ => false,
            };
        }

        if (!fires)
        {
            return [];
        }

        var result = new List<(Instant, bool)>(rule.Times.Count);
        foreach (var time in rule.Times)
        {
            var instant = Resolve(day.At(new LocalTime(time.Hour, time.Minute)));
            if (result.Count == 0 || result[^1].Item1 != instant)
            {
                result.Add((instant, skipped));
            }
        }

        return result;
    }

    /// <summary>Whether a nominal date next to the business day <paramref name="date"/>, in the run of non-business
    /// days that starts at <paramref name="direction"/>, matches the rule: its times move to <paramref name="date"/>.</summary>
    private bool MovedHere(DateOnly date, int direction)
    {
        for (var i = 1; i <= PolicyReachDays; i++)
        {
            var other = date.AddDays(direction * i);
            if (calendar!.IsBusinessDay(other))
            {
                return false;
            }

            if (rule.Matches(other, calendar))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The instant of a local time: the first valid instant after a gap, the first of two in an overlap.</summary>
    private Instant Resolve(LocalDateTime local)
    {
        var mapping = zone.MapLocal(local);
        return mapping.Count == 0 ? mapping.LateInterval.Start : mapping.First().ToInstant();
    }

    private static DateOnly ToDate(LocalDate day) => new(day.Year, day.Month, day.Day);

    private static LocalDate ToLocal(DateOnly date) => new(date.Year, date.Month, date.Day);
}

/// <summary>The named zones of the schedules: the IANA database embedded in NodaTime (RNF-007).</summary>
public static class ScheduleTimeZones
{
    /// <summary>The zone named <paramref name="name"/>, or null when the database has none.</summary>
    internal static DateTimeZone? Find(string? name) => string.IsNullOrWhiteSpace(name) ? null : DateTimeZoneProviders.Tzdb.GetZoneOrNull(name);

    /// <summary>Whether <paramref name="name"/> is a zone of the IANA database.</summary>
    public static bool IsKnown(string? name) => Find(name) is not null;

    /// <summary>The instant <paramref name="utc"/> with the offset of the zone <paramref name="name"/> at that
    /// instant, for display (API: the local time of a fire).</summary>
    /// <exception cref="ArgumentException">The zone is unknown.</exception>
    public static DateTimeOffset Local(DateTimeOffset utc, string name) =>
        Instant.FromDateTimeOffset(utc).InZone(Find(name) ?? throw new ArgumentException($"unknown time zone '{name}'", nameof(name))).ToDateTimeOffset();

    /// <summary>The version of the embedded IANA database, for diagnostics.</summary>
    public static string DatabaseVersion => DateTimeZoneProviders.Tzdb.VersionId;
}
