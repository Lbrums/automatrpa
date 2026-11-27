using AutomatRpa.Flow.Expressions;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Tests;

/// <summary>The business-calendar functions of the expressions (RF-022, ADR-005 "Extensões da plataforma"):
/// <c>calendar.is_business_day</c>, <c>calendar.next_business_day</c> and <c>calendar.previous_business_day</c>.
/// The checker accepts them without knowing the calendars (CA-001.3); the evaluator asks the calendars of the
/// run's environment, and an unknown calendar is a run-time error.</summary>
public sealed class CalendarExpressionTests
{
    /// <summary>A calendar "b3" with Monday to Friday and two holidays, in the shape the engine passes.</summary>
    private sealed class FakeCalendars : IExpressionCalendars
    {
        private static readonly HashSet<DateOnly> Holidays = [new(2026, 11, 20), new(2026, 12, 25)];

        private static bool Business(DateOnly day) => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !Holidays.Contains(day);

        public bool? IsBusinessDay(string calendar, DateOnly day) => calendar == "b3" ? Business(day) : null;

        public DateOnly? NextBusinessDay(string calendar, DateOnly day) => calendar == "b3" ? Step(day, 1) : null;

        public DateOnly? PreviousBusinessDay(string calendar, DateOnly day) => calendar == "b3" ? Step(day, -1) : null;

        private static DateOnly Step(DateOnly day, int direction)
        {
            do
            {
                day = day.AddDays(direction);
            }
            while (!Business(day));

            return day;
        }
    }

    private static readonly IExpressionEvaluator Evaluator = new CelExpressionEvaluator().WithCalendars(new FakeCalendars());

    private static readonly Dictionary<string, TypedValue> Context = new(StringComparer.Ordinal)
    {
        // Friday 2026-11-20 in São Paulo (Consciência Negra), 23:30 local: already Saturday in UTC.
        ["params.local"] = new(FlowType.DateTimeType, "2026-11-20T23:30:00-03:00[America/Sao_Paulo]"),
        // The same instant without a named zone: read in UTC, Saturday 2026-11-21.
        ["params.instant"] = new(FlowType.DateTimeType, "2026-11-21T02:30:00Z"),
        ["params.monday"] = new(FlowType.DateTimeType, "2026-11-23T10:00:00Z"),
    };

    private static readonly Dictionary<string, FlowType> Types = Context.ToDictionary(c => c.Key, c => c.Value.Type, StringComparer.Ordinal);

    private static string Json(IExpressionEvaluator evaluator, string source)
    {
        var result = evaluator.Evaluate(source, Context);
        Assert.True(result.Succeeded, $"{source}: {result.Problem}");
        return result.Value!.ToJsonString();
    }

    [Theory]
    [InlineData("calendar.is_business_day('br-national', params.local)", "bool")]
    [InlineData("calendar.is_business_day('br-national', params.local, 'America/Sao_Paulo')", "bool")]
    [InlineData("calendar.next_business_day('br-national', params.local)", "datetime")]
    [InlineData("calendar.previous_business_day('br-national', params.local, 'UTC')", "datetime")]
    [InlineData("calendar.is_business_day('x', params.local) && params.monday.getHours() < 18", "bool")]
    public void RF_022_the_checker_types_the_calendar_functions_without_knowing_the_calendars(string source, string type)
    {
        var check = new CelExpressionChecker().Check(source, Types);

        Assert.Empty(check.Issues);
        Assert.Equal((ResultKind.Known, type), (check.Kind, check.Type!.ToString()));
    }

    [Theory]
    [InlineData("calendar.is_business_day(params.local)")]
    [InlineData("calendar.is_business_day('b3', '2026-11-20')")]
    [InlineData("calendar.next_business_day('b3', params.local, 3)")]
    public void RF_022_the_checker_refuses_other_argument_types(string source)
    {
        var issue = Assert.Single(new CelExpressionChecker().Check(source, Types).Issues);

        Assert.Equal(ExpressionProblem.NoOverload, issue.Problem);
    }

    [Theory]
    // Read in the value's named zone, the date is the holiday; in UTC it is a Saturday; on Monday a business day.
    [InlineData("calendar.is_business_day('b3', params.local)", "false")]
    [InlineData("calendar.is_business_day('b3', params.instant)", "false")]
    [InlineData("calendar.is_business_day('b3', params.monday)", "true")]
    [InlineData("calendar.is_business_day('b3', params.instant, 'America/Sao_Paulo')", "false")]
    [InlineData("calendar.is_business_day('b3', params.monday, 'Pacific/Kiritimati')", "true")]
    public void RF_022_is_business_day_reads_the_local_date(string source, string expected)
    {
        Assert.Equal(expected, Json(Evaluator, source));
    }

    [Theory]
    // The start of the day in the zone the date was read in, keeping the named zone (RNF-007, DEC-92 item 6).
    [InlineData("calendar.next_business_day('b3', params.local)", "\"2026-11-23T00:00:00-03:00[America/Sao_Paulo]\"")]
    [InlineData("calendar.previous_business_day('b3', params.local)", "\"2026-11-19T00:00:00-03:00[America/Sao_Paulo]\"")]
    [InlineData("calendar.next_business_day('b3', params.instant)", "\"2026-11-23T00:00:00Z\"")]
    [InlineData("calendar.previous_business_day('b3', params.monday)", "\"2026-11-19T00:00:00Z\"")]
    [InlineData("calendar.next_business_day('b3', params.instant, 'America/Sao_Paulo')", "\"2026-11-23T00:00:00-03:00[America/Sao_Paulo]\"")]
    [InlineData("calendar.next_business_day('b3', params.local).getDayOfWeek('America/Sao_Paulo')", "1")]
    public void RF_022_next_and_previous_business_day_return_the_start_of_that_day(string source, string expected)
    {
        Assert.Equal(expected, Json(Evaluator, source));
    }

    [Theory]
    [InlineData("calendar.is_business_day('unknown', params.local)")]
    [InlineData("calendar.next_business_day('unknown', params.local)")]
    [InlineData("calendar.previous_business_day('unknown', params.local)")]
    [InlineData("calendar.is_business_day('b3', params.local, 'Not/AZone')")]
    public void RF_022_an_unknown_calendar_or_zone_is_a_run_time_error(string source)
    {
        Assert.Equal(EvaluationProblem.Error, Evaluator.Evaluate(source, Context).Problem);
    }

    [Fact]
    public void RF_022_without_calendars_every_calendar_call_is_a_run_time_error()
    {
        var plain = new CelExpressionEvaluator();

        Assert.Equal(EvaluationProblem.Error, plain.Evaluate("calendar.is_business_day('b3', params.monday)", Context).Problem);
        Assert.Equal("true", plain.Evaluate("params.monday.getHours() == 10", Context).Value!.ToJsonString());
        Assert.Throws<ArgumentNullException>(() => plain.WithCalendars(null!));
    }
}
