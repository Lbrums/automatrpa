using System.Globalization;
using System.Text;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Configuration;

/// <summary>A holiday of a calendar (RF-022, Data model <c>calendar_holidays</c>).</summary>
/// <param name="Date">Its date, a local date.</param>
/// <param name="Name">Its name, shown to people.</param>
public sealed record CalendarHoliday(DateOnly Date, string Name);

/// <summary>A calendar as the routes show it, with its holidays in date order.</summary>
/// <param name="Id">The calendar id.</param>
/// <param name="EnvironmentId">The environment that owns it.</param>
/// <param name="Name">Its name, unique in the environment, as flows and schedules name it.</param>
/// <param name="BusinessDays">The business days of the week, Monday in bit 0 and Sunday in bit 6.</param>
/// <param name="UpdatedAt">The last change, in Unix milliseconds.</param>
/// <param name="Version">Grows at every change to the calendar or to its holidays.</param>
/// <param name="Holidays">The holidays, by date.</param>
public sealed record CalendarDetails(string Id, string EnvironmentId, string Name, int BusinessDays, long UpdatedAt, long Version, IReadOnlyList<CalendarHoliday> Holidays)
{
    /// <summary>The calendar as schedules and expressions ask it (<see cref="BusinessCalendar"/>).</summary>
    public BusinessCalendar ToBusinessCalendar() => new(Id, EnvironmentId, Name, BusinessDays, Holidays.Select(h => h.Date).ToHashSet(), Version);
}

/// <summary>The outcome of a calendar write.</summary>
public enum CalendarOutcome
{
    /// <summary>The change was made.</summary>
    Done,

    /// <summary>No calendar with that id.</summary>
    NotFound,

    /// <summary>The expected version is not the current one.</summary>
    Stale,

    /// <summary>The environment has a calendar with that name.</summary>
    NameTaken,

    /// <summary>A schedule uses the calendar, so it is not deleted.</summary>
    InUse,

    /// <summary>The change would leave the calendar with more than <see cref="Calendars.MaxHolidays"/> holidays.</summary>
    TooManyHolidays,
}

/// <summary>The result of a calendar write, with the counts the audit records (RF-020).</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Calendar">The calendar after the change, when it was made (null after a deletion).</param>
/// <param name="Added">Holidays added.</param>
/// <param name="Updated">Holidays whose name changed.</param>
/// <param name="Removed">Holidays removed.</param>
/// <param name="Kept">Holidays given that were already there and stayed as they were.</param>
public sealed record CalendarWrite(CalendarOutcome Outcome, CalendarDetails? Calendar = null, int Added = 0, int Updated = 0, int Removed = 0, int Kept = 0);

/// <summary><see cref="IBusinessCalendars"/> and the administration of the calendars of an environment over
/// <c>calendars</c> and <c>calendar_holidays</c> (RF-022). Every change raises <c>calendars.version</c>. Reads and
/// writes in the caller's shared transaction when one is open; the caller audits a write in that transaction
/// (RF-020). Values are validated by <see cref="CalendarRules"/> before they reach this class.</summary>
public sealed class Calendars(SqliteConnection connection, TimeProvider clock) : IBusinessCalendars
{
    /// <summary>The most holidays one calendar keeps: two centuries of national holidays fit.</summary>
    public const int MaxHolidays = 5000;

    /// <inheritdoc />
    public BusinessCalendar? Find(string environmentId, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentNullException.ThrowIfNull(name);
        return Read("environment_id = @env AND name = @name", ("@env", environmentId), ("@name", name)).FirstOrDefault()?.ToBusinessCalendar();
    }

    /// <inheritdoc />
    public BusinessCalendar? ById(string calendarId) => Get(calendarId)?.ToBusinessCalendar();

    /// <summary>The calendars of an environment, by name.</summary>
    public IReadOnlyList<CalendarDetails> List(string environmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        return Read("environment_id = @env", ("@env", environmentId));
    }

    /// <summary>One calendar, or null.</summary>
    public CalendarDetails? Get(string calendarId)
    {
        ArgumentNullException.ThrowIfNull(calendarId);
        return Read("id = @id", ("@id", calendarId)).FirstOrDefault();
    }

