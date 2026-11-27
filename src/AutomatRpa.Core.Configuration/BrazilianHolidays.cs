namespace AutomatRpa.Core.Configuration;

/// <summary>The optional seed of Brazilian national holidays (RF-022, "semente opcional ... inclusive os móveis"):
/// a pure function of the year. State and municipal holidays are the company's (RF-022, provisional default).
/// <para>National holidays: the fixed ones of Lei 662/1949 with Lei 6.802/1980 and Lei 10.607/2002 (01-01, 04-21,
/// 05-01, 09-07, 10-12, 11-02, 11-15, 12-25), 11-20 from 2024 on (Lei 14.759/2023), and Good Friday, two days
/// before Easter Sunday (Gregorian computus). Carnival (Monday and Tuesday) and Corpus Christi are optional days
/// off ("ponto facultativo"), not national holidays: they come only when asked for (a proposal to confirm).</para>
/// <para>The names are data written into the calendar, in Portuguese, as the holidays are called in Brazil.</para></summary>
public static class BrazilianHolidays
{
    /// <summary>The first year of the seed: the fixed holidays are those of the law in force since 2002.</summary>
    public const int FirstYear = 2002;

    /// <summary>The last year of the seed (<see cref="CalendarRules.LastYear"/>).</summary>
    public const int LastYear = CalendarRules.LastYear;

    /// <summary>The most years one seed call writes.</summary>
    public const int MaxYears = 50;

    /// <summary>Easter Sunday of <paramref name="year"/> in the Gregorian calendar (the anonymous Gregorian
    /// algorithm, also known as Meeus/Jones/Butcher).</summary>
    public static DateOnly Easter(int year)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(year, 1583);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(year, 9999);
        var a = year % 19;
        var b = year / 100;
        var c = year % 100;
        var d = b / 4;
        var e = b % 4;
        var f = (b + 8) / 25;
        var g = (b - f + 1) / 3;
        var h = ((19 * a) + b - d - g + 15) % 30;
        var i = c / 4;
        var k = c % 4;
        var l = (32 + (2 * e) + (2 * i) - h - k) % 7;
        var m = (a + (11 * h) + (22 * l)) / 451;
        var month = (h + l - (7 * m) + 114) / 31;
        var day = ((h + l - (7 * m) + 114) % 31) + 1;
        return new DateOnly(year, month, day);
    }

    /// <summary>The national holidays of <paramref name="year"/>, in date order; with
    /// <paramref name="optionalDaysOff"/>, also Carnival Monday and Tuesday and Corpus Christi.</summary>
    public static IReadOnlyList<CalendarHoliday> Of(int year, bool optionalDaysOff = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(year, FirstYear);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(year, LastYear);
        var easter = Easter(year);
        var list = new List<CalendarHoliday>
        {
            new(new DateOnly(year, 1, 1), "Confraternização Universal"),
            new(easter.AddDays(-2), "Paixão de Cristo"),
            new(new DateOnly(year, 4, 21), "Tiradentes"),
            new(new DateOnly(year, 5, 1), "Dia Mundial do Trabalho"),
            new(new DateOnly(year, 9, 7), "Independência do Brasil"),
            new(new DateOnly(year, 10, 12), "Nossa Senhora Aparecida"),
            new(new DateOnly(year, 11, 2), "Finados"),
            new(new DateOnly(year, 11, 15), "Proclamação da República"),
            new(new DateOnly(year, 12, 25), "Natal"),
        };
        if (year >= 2024)
        {
            list.Add(new CalendarHoliday(new DateOnly(year, 11, 20), "Dia Nacional de Zumbi e da Consciência Negra"));
        }

        if (optionalDaysOff)
        {
            list.Add(new CalendarHoliday(easter.AddDays(-48), "Carnaval"));
            list.Add(new CalendarHoliday(easter.AddDays(-47), "Carnaval"));
            list.Add(new CalendarHoliday(easter.AddDays(60), "Corpus Christi"));
        }

        // Good Friday falls on Tiradentes when Easter is on April 23 (2079, for example): one holiday, both names.
        return [.. list.GroupBy(h => h.Date).OrderBy(g => g.Key).Select(g => new CalendarHoliday(g.Key, string.Join(" / ", g.Select(h => h.Name))))];
    }

    /// <summary>The national holidays of the years <paramref name="from"/> to <paramref name="to"/>, both included,
    /// as <see cref="Of"/>.</summary>
    public static IReadOnlyList<CalendarHoliday> Range(int from, int to, bool optionalDaysOff = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(to, from);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(to - from + 1, MaxYears);
        return [.. Enumerable.Range(from, to - from + 1).SelectMany(y => Of(y, optionalDaysOff))];
    }
}
