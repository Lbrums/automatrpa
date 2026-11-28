using System.Globalization;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Scheduling.Schedules;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>A calendar of the configuration module's contract (RF-022), made by the test: the calendar store is
/// not this module's.</summary>
internal sealed class FakeCalendars(params BusinessCalendar[] calendars) : IBusinessCalendars
{
    public BusinessCalendar? Find(string environmentId, string name) => calendars.FirstOrDefault(c => c.EnvironmentId == environmentId && c.Name == name);

    public BusinessCalendar? ById(string calendarId) => calendars.FirstOrDefault(c => c.Id == calendarId);

    /// <summary>Monday to Friday with the given holidays.</summary>
    public static BusinessCalendar Weekdays(string id, params string[] holidays) =>
        new(id, "env-test", id, BusinessCalendar.Weekdays, holidays.Select(h => DateOnly.Parse(h, CultureInfo.InvariantCulture)).ToHashSet());
}

/// <summary>The next-occurrence calculator of the schedules (RF-007, RF-022, RNF-007): each rule with the sequence
/// of its next fires (CA-007.1), the changes to and from summer time of a zone with the Brazilian history and of a
/// zone with current summer time (CA-007.3), the N-th business day (CA-022.1) and each non-business-day policy
/// (CA-022.2). Every expected time is local, with the offset of the zone at that instant.</summary>
public class FireCalculatorTests
{
    private const string SaoPaulo = "America/Sao_Paulo";
    private const string NewYork = "America/New_York";

    private static Recurrence Rule(string json)
    {
        var rule = Recurrence.Parse(json, out var problems);
        Assert.True(rule is not null, string.Join("; ", problems.Select(p => $"{p.Path}: {p.Message}")));
        return rule!;
    }

    private static List<string> Next(string json, string zone, string startUtc, int count, BusinessCalendar? calendar = null,
        NonBusinessDayPolicy policy = NonBusinessDayPolicy.Skip) =>
        [.. new FireCalculator(Rule(json), zone, calendar, policy).NextFires(DateTimeOffset.Parse(startUtc, CultureInfo.InvariantCulture), count).Select(Local)];

    private static string Local(DateTimeOffset at) => at.ToString("yyyy-MM-dd'T'HH:mmzzz", CultureInfo.InvariantCulture);

    [Fact]
    public void CA_007_1_daily_at_fixed_times()
    {
        // 2026-11-05T12:00Z is 09:00 in Sao Paulo, without summer time since 2019.
        Assert.Equal(["2026-11-05T17:30-03:00", "2026-11-06T08:00-03:00", "2026-11-06T17:30-03:00", "2026-11-07T08:00-03:00"],
            Next("""{"daily":{"at":["17:30","08:00"]}}""", SaoPaulo, "2026-11-05T12:00:00Z", 4));
    }

    [Fact]
    public void CA_007_1_daily_every_15_minutes_inside_a_window()
    {
        Assert.Equal(["2026-11-05T08:30-03:00", "2026-11-05T08:45-03:00", "2026-11-05T09:00-03:00", "2026-11-06T08:00-03:00", "2026-11-06T08:15-03:00"],
            Next("""{"daily":{"every":{"minutes":15,"from":"08:00","to":"09:00"}}}""", SaoPaulo, "2026-11-05T11:20:00Z", 5));
        // The whole window of the example of RF-007: 41 fires a day, from 08:00 to 18:00.
        var day = Next("""{"daily":{"every":{"minutes":15,"from":"08:00","to":"18:00"}}}""", SaoPaulo, "2026-11-05T10:00:00Z", 42);
        Assert.Equal(("2026-11-05T08:00-03:00", "2026-11-05T18:00-03:00", "2026-11-06T08:00-03:00"), (day[0], day[40], day[41]));
    }

    [Fact]
    public void CA_007_1_weekly_on_some_weekdays()
    {
        // 2026-11-05 is a Thursday.
        Assert.Equal(["2026-11-06T09:00-03:00", "2026-11-09T09:00-03:00", "2026-11-13T09:00-03:00", "2026-11-16T09:00-03:00"],
            Next("""{"weekly":{"weekdays":["mon","fri"],"at":["09:00"]}}""", SaoPaulo, "2026-11-05T12:00:00Z", 4));
    }