    /// <summary>Creates a calendar with its holidays.</summary>
    public CalendarWrite Create(string environmentId, string name, int businessDays, IReadOnlyList<CalendarHoliday>? holidays = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        CheckDays(businessDays);
        holidays ??= [];
        if (holidays.Count > MaxHolidays)
        {
            return new CalendarWrite(CalendarOutcome.TooManyHolidays);
        }

        if (Taken(environmentId, name, null))
        {
            return new CalendarWrite(CalendarOutcome.NameTaken);
        }

        var id = Guid.NewGuid().ToString();
        Execute("""
            INSERT INTO calendars (id, environment_id, name, business_days, updated_at) VALUES (@id, @env, @name, @days, @at);
            """, ("@id", id), ("@env", environmentId), ("@name", name), ("@days", businessDays), ("@at", Now()));
        foreach (var holiday in holidays)
        {
            Insert(id, holiday);
        }

        return new CalendarWrite(CalendarOutcome.Done, Get(id), Added: holidays.Count);
    }

    /// <summary>Renames a calendar and sets its business days of the week.</summary>
    public CalendarWrite Update(string calendarId, string name, int businessDays, long? expected = null)
    {
        CheckDays(businessDays);
        if (Current(calendarId, expected) is { } refused)
        {
            return refused;
        }

        var current = Get(calendarId)!;
        if (Taken(current.EnvironmentId, name, calendarId))
        {
            return new CalendarWrite(CalendarOutcome.NameTaken);
        }

        Execute("UPDATE calendars SET name = @name, business_days = @days WHERE id = @id;", ("@id", calendarId), ("@name", name), ("@days", businessDays));
        return Changed(calendarId);
    }

    /// <summary>Replaces the holidays of a calendar with <paramref name="holidays"/>.</summary>
    public CalendarWrite ReplaceHolidays(string calendarId, IReadOnlyList<CalendarHoliday> holidays, long? expected = null)
    {
        ArgumentNullException.ThrowIfNull(holidays);
        if (Current(calendarId, expected) is { } refused)
        {
            return refused;
        }

        if (holidays.Count > MaxHolidays)
        {
            return new CalendarWrite(CalendarOutcome.TooManyHolidays);
        }

        var before = Get(calendarId)!.Holidays.ToDictionary(h => h.Date, h => h.Name);
        var after = holidays.ToDictionary(h => h.Date, h => h.Name);
        Execute("DELETE FROM calendar_holidays WHERE calendar_id = @id;", ("@id", calendarId));
        foreach (var holiday in holidays)
        {
            Insert(calendarId, holiday);
        }

        var added = after.Keys.Count(d => !before.ContainsKey(d));
        var updated = after.Count(h => before.TryGetValue(h.Key, out var name) && name != h.Value);
        return Changed(calendarId, added, updated, before.Keys.Count(d => !after.ContainsKey(d)), after.Count - added - updated);
    }

    /// <summary>Adds <paramref name="holidays"/> to a calendar. A date it already has takes the given name when
    /// <paramref name="overwrite"/> (an import), or stays as it is (the national seed).</summary>
    public CalendarWrite MergeHolidays(string calendarId, IReadOnlyList<CalendarHoliday> holidays, bool overwrite, long? expected = null)
    {
        ArgumentNullException.ThrowIfNull(holidays);
        if (Current(calendarId, expected) is { } refused)
        {
            return refused;
        }

        var before = Get(calendarId)!.Holidays.ToDictionary(h => h.Date, h => h.Name);
        var added = holidays.Where(h => !before.ContainsKey(h.Date)).ToList();
        if (before.Count + added.Count > MaxHolidays)
        {
            return new CalendarWrite(CalendarOutcome.TooManyHolidays);
        }

        var renamed = overwrite ? holidays.Where(h => before.TryGetValue(h.Date, out var name) && name != h.Name).ToList() : [];
        foreach (var holiday in added)
        {
            Insert(calendarId, holiday);
        }

        foreach (var holiday in renamed)
        {
            Execute("UPDATE calendar_holidays SET name = @name WHERE calendar_id = @id AND holiday_date = @date;",
                ("@id", calendarId), ("@date", Text(holiday.Date)), ("@name", holiday.Name));
        }

        return Changed(calendarId, added.Count, renamed.Count, 0, holidays.Count - added.Count - renamed.Count);
    }

    /// <summary>Removes the holidays of <paramref name="dates"/> from a calendar; dates it does not have are
    /// ignored.</summary>
    public CalendarWrite RemoveHolidays(string calendarId, IReadOnlyCollection<DateOnly> dates, long? expected = null)
    {
        ArgumentNullException.ThrowIfNull(dates);
        if (Current(calendarId, expected) is { } refused)
        {
            return refused;
        }

        var removed = 0;
        foreach (var date in dates.Distinct())
        {
            removed += Execute("DELETE FROM calendar_holidays WHERE calendar_id = @id AND holiday_date = @date;", ("@id", calendarId), ("@date", Text(date)));
        }

        return Changed(calendarId, removed: removed);
    }

