using AutomatRpa.Abstractions.Environments;

namespace AutomatRpa.Core.Configuration.Tests;

/// <summary>The optional seed of Brazilian national holidays (RF-022, CA-022.3) and the business-day arithmetic of
/// <see cref="BusinessCalendar"/> that schedules (RF-007) and expressions use.</summary>
public sealed class BrazilianHolidaysTests
{
    /// <summary>Easter Sunday of twelve years, written here from the published church calendars, not computed.</summary>
    public static TheoryData<int, string, string, string, string> MovingHolidays => new()
    {
        // year, Easter Sunday, Good Friday, Carnival Tuesday, Corpus Christi
        { 2020, "2020-04-12", "2020-04-10", "2020-02-25", "2020-06-11" },
        { 2021, "2021-04-04", "2021-04-02", "2021-02-16", "2021-06-03" },
        { 2022, "2022-04-17", "2022-04-15", "2022-03-01", "2022-06-16" },
        { 2023, "2023-04-09", "2023-04-07", "2023-02-21", "2023-06-08" },
        { 2024, "2024-03-31", "2024-03-29", "2024-02-13", "2024-05-30" },
        { 2025, "2025-04-20", "2025-04-18", "2025-03-04", "2025-06-19" },
        { 2026, "2026-04-05", "2026-04-03", "2026-02-17", "2026-06-04" },
        { 2027, "2027-03-28", "2027-03-26", "2027-02-09", "2027-05-27" },
        { 2028, "2028-04-16", "2028-04-14", "2028-02-29", "2028-06-15" },
        { 2029, "2029-04-01", "2029-03-30", "2029-02-13", "2029-05-31" },
        { 2030, "2030-04-21", "2030-04-19", "2030-03-05", "2030-06-20" },
        { 2031, "2031-04-13", "2031-04-11", "2031-02-25", "2031-06-12" },
    };

