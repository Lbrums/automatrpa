using System.Globalization;

namespace AutomatRpa.Core.Scheduling.Schedules;

/// <summary>The free periodic expression of a schedule (RF-007, "expressão periódica livre"): five fields
/// separated by spaces, <c>minute hour day-of-month month day-of-week</c>, read as wall-clock times in the
/// schedule's zone. The platform parses it itself, with no library (no new dependency, RNF-012).</summary>
/// <remarks>
/// <para>Each field is a comma-separated list of items. An item is <c>*</c>, a number <c>n</c> or a range
/// <c>n-m</c>, optionally followed by a step <c>/s</c> (<c>*/15</c>, <c>8-18/2</c>). Ranges: minute 0-59, hour
/// 0-23, day of month 1-31, month 1-12, day of week 0-7 (0 and 7 are Sunday, 1 is Monday). Names (<c>MON</c>,
/// <c>JAN</c>) and the extensions <c>L</c>, <c>W</c>, <c>#</c> and <c>?</c> are not accepted: the last day and the
/// business days have rules of their own.</para>
/// <para>As in the classic cron, when both the day of month and the day of week are restricted (neither starts
/// with <c>*</c>) a date matches when either matches; otherwise both must match.</para>
/// <para>Bounded: at most <see cref="MaxLength"/> characters, and a day holds at most 1 440 times.</para>
/// </remarks>
public sealed class CronExpression
{
    /// <summary>The longest expression accepted.</summary>
    public const int MaxLength = 120;

    private readonly bool[] minutes;
    private readonly bool[] hours;
    private readonly bool[] daysOfMonth;
    private readonly bool[] months;
    private readonly bool[] daysOfWeek;
    private readonly bool dayOfMonthStar;
    private readonly bool dayOfWeekStar;

    private CronExpression(string text, bool[][] fields, bool dayOfMonthStar, bool dayOfWeekStar)
    {
        Text = text;
        (minutes, hours, daysOfMonth, months, daysOfWeek) = (fields[0], fields[1], fields[2], fields[3], fields[4]);
        // 7 is Sunday too.
        daysOfWeek[0] |= daysOfWeek[7];
        this.dayOfMonthStar = dayOfMonthStar;
        this.dayOfWeekStar = dayOfWeekStar;
        var times = new List<TimeOnly>();
        for (var h = 0; h < 24; h++)
        {
            for (var m = 0; m < 60; m++)
            {
                if (hours[h] && minutes[m])
                {
                    times.Add(new TimeOnly(h, m));
                }
            }
        }

        Times = times;
    }

    /// <summary>The expression as given.</summary>
    public string Text { get; }

    /// <summary>The times of a matching day, ascending.</summary>
    public IReadOnlyList<TimeOnly> Times { get; }

    /// <summary>Parses <paramref name="text"/>.</summary>
    /// <param name="text">The expression.</param>
    /// <param name="expression">The expression, when valid.</param>
    /// <param name="error">Why it is invalid, in English, for the API's diagnostics.</param>
    public static bool TryParse(string? text, out CronExpression? expression, out string? error)
    {
        expression = null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLength)
        {
            error = $"the expression has 1 to {MaxLength} characters";
            return false;
        }

        var parts = text.Split(' ');
        if (parts.Length != 5)
        {
            error = "the expression has five fields: minute hour day-of-month month day-of-week";
            return false;
        }

        (string Name, int Min, int Max)[] ranges = [("minute", 0, 59), ("hour", 0, 23), ("day of month", 1, 31), ("month", 1, 12), ("day of week", 0, 7)];
        var fields = new bool[5][];
        for (var i = 0; i < 5; i++)
        {
            if (Field(parts[i], ranges[i].Min, ranges[i].Max) is not { } set)
            {
                error = $"the {ranges[i].Name} field '{parts[i]}' is not a list of *, n, n-m with an optional /step within {ranges[i].Min}-{ranges[i].Max}";
                return false;
            }

            fields[i] = set;
        }

        error = null;
        expression = new CronExpression(text, fields, parts[2].StartsWith('*'), parts[4].StartsWith('*'));
        return true;
    }

    /// <summary>Whether the expression fires on <paramref name="date"/>.</summary>
    public bool Matches(DateOnly date)
    {
        if (!months[date.Month])
        {
            return false;
        }

        var dom = daysOfMonth[date.Day];
        var dow = daysOfWeek[(int)date.DayOfWeek];
        return dayOfMonthStar || dayOfWeekStar ? dom && dow : dom || dow;
    }

    private static bool[]? Field(string text, int min, int max)
    {
        var set = new bool[max + 1];
        foreach (var item in text.Split(','))
        {
            var step = 1;
            var body = item;
            var slash = item.IndexOf('/', StringComparison.Ordinal);
            if (slash >= 0)
            {
                if (Number(item[(slash + 1)..]) is not { } s || s < 1 || s > max)
                {
                    return null;
                }

                step = s;
                body = item[..slash];
            }

            int from, to;
            if (body == "*")
            {
                (from, to) = (min, max);
            }
            else if (body.IndexOf('-', StringComparison.Ordinal) is var dash and > 0)
            {
                if (Number(body[..dash]) is not { } a || Number(body[(dash + 1)..]) is not { } b || a > b)
                {
                    return null;
                }

                (from, to) = (a, b);
            }
            else if (Number(body) is { } n)
            {
                // "n/s" means from n to the end of the range, every s.
                (from, to) = (n, slash >= 0 ? max : n);
            }
            else
            {
                return null;
            }

            if (from < min || to > max)
            {
                return null;
            }

            for (var v = from; v <= to; v += step)
            {
                set[v] = true;
            }
        }

        return set;
    }

    private static int? Number(string text) =>
        text.Length is > 0 and <= 2 && text.All(char.IsAsciiDigit) ? int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture) : null;
}