    /// <summary>Deletes a calendar and its holidays; refused while a schedule uses it (the foreign key of
    /// <c>schedules.calendar_id</c>, so this module never reads the schedules).</summary>
    public CalendarWrite Delete(string calendarId, long? expected = null)
    {
        if (Current(calendarId, expected) is { } refused)
        {
            return refused;
        }

        var holidays = Get(calendarId)!.Holidays.Count;
        try
        {
            Execute("DELETE FROM calendars WHERE id = @id;", ("@id", calendarId));
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            // SQLITE_CONSTRAINT (foreign key): the failed statement changed nothing, and the transaction goes on.
            return new CalendarWrite(CalendarOutcome.InUse);
        }

        return new CalendarWrite(CalendarOutcome.Done, Removed: holidays);
    }

    /// <summary>Null when the calendar exists at the expected version, otherwise the refusal.</summary>
    private CalendarWrite? Current(string calendarId, long? expected)
    {
        ArgumentNullException.ThrowIfNull(calendarId);
        using var command = Command("SELECT version FROM calendars WHERE id = @id;", ("@id", calendarId));
        return command.ExecuteScalar() switch
        {
            null => new CalendarWrite(CalendarOutcome.NotFound),
            long version when expected is { } wanted && wanted != version => new CalendarWrite(CalendarOutcome.Stale),
            _ => null,
        };
    }

    /// <summary>Raises the version and the change time of a changed calendar.</summary>
    private CalendarWrite Changed(string calendarId, int added = 0, int updated = 0, int removed = 0, int kept = 0)
    {
        Execute("UPDATE calendars SET version = version + 1, updated_at = @at WHERE id = @id;", ("@id", calendarId), ("@at", Now()));
        return new CalendarWrite(CalendarOutcome.Done, Get(calendarId), added, updated, removed, kept);
    }

    private bool Taken(string environmentId, string name, string? except)
    {
        using var command = Command("SELECT count(*) FROM calendars WHERE environment_id = @env AND name = @name AND id IS NOT @except;",
            ("@env", environmentId), ("@name", name), ("@except", except));
        return (long)command.ExecuteScalar()! > 0;
    }

    private void Insert(string calendarId, CalendarHoliday holiday) =>
        Execute("INSERT INTO calendar_holidays (calendar_id, holiday_date, name) VALUES (@id, @date, @name);",
            ("@id", calendarId), ("@date", Text(holiday.Date)), ("@name", holiday.Name));

    private List<CalendarDetails> Read(string where, params (string Name, object? Value)[] parameters)
    {
        var found = new List<(string Id, string Env, string Name, int Days, long At, long Version)>();
        using (var command = Command($"SELECT id, environment_id, name, business_days, updated_at, version FROM calendars WHERE {where} ORDER BY name;", parameters))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                found.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetInt64(4), reader.GetInt64(5)));
            }
        }

        return [.. found.Select(c => new CalendarDetails(c.Id, c.Env, c.Name, c.Days, c.At, c.Version, Holidays(c.Id)))];
    }

    private List<CalendarHoliday> Holidays(string calendarId)
    {
        using var command = Command("SELECT holiday_date, name FROM calendar_holidays WHERE calendar_id = @id ORDER BY holiday_date;", ("@id", calendarId));
        using var reader = command.ExecuteReader();
        var list = new List<CalendarHoliday>();
        while (reader.Read())
        {
            list.Add(new CalendarHoliday(DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture), reader.GetString(1)));
        }

        return list;
    }

    private static void CheckDays(int businessDays) => ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)businessDays, 127u, nameof(businessDays));

    private static string Text(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private long Now() => clock.GetUtcNow().ToUnixTimeMilliseconds();

    private int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        return command.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }
}

/// <summary>Why a calendar value or an import file is refused (RF-022). The platform writes the message (RNF-017).</summary>
public enum CalendarProblem
{
    /// <summary>A line is not <c>YYYY-MM-DD;name</c>.</summary>
    Syntax,

    /// <summary>Not a real date, or outside <see cref="CalendarRules.FirstYear"/> to <see cref="CalendarRules.LastYear"/>.</summary>
    Date,

    /// <summary>A holiday name that is empty, too long or has control characters.</summary>
    Name,

    /// <summary>The same date twice.</summary>
    Duplicate,

    /// <summary>The file is larger than <see cref="CalendarRules.MaxImportBytes"/>, or not UTF-8.</summary>
    Size,
}

/// <summary>One refusal of a holiday list or an import file.</summary>
/// <param name="Problem">The kind.</param>
/// <param name="Line">The 1-based line of the file, or the 1-based position in a list; 0 for the whole file.</param>
public sealed record CalendarIssue(CalendarProblem Problem, int Line);

