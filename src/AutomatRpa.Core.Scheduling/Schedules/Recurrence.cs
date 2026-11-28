using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Environments;

namespace AutomatRpa.Core.Scheduling.Schedules;

/// <summary>The rule kinds of RF-007 and RF-022.</summary>
public enum RecurrenceKind
{
    /// <summary>Every day.</summary>
    Daily,

    /// <summary>Some days of the week.</summary>
    Weekly,

    /// <summary>Some days of the month, counted from the start (1) or from the end (-1 is the last day).</summary>
    Monthly,

    /// <summary>Some business days of the month (RF-022): the N-th, or counted from the end (-1 is the last).</summary>
    MonthlyBusinessDay,

    /// <summary>A single run at a local date and time.</summary>
    Once,

    /// <summary>The free periodic expression (<see cref="CronExpression"/>).</summary>
    Cron,
}

/// <summary>What a schedule does with a fire that falls on a day that is not a business day of its calendar
/// (RF-022, <c>schedules.non_business_day_policy</c>).</summary>
public enum NonBusinessDayPolicy
{
    /// <summary>The fire does not happen; it is recorded as <c>skipped_non_business_day</c>.</summary>
    Skip,

    /// <summary>The fire moves to the business day before, at the same local time.</summary>
    Previous,

    /// <summary>The fire moves to the business day after, at the same local time.</summary>
    Next,
}

/// <summary>A problem of a recurrence rule, at a JSON pointer inside it.</summary>
/// <param name="Path">The JSON pointer of the offending value, empty for the rule itself.</param>
/// <param name="Message">What is wrong, in English, for the API's diagnostics.</param>
public sealed record RecurrenceProblem(string Path, string Message);

/// <summary>A recurrence rule of a schedule (RF-007, RF-022), parsed from its JSON form, the one the published
/// schema <c>urn:automatrpa:schema:recurrence:v1</c> (<c>schemas/recurrence/v1.schema.json</c>) describes. The
/// member that names the kind tells the rules apart:</summary>
/// <remarks>
/// <code>
/// { "daily":   { "at": ["08:00", "17:30"] } }
/// { "daily":   { "every": { "minutes": 15, "from": "08:00", "to": "18:00" } }, "businessDaysOnly": true }
/// { "weekly":  { "weekdays": ["mon", "fri"], "at": ["09:00"] } }
/// { "monthly": { "days": [1, 15, -1], "at": ["06:00"] } }
/// { "monthly": { "businessDays": [5, -1], "at": ["06:00"] } }
/// { "once":    "2026-12-24T09:00" }
/// { "cron":    "*/15 8-17 * * 1-5" }
/// </code>
/// <para>Times are local wall-clock times <c>HH:MM</c> in the schedule's zone. <c>at</c> lists 1 to 48 times;
/// <c>every</c> fires every <c>minutes</c> (1 to 720) from <c>from</c> up to and including <c>to</c>, inside one
/// day. <c>days</c> are 1 to 31 or -1 to -31 (-1 the last day, -2 the second to last); a day the month does not
/// have does not fire that month. <c>businessDays</c> are 1 to 23 or -1 to -23 and need a calendar.
/// <c>businessDaysOnly</c> (with daily, weekly, monthly days and cron) keeps only the business days of the
/// calendar, without recording the other days; without it, a calendar applies the schedule's
/// <see cref="NonBusinessDayPolicy"/>.</para>
/// </remarks>
public sealed class Recurrence
{
    /// <summary>The most times of <c>at</c>.</summary>
    public const int MaxTimes = 48;

    private static readonly string[] WeekdayNames = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    private Recurrence(RecurrenceKind kind)
    {
        Kind = kind;
    }

    /// <summary>The kind of rule.</summary>
    public RecurrenceKind Kind { get; }

    /// <summary>The local times of a firing day, ascending and distinct; for <see cref="RecurrenceKind.Once"/> the
    /// time of the run.</summary>
    public IReadOnlyList<TimeOnly> Times { get; private init; } = [];