    [Fact]
    public void CA_007_1_monthly_by_day_of_month_last_and_second_to_last()
    {
        Assert.Equal(["2026-11-15T06:00-03:00", "2026-11-30T06:00-03:00", "2026-12-01T06:00-03:00", "2026-12-15T06:00-03:00", "2026-12-31T06:00-03:00",
            "2027-01-01T06:00-03:00"],
            Next("""{"monthly":{"days":[1,15,-1],"at":["06:00"]}}""", SaoPaulo, "2026-11-05T12:00:00Z", 6));
        // -2 is the second to last day: 27 February in a year that is not a leap year.
        Assert.Equal(["2027-01-30T06:00-03:00", "2027-02-27T06:00-03:00", "2027-03-30T06:00-03:00"],
            Next("""{"monthly":{"days":[-2],"at":["06:00"]}}""", SaoPaulo, "2027-01-01T12:00:00Z", 3));
        // A day the month does not have does not fire that month.
        Assert.Equal(["2026-12-31T06:00-03:00", "2027-01-31T06:00-03:00", "2027-03-31T06:00-03:00"],
            Next("""{"monthly":{"days":[31],"at":["06:00"]}}""", SaoPaulo, "2026-11-05T12:00:00Z", 3));
    }

    [Fact]
    public void CA_007_1_a_single_run_fires_once_and_then_never()
    {
        Assert.Equal(["2026-12-24T09:00-03:00"], Next("""{"once":"2026-12-24T09:00"}""", SaoPaulo, "2026-11-05T12:00:00Z", 3));
        Assert.Empty(Next("""{"once":"2026-12-24T09:00"}""", SaoPaulo, "2026-12-24T12:00:00Z", 3));
    }

    [Fact]
    public void CA_007_1_the_free_periodic_expression()
    {
        // Friday 2026-11-06 09:30 local; weekdays only, every 20 minutes from 08:00 to 09:40.
        Assert.Equal(["2026-11-06T09:40-03:00", "2026-11-09T08:00-03:00", "2026-11-09T08:20-03:00", "2026-11-09T08:40-03:00", "2026-11-09T09:00-03:00"],
            Next("""{"cron":"*/20 8-9 * * 1-5"}""", SaoPaulo, "2026-11-06T12:30:00Z", 5));
        // Day of month and day of week both restricted: either matches, as in the classic cron (the 1st, and Mondays).
        Assert.Equal(["2026-11-30T07:00-03:00", "2026-12-01T07:00-03:00", "2026-12-07T07:00-03:00"],
            Next("""{"cron":"0 7 1 * 1"}""", SaoPaulo, "2026-11-27T12:00:00Z", 3));
        // 7 is Sunday too, lists, ranges with steps and a step from a number.
        Assert.Equal(["2026-11-08T10:00-03:00", "2026-11-08T10:45-03:00", "2026-11-08T12:00-03:00", "2026-11-08T12:45-03:00"],
            Next("""{"cron":"0,45 10-12/2 * * 7"}""", SaoPaulo, "2026-11-05T12:00:00Z", 4));
        Assert.Equal(["2026-11-05T09:50-03:00", "2026-11-05T09:55-03:00", "2026-11-05T10:50-03:00"],
            Next("""{"cron":"50/5 9-10 5 11 *"}""", SaoPaulo, "2026-11-05T12:00:00Z", 3));
    }

    [Theory]
    [InlineData("""{"cron":"* * * *"}""")]
    [InlineData("""{"cron":"60 * * * *"}""")]
    [InlineData("""{"cron":"*/0 * * * *"}""")]
    [InlineData("""{"cron":"0 6 * * MON"}""")]
    [InlineData("""{"cron":"0 6 L * *"}""")]
    [InlineData("""{"cron":"5-1 * * * *"}""")]
    [InlineData("""{"cron":"0  6 * * *"}""")]
    [InlineData("""{"daily":{"every":{"minutes":15,"from":"18:00","to":"08:00"}}}""")]
    [InlineData("""{"daily":{"at":["08:00"],"every":{"minutes":15,"from":"08:00","to":"09:00"}}}""")]
    [InlineData("""{"daily":{"at":["08:00","08:00"]}}""")]
    [InlineData("""{"monthly":{"days":[0],"at":["06:00"]}}""")]
    [InlineData("""{"monthly":{"days":[1],"businessDays":[1],"at":["06:00"]}}""")]
    [InlineData("""{"once":"2026-02-30T09:00"}""")]
    [InlineData("""{"once":"2026-12-24T09:00","businessDaysOnly":true}""")]
    [InlineData("""{"weekly":{"weekdays":["mon","mon"],"at":["09:00"]}}""")]
    [InlineData("""{"daily":{"at":["08:00"]},"cron":"* * * * *"}""")]
    [InlineData("""[]""")]
    [InlineData("""not json""")]
    public void CA_007_1_an_invalid_rule_is_refused_with_its_location(string json)
    {
        Assert.Null(Recurrence.Parse(json, out var problems));
        Assert.NotEmpty(problems);
    }