/// <summary>The rules of calendar values (RF-022): names, holidays, the import file. Proposals of this delivery,
/// recorded as provisional until the maintainers confirm them.</summary>
public static class CalendarRules
{
    /// <summary>The first year a holiday may have.</summary>
    public const int FirstYear = 1900;

    /// <summary>The last year a holiday may have.</summary>
    public const int LastYear = 2199;

    /// <summary>The longest holiday name, in characters.</summary>
    public const int MaxHolidayName = 100;

    /// <summary>The largest import file, in bytes: about two thousand lines.</summary>
    public const int MaxImportBytes = 64 * 1024;

    /// <summary>Whether <paramref name="name"/> can name a calendar: 1 to 64 of lower-case letters, digits,
    /// <c>-</c>, <c>_</c> and <c>.</c>, starting with a letter or digit (flows write it as text, such as
    /// <c>br-national</c>).</summary>
    public static bool IsCalendarName(string? name) =>
        name is { Length: > 0 and <= 64 } && IsLowerOrDigit(name[0]) && name.All(c => IsLowerOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>Whether <paramref name="name"/> can name a holiday: 1 to <see cref="MaxHolidayName"/> characters
    /// after trimming, without control or bidirectional formatting characters (T-09).</summary>
    public static bool IsHolidayName(string? name) =>
        name is not null && name.Trim().Length is > 0 and <= MaxHolidayName &&
        !name.Any(c => char.IsControl(c) || c is >= '‪' and <= '‮' or >= '⁦' and <= '⁩');

    /// <summary>Whether <paramref name="date"/> is in the accepted years.</summary>
    public static bool IsHolidayDate(DateOnly date) => date.Year is >= FirstYear and <= LastYear;

    /// <summary>Parses a date written <c>YYYY-MM-DD</c>, strictly.</summary>
    public static bool TryParseDate(string? text, out DateOnly date)
    {
        date = default;
        return text is { Length: 10 } && text[4] == '-' && text[7] == '-' &&
            DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) && IsHolidayDate(date);
    }

    /// <summary>Checks a list of holidays: dates in range, valid names, no date twice. Returns the holidays with
    /// trimmed names in date order, or the first issue (its position in the list).</summary>
    public static (IReadOnlyList<CalendarHoliday>? Holidays, CalendarIssue? Issue) Check(IReadOnlyList<(string? Date, string? Name)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var seen = new HashSet<DateOnly>();
        var list = new List<CalendarHoliday>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var (dateText, name) = items[i];
            if (!TryParseDate(dateText, out var date))
            {
                return (null, new CalendarIssue(CalendarProblem.Date, i + 1));
            }

            if (!IsHolidayName(name))
            {
                return (null, new CalendarIssue(CalendarProblem.Name, i + 1));
            }

            if (!seen.Add(date))
            {
                return (null, new CalendarIssue(CalendarProblem.Duplicate, i + 1));
            }

            list.Add(new CalendarHoliday(date, name!.Trim()));
        }

        return ([.. list.OrderBy(h => h.Date)], null);
    }

    /// <summary>Parses an import file: UTF-8 (a byte order mark is allowed), one holiday per line written
    /// <c>YYYY-MM-DD;name</c>, lines ended by LF or CRLF; empty lines are ignored; no header and no quoting. The
    /// first problem refuses the whole file, with its line.</summary>
    public static (IReadOnlyList<CalendarHoliday>? Holidays, CalendarIssue? Issue) ParseImport(ReadOnlySpan<byte> file)
    {
        if (file.Length > MaxImportBytes)
        {
            return (null, new CalendarIssue(CalendarProblem.Size, 0));
        }

        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(file.StartsWith("﻿"u8) ? file[3..] : file);
        }
        catch (DecoderFallbackException)
        {
            return (null, new CalendarIssue(CalendarProblem.Size, 0));
        }

        var items = new List<(string? Date, string? Name)>();
        var lines = new List<int>();
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (line.Length == 0)
            {
                continue;
            }

            var separator = line.IndexOf(';', StringComparison.Ordinal);
            if (separator < 0)
            {
                return (null, new CalendarIssue(CalendarProblem.Syntax, number));
            }

            items.Add((line[..separator], line[(separator + 1)..]));
            lines.Add(number);
        }

        var (holidays, issue) = Check(items);
        return issue is null ? (holidays, null) : (null, issue with { Line = lines[issue.Line - 1] });
    }

    private static bool IsLowerOrDigit(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9');
}