    /// <summary>For <see cref="RecurrenceKind.Weekly"/>: the days, Monday in bit 0 and Sunday in bit 6, as the
    /// calendars count them.</summary>
    public int Weekdays { get; private init; }

    /// <summary>For <see cref="RecurrenceKind.Monthly"/> and <see cref="RecurrenceKind.MonthlyBusinessDay"/>: the
    /// days, negative from the end.</summary>
    public IReadOnlyList<int> Days { get; private init; } = [];

    /// <summary>For <see cref="RecurrenceKind.Once"/>: the local date of the run.</summary>
    public DateOnly OnceDate { get; private init; }

    /// <summary>For <see cref="RecurrenceKind.Cron"/>: the expression.</summary>
    public CronExpression? Cron { get; private init; }

    /// <summary>Only the business days of the calendar fire; the others are not recorded.</summary>
    public bool BusinessDaysOnly { get; private init; }

    /// <summary>Whether the rule needs a calendar to compute its fires.</summary>
    public bool NeedsCalendar => BusinessDaysOnly || Kind == RecurrenceKind.MonthlyBusinessDay;

    /// <summary>Whether a schedule's non-business-day policy applies to this rule, given a calendar.</summary>
    public bool UsesPolicy => !NeedsCalendar;

    /// <summary>Parses the JSON text of a rule, as stored in <c>schedules.recurrence</c>.</summary>
    public static Recurrence? Parse(string json, out IReadOnlyList<RecurrenceProblem> problems)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            problems = [new RecurrenceProblem(string.Empty, "the rule is not JSON")];
            return null;
        }

        return Parse(node, out problems);
    }

    /// <summary>Parses a rule; null with the problems when it is invalid. Checks everything the schema checks,
    /// and what a schema cannot (an interval with <c>from</c> before <c>to</c>, a valid date, the expression).</summary>
    public static Recurrence? Parse(JsonNode? node, out IReadOnlyList<RecurrenceProblem> problems)
    {
        var found = new List<RecurrenceProblem>();
        problems = found;
        if (node is not JsonObject rule)
        {
            found.Add(new RecurrenceProblem(string.Empty, "the rule is an object"));
            return null;
        }

        string[] kinds = ["daily", "weekly", "monthly", "once", "cron"];
        var named = kinds.Where(rule.ContainsKey).ToList();
        if (named.Count != 1)
        {
            found.Add(new RecurrenceProblem(string.Empty, "the rule has exactly one of daily, weekly, monthly, once or cron"));
            return null;
        }

        var kindName = named[0];
        foreach (var (key, _) in rule)
        {
            if (key != kindName && key != "businessDaysOnly")
            {
                found.Add(new RecurrenceProblem("/" + key, "unknown member"));
            }
        }

        var businessOnly = false;
        if (rule.TryGetPropertyValue("businessDaysOnly", out var only))
        {
            if (only is not JsonValue ov || ov.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            {
                found.Add(new RecurrenceProblem("/businessDaysOnly", "businessDaysOnly is true or false"));
            }
            else
            {
                businessOnly = ov.GetValue<bool>();
            }
        }

        var body = rule[kindName];
        var at = "/" + kindName;
        Recurrence? result = kindName switch
        {
            "daily" => Daily(body, at, found),
            "weekly" => Weekly(body, at, found),
            "monthly" => Monthly(body, at, found),
            "once" => Once(body, at, found),
            _ => CronRule(body, at, found),
        };

        if (result is not null && businessOnly)
        {
            if (result.Kind is RecurrenceKind.Once or RecurrenceKind.MonthlyBusinessDay)
            {
                found.Add(new RecurrenceProblem("/businessDaysOnly", "businessDaysOnly applies to daily, weekly, monthly days and cron rules"));
            }

            result = result.With(businessOnly: true);
        }

        return found.Count == 0 ? result : null;
    }

    /// <summary>Whether the rule fires on the local date <paramref name="date"/>, before any calendar restriction
    /// or policy. <paramref name="calendar"/> is needed by <see cref="RecurrenceKind.MonthlyBusinessDay"/>.</summary>
    public bool Matches(DateOnly date, BusinessCalendar? calendar) => Kind switch
    {
        RecurrenceKind.Daily => true,
        RecurrenceKind.Weekly => (Weekdays & (1 << (((int)date.DayOfWeek + 6) % 7))) != 0,
        RecurrenceKind.Monthly => Days.Any(d => d > 0 ? date.Day == d : date.Day == DateTime.DaysInMonth(date.Year, date.Month) + d + 1),
        RecurrenceKind.MonthlyBusinessDay => calendar is not null && Days.Any(n => calendar.NthBusinessDay(date.Year, date.Month, n) == date),
        RecurrenceKind.Once => date == OnceDate,
        _ => Cron!.Matches(date),
    };

    private Recurrence With(bool businessOnly) => new(Kind)
    {
        Times = Times,
        Weekdays = Weekdays,
        Days = Days,
        OnceDate = OnceDate,
        Cron = Cron,
        BusinessDaysOnly = businessOnly,
    };

    private static Recurrence? Daily(JsonNode? body, string at, List<RecurrenceProblem> found)
    {
        if (Members(body, at, found, []) is not { } members)
        {
            return null;
        }

        return DayTimes(members, at, found) is { } times ? new Recurrence(RecurrenceKind.Daily) { Times = times } : null;
    }

    private static Recurrence? Weekly(JsonNode? body, string at, List<RecurrenceProblem> found)
    {
        if (Members(body, at, found, ["weekdays"]) is not { } members)
        {
            return null;
        }

        var mask = 0;
        if (members["weekdays"] is not JsonArray days || days.Count is < 1 or > 7)
        {
            found.Add(new RecurrenceProblem(at + "/weekdays", "weekdays lists 1 to 7 of mon, tue, wed, thu, fri, sat, sun"));
        }
        else
        {
            for (var i = 0; i < days.Count; i++)
            {
                var index = days[i] is JsonValue v && v.TryGetValue<string>(out var name) ? Array.IndexOf(WeekdayNames, name) : -1;
                if (index < 0 || (mask & (1 << index)) != 0)
                {
                    found.Add(new RecurrenceProblem($"{at}/weekdays/{i}", "a weekday is one of mon, tue, wed, thu, fri, sat, sun, listed once"));
                    continue;
                }

                mask |= 1 << index;
            }
        }

        var times = DayTimes(members, at, found);
        return times is not null && mask != 0 ? new Recurrence(RecurrenceKind.Weekly) { Times = times, Weekdays = mask } : null;
    }

    private static Recurrence? Monthly(JsonNode? body, string at, List<RecurrenceProblem> found)
    {
        if (Members(body, at, found, ["days", "businessDays"]) is not { } members)
        {
            return null;
        }

        var hasDays = members.ContainsKey("days");
        if (hasDays == members.ContainsKey("businessDays"))
        {
            found.Add(new RecurrenceProblem(at, "a monthly rule has exactly one of days or businessDays"));
            return null;
        }

        var name = hasDays ? "days" : "businessDays";
        var limit = hasDays ? 31 : 23;
        var days = new List<int>();
        if (members[name] is not JsonArray list || list.Count is < 1 or > 31)
        {
            found.Add(new RecurrenceProblem($"{at}/{name}", $"{name} lists 1 to 31 days, each from 1 to {limit} or from -1 to -{limit}"));
        }
        else
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is not JsonValue v || v.GetValueKind() != JsonValueKind.Number || !v.TryGetValue<int>(out var day) || day == 0 || Math.Abs(day) > limit
                    || days.Contains(day))
                {
                    found.Add(new RecurrenceProblem($"{at}/{name}/{i}", $"a day is from 1 to {limit} or from -1 to -{limit}, listed once"));
                    continue;
                }

                days.Add(day);
            }
        }

        var times = DayTimes(members, at, found);
        if (times is null || days.Count == 0)
        {
            return null;
        }

        days.Sort();
        return new Recurrence(hasDays ? RecurrenceKind.Monthly : RecurrenceKind.MonthlyBusinessDay) { Times = times, Days = days };
    }

    private static Recurrence? Once(JsonNode? body, string at, List<RecurrenceProblem> found)
    {
        if (body is JsonValue v && v.TryGetValue<string>(out var text) && text.Length == 16
            && DateTime.TryParseExact(text, "yyyy'-'MM'-'dd'T'HH':'mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return new Recurrence(RecurrenceKind.Once) { OnceDate = DateOnly.FromDateTime(local), Times = [TimeOnly.FromDateTime(local)] };
        }

        found.Add(new RecurrenceProblem(at, "once is a local date and time YYYY-MM-DDTHH:MM"));
        return null;
    }

    private static Recurrence? CronRule(JsonNode? body, string at, List<RecurrenceProblem> found)
    {
        var text = body is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;
        if (!CronExpression.TryParse(text, out var cron, out var error))
        {
            found.Add(new RecurrenceProblem(at, error!));
            return null;
        }

        return new Recurrence(RecurrenceKind.Cron) { Cron = cron, Times = cron!.Times };
    }

    /// <summary>The members of a rule body that holds <c>at</c> or <c>every</c> and <paramref name="own"/>.</summary>
    private static JsonObject? Members(JsonNode? body, string at, List<RecurrenceProblem> found, string[] own)
    {
        if (body is not JsonObject members)
        {
            found.Add(new RecurrenceProblem(at, "the rule body is an object"));
            return null;
        }

        foreach (var (key, _) in members)
        {
            if (key is not ("at" or "every") && !own.Contains(key, StringComparer.Ordinal))
            {
                found.Add(new RecurrenceProblem($"{at}/{key}", "unknown member"));
            }
        }

        return members;
    }

    /// <summary>The times of <c>at</c> or <c>every</c>, exactly one of them.</summary>
    private static List<TimeOnly>? DayTimes(JsonObject members, string at, List<RecurrenceProblem> found)
    {
        var hasAt = members.ContainsKey("at");
        if (hasAt == members.ContainsKey("every"))
        {
            found.Add(new RecurrenceProblem(at, "the rule has exactly one of at (fixed times) or every (an interval inside a window)"));
            return null;
        }

        var times = new List<TimeOnly>();
        if (hasAt)
        {
            if (members["at"] is not JsonArray list || list.Count is < 1 or > MaxTimes)
            {
                found.Add(new RecurrenceProblem(at + "/at", $"at lists 1 to {MaxTimes} times HH:MM"));
                return null;
            }

            for (var i = 0; i < list.Count; i++)
            {
                if (Time(list[i]) is not { } time || times.Contains(time))
                {
                    found.Add(new RecurrenceProblem($"{at}/at/{i}", "a time is HH:MM, from 00:00 to 23:59, listed once"));
                    continue;
                }

                times.Add(time);
            }

            times.Sort();
            return found.Count == 0 ? times : null;
        }

        if (members["every"] is not JsonObject every || every.Any(p => p.Key is not ("minutes" or "from" or "to")))
        {
            found.Add(new RecurrenceProblem(at + "/every", "every is an object with minutes, from and to"));
            return null;
        }

        var minutes = every["minutes"] is JsonValue mv && mv.GetValueKind() == JsonValueKind.Number && mv.TryGetValue<int>(out var m) ? m : 0;
        var from = Time(every["from"]);
        var to = Time(every["to"]);
        if (minutes is < 1 or > 720)
        {
            found.Add(new RecurrenceProblem(at + "/every/minutes", "minutes is an integer from 1 to 720"));
        }

        if (from is null || to is null || from >= to)
        {
            found.Add(new RecurrenceProblem(at + "/every", "from and to are times HH:MM, from before to"));
        }

        if (found.Count > 0)
        {
            return null;
        }

        for (var t = from!.Value; t <= to!.Value; t = t.AddMinutes(minutes))
        {
            times.Add(t);
            if (t > to.Value.AddMinutes(-minutes))
            {
                break;
            }
        }

        return times;
    }

    private static TimeOnly? Time(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var text) && text.Length == 5
        && TimeOnly.TryParseExact(text, "HH':'mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : null;
}