    private static DateOnly D(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [MemberData(nameof(MovingHolidays))]
    public void CA_022_3_the_national_seed_computes_the_moving_holidays_of_twelve_years(int year, string easter, string goodFriday, string carnival, string corpusChristi)
    {
        Assert.Equal(D(easter), BrazilianHolidays.Easter(year));

        var national = BrazilianHolidays.Of(year);
        Assert.Equal("Paixão de Cristo", national.Single(h => h.Date == D(goodFriday)).Name);
        // Carnival and Corpus Christi are optional days off, not national holidays: only when asked for.
        Assert.DoesNotContain(national, h => h.Date == D(carnival) || h.Date == D(carnival).AddDays(-1) || h.Date == D(corpusChristi));

        var withOptional = BrazilianHolidays.Of(year, optionalDaysOff: true);
        Assert.Equal(national.Count + 3, withOptional.Count);
        Assert.Equal("Carnaval", withOptional.Single(h => h.Date == D(carnival)).Name);
        Assert.Equal("Carnaval", withOptional.Single(h => h.Date == D(carnival).AddDays(-1)).Name);
        Assert.Equal("Corpus Christi", withOptional.Single(h => h.Date == D(corpusChristi)).Name);
        Assert.Equal(DayOfWeek.Friday, D(goodFriday).DayOfWeek);
        Assert.Equal(DayOfWeek.Tuesday, D(carnival).DayOfWeek);
        Assert.Equal(DayOfWeek.Thursday, D(corpusChristi).DayOfWeek);
    }

    [Fact]
    public void CA_022_3_the_fixed_national_holidays_and_black_consciousness_day_from_2024()
    {
        Assert.Equal(
            ["01-01", "04-03", "04-21", "05-01", "09-07", "10-12", "11-02", "11-15", "11-20", "12-25"],
            BrazilianHolidays.Of(2026).Select(h => h.Date.ToString("MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
        // Lei 14.759/2023: November 20 is a national holiday from 2024 on.
        Assert.DoesNotContain(BrazilianHolidays.Of(2023), h => h.Date == new DateOnly(2023, 11, 20));
        Assert.Contains(BrazilianHolidays.Of(2024), h => h.Date == new DateOnly(2024, 11, 20));
        Assert.Equal(9, BrazilianHolidays.Of(2023).Count);
    }

    [Fact]
    public void CA_022_3_good_friday_on_tiradentes_is_one_holiday_with_both_names()
    {
        // Easter on April 23, 2079: Good Friday is April 21.
        Assert.Equal(new DateOnly(2079, 4, 23), BrazilianHolidays.Easter(2079));
        var holidays = BrazilianHolidays.Of(2079);
        Assert.Equal("Paixão de Cristo / Tiradentes", holidays.Single(h => h.Date == new DateOnly(2079, 4, 21)).Name);
        Assert.Equal(9, holidays.Count);
        Assert.Equal(holidays.Count, holidays.Select(h => h.Date).Distinct().Count());
    }

    [Fact]
    public void RF_022_a_seed_range_is_bounded()
    {
        var range = BrazilianHolidays.Range(2025, 2026);
        Assert.Equal(BrazilianHolidays.Of(2025).Concat(BrazilianHolidays.Of(2026)), range);
        Assert.Equal(BrazilianHolidays.MaxYears, BrazilianHolidays.Range(2100, 2149).Select(h => h.Date.Year).Distinct().Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => BrazilianHolidays.Range(2026, 2025));
        Assert.Throws<ArgumentOutOfRangeException>(() => BrazilianHolidays.Range(2100, 2150));
        Assert.Throws<ArgumentOutOfRangeException>(() => BrazilianHolidays.Of(BrazilianHolidays.FirstYear - 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => BrazilianHolidays.Of(BrazilianHolidays.LastYear + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => BrazilianHolidays.Easter(1582));
        Assert.All(BrazilianHolidays.Range(2150, 2199, optionalDaysOff: true), h => Assert.True(CalendarRules.IsHolidayDate(h.Date) && CalendarRules.IsHolidayName(h.Name)));
    }

    [Fact]
    public void RF_022_the_nth_business_day_skips_holidays_at_the_start_of_the_month()
    {
        // January 2027: Friday the 1st is a holiday, so the 5th business day is Friday the 8th (the case of CA-022.1).
        var calendar = new BusinessCalendar("c", "e", "br", BusinessCalendar.Weekdays, BrazilianHolidays.Of(2027).Select(h => h.Date).ToHashSet());

        Assert.Equal(new DateOnly(2027, 1, 4), calendar.NthBusinessDay(2027, 1, 1));
        Assert.Equal(new DateOnly(2027, 1, 8), calendar.NthBusinessDay(2027, 1, 5));
        Assert.Equal(new DateOnly(2027, 1, 29), calendar.NthBusinessDay(2027, 1, -1));
        // December 2027: Christmas is a Saturday; the last business day is Friday the 31st.
        Assert.Equal(new DateOnly(2027, 12, 31), calendar.NthBusinessDay(2027, 12, -1));
        Assert.Null(calendar.NthBusinessDay(2027, 1, 0));
        Assert.Null(calendar.NthBusinessDay(2027, 1, 21));
        Assert.Equal(new DateOnly(2027, 1, 29), calendar.NthBusinessDay(2027, 1, 20));
        Assert.Equal(new DateOnly(2027, 1, 4), calendar.NthBusinessDay(2027, 1, -20));
    }

    [Fact]
    public void RF_022_next_and_previous_business_day_cross_weekends_and_holidays()
    {
        var calendar = new BusinessCalendar("c", "e", "br", BusinessCalendar.Weekdays, BrazilianHolidays.Of(2026).Select(h => h.Date).ToHashSet());

        // Good Friday 2026-04-03, then a weekend.
        Assert.Equal(new DateOnly(2026, 4, 6), calendar.Next(new DateOnly(2026, 4, 2)));
        Assert.Equal(new DateOnly(2026, 4, 2), calendar.Previous(new DateOnly(2026, 4, 6)));
        // Friday November 20 (Black Consciousness Day): Thursday the 19th is the previous business day.
        Assert.False(calendar.IsBusinessDay(new DateOnly(2026, 11, 20)));
        Assert.Equal(new DateOnly(2026, 11, 19), calendar.Previous(new DateOnly(2026, 11, 21)));
        Assert.True(calendar.IsBusinessDay(new DateOnly(2026, 11, 27)));
    }

    [Fact]
    public void RF_022_a_calendar_without_business_days_answers_none()
    {
        var none = new BusinessCalendar("c", "e", "closed", 0, new HashSet<DateOnly>());
        var sundays = new BusinessCalendar("c", "e", "sundays", 0b100_0000, new HashSet<DateOnly>());

        Assert.False(none.IsBusinessDay(new DateOnly(2026, 11, 23)));
        Assert.Null(none.Next(new DateOnly(2026, 11, 23)));
        Assert.Null(none.Previous(new DateOnly(2026, 11, 23)));
        Assert.Null(none.NthBusinessDay(2026, 11, 1));
        Assert.Equal(new DateOnly(2026, 11, 29), sundays.Next(new DateOnly(2026, 11, 23)));
        Assert.Equal(new DateOnly(2026, 11, 29), sundays.NthBusinessDay(2026, 11, -1));
        // At the ends of the calendar there is nothing after or before.
        Assert.Null(sundays.Next(DateOnly.MaxValue));
        Assert.Null(sundays.Previous(DateOnly.MinValue));
    }
}
