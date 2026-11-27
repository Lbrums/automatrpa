namespace AutomatRpa.Flow.Expressions;

/// <summary>The business calendars an evaluation can ask about (RF-022, ADR-005 <c>calendar.*</c>): those of the
/// run's environment, by name. The flow module never reads the database; the run engine passes the calendars of
/// the run's environment (<see cref="IExpressionEvaluator.WithCalendars"/>). Dates are local dates.</summary>
public interface IExpressionCalendars
{
    /// <summary>Whether <paramref name="day"/> is a business day of the calendar <paramref name="calendar"/>; null
    /// when the environment has no calendar of that name.</summary>
    bool? IsBusinessDay(string calendar, DateOnly day);

    /// <summary>The first business day after <paramref name="day"/>; null when the calendar does not exist or has
    /// no business day within its search limit.</summary>
    DateOnly? NextBusinessDay(string calendar, DateOnly day);

    /// <summary>The last business day before <paramref name="day"/>; null as in <see cref="NextBusinessDay"/>.</summary>
    DateOnly? PreviousBusinessDay(string calendar, DateOnly day);
}
