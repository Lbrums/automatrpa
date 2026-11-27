namespace AutomatRpa.Abstractions.Environments;

/// <summary>A named calendar of an environment (RF-022, Data model <c>calendars</c> and <c>calendar_holidays</c>):
/// the business days of the week and the holidays. Pure: schedules (RF-007) and expressions (ADR-005,
/// <c>calendar.*</c>) ask it about dates, which are local dates in the zone of whoever asks.</summary>
/// <param name="Id">The calendar id.</param>
/// <param name="EnvironmentId">The environment that owns it.</param>
/// <param name="Name">Its name, unique in the environment.</param>
/// <param name="BusinessDays">The business days of the week as a bit mask, Monday in bit 0 and Sunday in bit 6.</param>
/// <param name="Holidays">The holidays, never business days.</param>
/// <param name="Version">The version of the calendar, raised by every change to it or to its holidays.</param>
public sealed record BusinessCalendar(string Id, string EnvironmentId, string Name, int BusinessDays, IReadOnlySet<DateOnly> Holidays, long Version = 1)
{
    /// <summary>Monday to Friday, the default of the data model.</summary>
    public const int Weekdays = 0b001_1111;

    /// <summary>How far <see cref="Next"/> and <see cref="Previous"/> search, in days: ten years.</summary>
    public const int SearchLimitDays = 3660;

    /// <summary>Whether <paramref name="date"/> is a business day: its weekday is in <see cref="BusinessDays"/> and
    /// it is not a holiday.</summary>
    public bool IsBusinessDay(DateOnly date) => (BusinessDays & (1 << (((int)date.DayOfWeek + 6) % 7))) != 0 && !Holidays.Contains(date);

    /// <summary>The first business day after <paramref name="date"/>, or null when none is found within
    /// <see cref="SearchLimitDays"/> (a calendar without business days).</summary>
    public DateOnly? Next(DateOnly date) => Step(date, 1);

    /// <summary>The last business day before <paramref name="date"/>, or null as in <see cref="Next"/>.</summary>
    public DateOnly? Previous(DateOnly date) => Step(date, -1);

    /// <summary>The <paramref name="n"/>-th business day of the month of <paramref name="year"/> and
    /// <paramref name="month"/>, counting from 1; a negative <paramref name="n"/> counts from the end (-1 is the last).
    /// Null when the month has fewer business days.</summary>
    public DateOnly? NthBusinessDay(int year, int month, int n)
    {
        if (n == 0)
        {
            return null;
        }

        var days = DateTime.DaysInMonth(year, month);
        var seen = 0;
        for (var i = 0; i < days; i++)
        {
            var date = n > 0 ? new DateOnly(year, month, 1 + i) : new DateOnly(year, month, days - i);
            if (IsBusinessDay(date) && ++seen == Math.Abs(n))
            {
                return date;
            }
        }

        return null;
    }

    private DateOnly? Step(DateOnly date, int direction)
    {
        for (var i = 1; i <= SearchLimitDays; i++)
        {
            if (direction > 0 ? date > DateOnly.MaxValue.AddDays(-i) : date < DateOnly.MinValue.AddDays(i))
            {
                return null;
            }

            var candidate = date.AddDays(direction * i);
            if (IsBusinessDay(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

/// <summary>Reads the calendars of the installation (RF-022), owned by the configuration module. Reads in the
/// caller's shared transaction when one is open.</summary>
public interface IBusinessCalendars
{
    /// <summary>The calendar <paramref name="name"/> of <paramref name="environmentId"/>, or null.</summary>
    BusinessCalendar? Find(string environmentId, string name);

    /// <summary>The calendar with id <paramref name="calendarId"/>, or null.</summary>
    BusinessCalendar? ById(string calendarId);
}