    [Fact]
    public void CA_007_1_every_valid_example_of_the_published_schema_is_a_rule_and_the_invalid_ones_are_not()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AutomatRpa.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var examples = Path.Combine(root, "schemas", "examples", "recurrence");
        Assert.All(File.ReadLines(Path.Combine(examples, "valid", "rules.jsonl")).Where(l => l.Length > 0), l => Assert.NotNull(Recurrence.Parse(l, out _)));
        Assert.All(File.ReadLines(Path.Combine(examples, "invalid", "rules.jsonl")).Where(l => l.Length > 0), l => Assert.Null(Recurrence.Parse(l, out _)));
    }

    /// <summary>For every rule kind, a time that falls in a change of summer time: (zone, rule, start, the fire on the
    /// day of the change, the next one). In Sao Paulo the clocks went forward at midnight on 2018-11-04 (00:30 did not
    /// exist) and back at midnight between 2019-02-16 and 17 (23:30 of the 16th happened twice); in New York on
    /// 2026-03-08 (02:30 does not exist) and 2026-11-01 (01:30 happens twice).</summary>
    public static TheoryData<string, string, string, string, string> SummerTime()
    {
        var data = new TheoryData<string, string, string, string, string>();
        (string Zone, string Day, string Weekday, string Time, string Start, string Fire, string NextDay, string NextWeek, string NextMonth)[] changes =
        [
            (SaoPaulo, "2018-11-04", "sun", "00:30", "2018-11-03T15:00:00Z", "2018-11-04T01:00-02:00", "2018-11-05T00:30-02:00", "2018-11-11T00:30-02:00", "2018-12-04T00:30-02:00"),
            (SaoPaulo, "2019-02-16", "sat", "23:30", "2019-02-16T14:00:00Z", "2019-02-16T23:30-02:00", "2019-02-17T23:30-03:00", "2019-02-23T23:30-03:00", "2019-03-16T23:30-03:00"),
            (NewYork, "2026-03-08", "sun", "02:30", "2026-03-07T17:00:00Z", "2026-03-08T03:00-04:00", "2026-03-09T02:30-04:00", "2026-03-15T02:30-04:00", "2026-04-08T02:30-04:00"),
            (NewYork, "2026-11-01", "sun", "01:30", "2026-10-31T16:00:00Z", "2026-11-01T01:30-04:00", "2026-11-02T01:30-05:00", "2026-11-08T01:30-05:00", "2026-12-01T01:30-05:00"),
        ];
        foreach (var c in changes)
        {
            var day = int.Parse(c.Day[8..], CultureInfo.InvariantCulture);
            var (hour, minute) = (int.Parse(c.Time[..2], CultureInfo.InvariantCulture), int.Parse(c.Time[3..], CultureInfo.InvariantCulture));
            data.Add(c.Zone, $$$"""{"daily":{"at":["{{{c.Time}}}"]}}""", c.Start, c.Fire, c.NextDay);
            data.Add(c.Zone, $$$"""{"weekly":{"weekdays":["{{{c.Weekday}}}"],"at":["{{{c.Time}}}"]}}""", c.Start, c.Fire, c.NextWeek);
            data.Add(c.Zone, $$$"""{"monthly":{"days":[{{{day}}}],"at":["{{{c.Time}}}"]}}""", c.Start, c.Fire, c.NextMonth);
            data.Add(c.Zone, $$$"""{"monthly":{"businessDays":[{{{day}}}],"at":["{{{c.Time}}}"]}}""", c.Start, c.Fire, c.NextMonth);
            data.Add(c.Zone, $$$"""{"cron":"{{{minute}}} {{{hour}}} {{{day}}} * *"}""", c.Start, c.Fire, c.NextMonth);
            data.Add(c.Zone, $$$"""{"once":"{{{c.Day}}}T{{{c.Time}}}"}""", c.Start, c.Fire, string.Empty);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SummerTime))]
    public void CA_007_3_a_time_in_a_change_of_summer_time_fires_once_and_is_never_lost(string zone, string rule, string start, string fire, string next)
    {
        // Every day is a business day of this calendar, so the N-th business day is the N-th day.
        var everyDay = new BusinessCalendar("cal-all", "env-test", "all", 0b111_1111, new HashSet<DateOnly>());
        var fires = Next(rule, zone, start, 3, rule.Contains("businessDays", StringComparison.Ordinal) ? everyDay : null);
        Assert.Equal(fire, fires[0]);
        if (next.Length == 0)
        {
            Assert.Single(fires);
        }
        else
        {
            Assert.Equal(next, fires[1]);
        }
    }

    [Fact]
    public void CA_007_3_an_interval_across_the_changes_fires_every_valid_time_once()
    {
        // The local times 00:00 to 00:45 of 2018-11-04 did not exist in Sao Paulo: they are one fire at 01:00, the
        // first valid instant, and the interval goes on.
        Assert.Equal(["2018-11-04T01:00-02:00", "2018-11-04T01:15-02:00", "2018-11-04T01:30-02:00", "2018-11-05T00:00-02:00"],
            Next("""{"daily":{"every":{"minutes":15,"from":"00:00","to":"01:30"}}}""", SaoPaulo, "2018-11-03T15:00:00Z", 4));
        // 23:00 to 23:45 of 2019-02-16 happened twice: each fires once, in the first pass.
        Assert.Equal(["2019-02-16T22:30-02:00", "2019-02-16T22:45-02:00", "2019-02-16T23:00-02:00", "2019-02-16T23:15-02:00", "2019-02-16T23:30-02:00",
            "2019-02-16T23:45-02:00", "2019-02-17T22:30-03:00"],
            Next("""{"daily":{"every":{"minutes":15,"from":"22:30","to":"23:45"}}}""", SaoPaulo, "2019-02-16T14:00:00Z", 7));
        // New York: 02:00 and 02:30 of 2026-03-08 do not exist and are one fire at 03:00 with 03:00 itself.
        Assert.Equal(["2026-03-08T01:00-05:00", "2026-03-08T01:30-05:00", "2026-03-08T03:00-04:00", "2026-03-08T03:30-04:00"],
            Next("""{"cron":"*/30 1-3 * * *"}""", NewYork, "2026-03-07T17:00:00Z", 4));
        // 01:00 and 01:30 of 2026-11-01 happen twice and fire once; 02:00 comes after the second pass.
        Assert.Equal(["2026-11-01T01:00-04:00", "2026-11-01T01:30-04:00", "2026-11-01T02:00-05:00", "2026-11-01T02:30-05:00", "2026-11-02T01:00-05:00"],
            Next("""{"cron":"*/30 1-2 * * *"}""", NewYork, "2026-10-31T16:00:00Z", 5));
        // Since 2019 Sao Paulo has no summer time: the same day of 2019 has its 00:30.
        Assert.Equal(["2019-11-03T00:30-03:00"], Next("""{"daily":{"at":["00:30"]}}""", SaoPaulo, "2019-11-02T15:00:00Z", 1));
    }

    [Fact]
    public void CA_022_1_the_fifth_business_day_skips_the_holidays_early_in_the_month()
    {
        // Holidays on Monday 2026-11-02 and Friday 2027-01-01 push the 5th business day by one day.
        var calendar = FakeCalendars.Weekdays("cal-br", "2026-11-02", "2026-11-15", "2026-12-25", "2027-01-01");
        Assert.Equal(["2026-11-09T06:00-03:00", "2026-12-07T06:00-03:00", "2027-01-08T06:00-03:00", "2027-02-05T06:00-03:00"],
            Next("""{"monthly":{"businessDays":[5],"at":["06:00"]}}""", SaoPaulo, "2026-11-01T12:00:00Z", 4, calendar));
        // Without the holidays the same months fire a day earlier.
        Assert.Equal(["2026-11-06T06:00-03:00", "2026-12-07T06:00-03:00", "2027-01-07T06:00-03:00"],
            Next("""{"monthly":{"businessDays":[5],"at":["06:00"]}}""", SaoPaulo, "2026-11-01T12:00:00Z", 3, FakeCalendars.Weekdays("cal-none")));
    }

    [Fact]
    public void CA_022_1_the_last_business_day_of_the_month()
    {
        var calendar = FakeCalendars.Weekdays("cal-br", "2026-12-24", "2026-12-25", "2026-12-31");
        Assert.Equal(["2026-11-30T18:00-03:00", "2026-12-30T18:00-03:00", "2027-01-29T18:00-03:00"],
            Next("""{"monthly":{"businessDays":[-1],"at":["18:00"]}}""", SaoPaulo, "2026-11-05T12:00:00Z", 3, calendar));
    }

    [Fact]
    public void CA_022_1_only_business_days_leaves_the_other_days_out_without_records()
    {
        // Friday 2026-11-06 10:00 local; Tuesday 2026-11-10 is a holiday.
        var calculator = new FireCalculator(Rule("""{"daily":{"at":["09:00"]},"businessDaysOnly":true}"""), SaoPaulo, FakeCalendars.Weekdays("cal", "2026-11-10"));
        var occurrences = calculator.Occurrences(DateTimeOffset.Parse("2026-11-06T13:00:00Z", CultureInfo.InvariantCulture)).Take(3).ToList();
        Assert.Equal(["2026-11-09T09:00-03:00", "2026-11-11T09:00-03:00", "2026-11-12T09:00-03:00"], occurrences.Select(o => Local(o.At)));
        Assert.DoesNotContain(occurrences, o => o.Skipped);
    }

    [Fact]
    public void CA_022_2_skip_records_the_fire_on_a_non_business_day_and_fires_the_next_one()
    {
        // The 15th of November 2026 is a Sunday.
        var calculator = new FireCalculator(Rule("""{"monthly":{"days":[15],"at":["10:00"]}}"""), SaoPaulo, FakeCalendars.Weekdays("cal"), NonBusinessDayPolicy.Skip);
        var start = DateTimeOffset.Parse("2026-11-01T12:00:00Z", CultureInfo.InvariantCulture);
        var occurrences = calculator.Occurrences(start).Take(2).ToList();
        Assert.Equal([("2026-11-15T10:00-03:00", true), ("2026-12-15T10:00-03:00", false)], occurrences.Select(o => (Local(o.At), o.Skipped)));
        Assert.Equal("2026-12-15T10:00-03:00", Local(calculator.Next(start)!.Value));
    }

    [Fact]
    public void CA_022_2_previous_moves_the_fire_to_the_business_day_before()
    {
        // Sunday the 15th moves to Friday the 13th; with the 13th a holiday, to Thursday the 12th.
        Assert.Equal(["2026-11-13T10:00-03:00", "2026-12-15T10:00-03:00"],
            Next("""{"monthly":{"days":[15],"at":["10:00"]}}""", SaoPaulo, "2026-11-01T12:00:00Z", 2, FakeCalendars.Weekdays("cal"), NonBusinessDayPolicy.Previous));
        Assert.Equal(["2026-11-12T10:00-03:00"],
            Next("""{"monthly":{"days":[15],"at":["10:00"]}}""", SaoPaulo, "2026-11-01T12:00:00Z", 1, FakeCalendars.Weekdays("cal", "2026-11-13"), NonBusinessDayPolicy.Previous));
    }

    [Fact]
    public void CA_022_2_next_moves_the_fire_to_the_business_day_after_and_a_moved_fire_on_an_existing_one_is_one_fire()
    {
        Assert.Equal(["2026-11-16T10:00-03:00", "2026-12-15T10:00-03:00"],
            Next("""{"monthly":{"days":[15],"at":["10:00"]}}""", SaoPaulo, "2026-11-01T12:00:00Z", 2, FakeCalendars.Weekdays("cal"), NonBusinessDayPolicy.Next));
        // Daily: Saturday's and Sunday's 09:00 move to Monday 09:00, which fires once.
        Assert.Equal(["2026-11-09T09:00-03:00", "2026-11-10T09:00-03:00"],
            Next("""{"daily":{"at":["09:00"]}}""", SaoPaulo, "2026-11-06T13:00:00Z", 2, FakeCalendars.Weekdays("cal"), NonBusinessDayPolicy.Next));
    }

    [Fact]
    public void RF_007_the_calculator_needs_a_known_zone_and_a_calendar_for_business_days()
    {
        Assert.Throws<ArgumentException>(() => new FireCalculator(Rule("""{"daily":{"at":["09:00"]}}"""), "America/Nowhere"));
        Assert.Throws<ArgumentException>(() => new FireCalculator(Rule("""{"monthly":{"businessDays":[1],"at":["09:00"]}}"""), SaoPaulo));
        Assert.False(ScheduleTimeZones.IsKnown("Not/AZone"));
        Assert.True(ScheduleTimeZones.IsKnown(SaoPaulo));
        Assert.NotEmpty(ScheduleTimeZones.DatabaseVersion);
        // A rule that never matches ends the search instead of looping.
        Assert.Empty(Next("""{"cron":"0 0 31 2 *"}""", SaoPaulo, "2026-11-05T12:00:00Z", 1));
        Assert.Equal("2026-11-05T09:00:00-03:00", ScheduleTimeZones.Local(DateTimeOffset.Parse("2026-11-05T12:00:00Z", CultureInfo.InvariantCulture), SaoPaulo)
            .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture));
        Assert.NotNull(JsonNode.Parse("""{"daily":{"at":["09:00"]}}"""));
    }
}
