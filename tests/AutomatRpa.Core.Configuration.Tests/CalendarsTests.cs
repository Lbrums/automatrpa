using System.Text;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Configuration.Tests;

/// <summary>A migrated platform database in its own directory with two environments, a folder and a flow (for a
/// schedule that uses a calendar). Ids are obviously fake.</summary>
internal sealed class CalendarDatabase : IDisposable
{
    private readonly string directory;

    public CalendarDatabase()
    {
        directory = Directory.CreateTempSubdirectory("arp-configuration-").FullName;
        var path = Path.Combine(directory, "platform.db");
        new Migrator(Clock).Migrate(path, PlatformMigrations.All);
        Connection = PlatformDatabase.Open(path);
        using var command = Connection.CreateCommand();
        command.CommandText = """
            INSERT INTO environments (id, kind, name) VALUES ('env-dev', 'development', 'dev'), ('env-prod', 'production', 'prod');
            INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder-dev', 'env-dev', 'dev', 0);
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('flow-dev', 'env-dev', 'folder-dev', 'sample', 'tester', 0);
            """;
        command.ExecuteNonQuery();
        Calendars = new Calendars(Connection, Clock);
    }

    public MovingClock Clock { get; } = new(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));

    public SqliteConnection Connection { get; }

    public Calendars Calendars { get; }

    public void Schedule(string calendarId)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = """
            INSERT INTO schedules (id, environment_id, flow_id, name, recurrence, time_zone, calendar_id, created_by, created_at, updated_at)
            VALUES ('schedule-1', 'env-dev', 'flow-dev', 'daily', '{}', 'America/Sao_Paulo', @calendar, 'tester', 0, 0);
            """;
        command.Parameters.AddWithValue("@calendar", calendarId);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        Connection.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort on Windows if an antivirus still holds the file.
        }
    }
}

/// <summary>A clock the test moves (Test strategy, section 8).</summary>
internal sealed class MovingClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>The calendars of an environment and their holidays (RF-022, Data model <c>calendars</c> and
/// <c>calendar_holidays</c>): every change raises the version; reads through <see cref="IBusinessCalendars"/>.</summary>
public sealed class CalendarsTests : IDisposable
{
    private static readonly CalendarHoliday Christmas = new(new DateOnly(2026, 12, 25), "Natal");
    private static readonly CalendarHoliday NewYear = new(new DateOnly(2027, 1, 1), "Confraternização Universal");

    private readonly CalendarDatabase db = new();

    public void Dispose() => db.Dispose();

    [Fact]
    public void RF_022_a_calendar_is_created_read_by_name_and_id_and_is_of_its_environment()
    {
        var created = db.Calendars.Create("env-dev", "br-national", BusinessCalendar.Weekdays, [NewYear, Christmas]);

        Assert.Equal((CalendarOutcome.Done, 2, 1L), (created.Outcome, created.Added, created.Calendar!.Version));
        Assert.Equal([Christmas, NewYear], created.Calendar.Holidays);
        Assert.Equal(db.Clock.Now.ToUnixTimeMilliseconds(), created.Calendar.UpdatedAt);
        // Read through the contract the scheduler and the engine use.
        var found = ((IBusinessCalendars)db.Calendars).Find("env-dev", "br-national")!;
        Assert.Equal((created.Calendar.Id, "env-dev", BusinessCalendar.Weekdays, 1L), (found.Id, found.EnvironmentId, found.BusinessDays, found.Version));
        Assert.False(found.IsBusinessDay(Christmas.Date));
        Assert.Equal(found.Name, ((IBusinessCalendars)db.Calendars).ById(found.Id)!.Name);
        Assert.Null(((IBusinessCalendars)db.Calendars).Find("env-prod", "br-national"));
        Assert.Null(((IBusinessCalendars)db.Calendars).ById("missing"));
        Assert.Empty(db.Calendars.List("env-prod"));

        // The name is unique in its environment only.
        Assert.Equal(CalendarOutcome.NameTaken, db.Calendars.Create("env-dev", "br-national", 0).Outcome);
        Assert.Equal(CalendarOutcome.Done, db.Calendars.Create("env-prod", "br-national", 0).Outcome);
        Assert.Equal(["br-national"], db.Calendars.List("env-dev").Select(c => c.Name));
        Assert.Throws<ArgumentOutOfRangeException>(() => db.Calendars.Create("env-dev", "x", 128));
    }

    [Fact]
    public void RF_022_every_change_raises_the_version_and_a_stale_version_changes_nothing()
    {
        var id = db.Calendars.Create("env-dev", "b3", BusinessCalendar.Weekdays).Calendar!.Id;

        db.Clock.Now = db.Clock.Now.AddMinutes(1);
        var renamed = db.Calendars.Update(id, "b3-trading", 0b011_1111, expected: 1);
        Assert.Equal((CalendarOutcome.Done, "b3-trading", 0b011_1111, 2L), (renamed.Outcome, renamed.Calendar!.Name, renamed.Calendar.BusinessDays, renamed.Calendar.Version));
        Assert.Equal(db.Clock.Now.ToUnixTimeMilliseconds(), renamed.Calendar.UpdatedAt);

        Assert.Equal(CalendarOutcome.Stale, db.Calendars.Update(id, "other", 0, expected: 1).Outcome);
        Assert.Equal(CalendarOutcome.Stale, db.Calendars.ReplaceHolidays(id, [Christmas], expected: 1).Outcome);
        Assert.Equal(CalendarOutcome.Stale, db.Calendars.MergeHolidays(id, [Christmas], true, expected: 1).Outcome);
        Assert.Equal(CalendarOutcome.Stale, db.Calendars.RemoveHolidays(id, [Christmas.Date], expected: 1).Outcome);
        Assert.Equal(CalendarOutcome.Stale, db.Calendars.Delete(id, expected: 1).Outcome);
        Assert.Equal(2L, db.Calendars.Get(id)!.Version);

        Assert.Equal(3L, db.Calendars.ReplaceHolidays(id, [Christmas], expected: 2).Calendar!.Version);
        Assert.Equal(4L, db.Calendars.MergeHolidays(id, [NewYear], overwrite: false).Calendar!.Version);
        Assert.Equal(5L, db.Calendars.RemoveHolidays(id, [NewYear.Date]).Calendar!.Version);
        Assert.Equal(5L, db.Calendars.Find("env-dev", "b3-trading")!.Version);

        foreach (var missing in new[]
        {
            db.Calendars.Update("missing", "x", 0), db.Calendars.ReplaceHolidays("missing", []), db.Calendars.MergeHolidays("missing", [], true),
            db.Calendars.RemoveHolidays("missing", []), db.Calendars.Delete("missing"),
        })
        {
            Assert.Equal(CalendarOutcome.NotFound, missing.Outcome);
        }
    }

    [Fact]
    public void RF_022_a_rename_to_a_name_of_the_environment_is_refused()
    {
        db.Calendars.Create("env-dev", "first", 0);
        var second = db.Calendars.Create("env-dev", "second", 0).Calendar!;

        Assert.Equal(CalendarOutcome.NameTaken, db.Calendars.Update(second.Id, "first", 0).Outcome);
        Assert.Equal(CalendarOutcome.Done, db.Calendars.Update(second.Id, "second", 1).Outcome);
    }

    [Fact]
    public void RF_022_replace_merge_and_remove_count_what_they_changed()
    {
        var id = db.Calendars.Create("env-dev", "b3", BusinessCalendar.Weekdays, [Christmas, NewYear]).Calendar!.Id;
        var carnival = new CalendarHoliday(new DateOnly(2027, 2, 9), "Carnaval");

        var replaced = db.Calendars.ReplaceHolidays(id, [Christmas with { Name = "Natal (B3)" }, carnival]);
        Assert.Equal((1, 1, 1, 0), (replaced.Added, replaced.Updated, replaced.Removed, replaced.Kept));
        Assert.Equal([Christmas with { Name = "Natal (B3)" }, carnival], replaced.Calendar!.Holidays);

        // An import renames a date it has; the seed keeps it as it is.
        var seeded = db.Calendars.MergeHolidays(id, [Christmas, NewYear], overwrite: false);
        Assert.Equal((1, 0, 1), (seeded.Added, seeded.Updated, seeded.Kept));
        Assert.Equal("Natal (B3)", seeded.Calendar!.Holidays.Single(h => h.Date == Christmas.Date).Name);
        var imported = db.Calendars.MergeHolidays(id, [Christmas, NewYear, carnival], overwrite: true);
        Assert.Equal((0, 1, 2), (imported.Added, imported.Updated, imported.Kept));
        Assert.Equal("Natal", imported.Calendar!.Holidays.Single(h => h.Date == Christmas.Date).Name);

        var removed = db.Calendars.RemoveHolidays(id, [carnival.Date, carnival.Date, new DateOnly(2030, 1, 1)]);
        Assert.Equal(1, removed.Removed);
        Assert.Equal([Christmas, NewYear], removed.Calendar!.Holidays);
    }

    [Fact]
    public void RF_022_a_calendar_keeps_at_most_the_holiday_limit()
    {
        var many = Enumerable.Range(0, Calendars.MaxHolidays + 1).Select(i => new CalendarHoliday(new DateOnly(2000, 1, 1).AddDays(i), "x")).ToList();
        Assert.Equal(CalendarOutcome.TooManyHolidays, db.Calendars.Create("env-dev", "big", 0, many).Outcome);

        var id = db.Calendars.Create("env-dev", "big", 0, many[..Calendars.MaxHolidays]).Calendar!.Id;
        Assert.Equal(CalendarOutcome.TooManyHolidays, db.Calendars.ReplaceHolidays(id, many).Outcome);
        Assert.Equal(CalendarOutcome.TooManyHolidays, db.Calendars.MergeHolidays(id, many[^1..], true).Outcome);
        Assert.Equal(CalendarOutcome.Done, db.Calendars.MergeHolidays(id, many[..1], true).Outcome);
    }

    [Fact]
    public void RF_022_a_calendar_a_schedule_uses_is_not_deleted()
    {
        var used = db.Calendars.Create("env-dev", "used", BusinessCalendar.Weekdays, [Christmas]).Calendar!;
        var free = db.Calendars.Create("env-dev", "free", BusinessCalendar.Weekdays, [Christmas, NewYear]).Calendar!;
        db.Schedule(used.Id);

        using (var tx = PlatformDatabase.BeginShared(db.Connection))
        {
            // Refused inside a transaction, which goes on: the deletion of the free calendar commits with it.
            Assert.Equal(CalendarOutcome.InUse, db.Calendars.Delete(used.Id).Outcome);
            var deleted = db.Calendars.Delete(free.Id, expected: 1);
            Assert.Equal((CalendarOutcome.Done, 2), (deleted.Outcome, deleted.Removed));
            tx.Commit();
        }

        Assert.Equal(["used"], db.Calendars.List("env-dev").Select(c => c.Name));
        Assert.Equal([Christmas], db.Calendars.Get(used.Id)!.Holidays);
        using var count = db.Connection.CreateCommand();
        count.CommandText = "SELECT count(*) FROM calendar_holidays WHERE calendar_id = @id;";
        count.Parameters.AddWithValue("@id", free.Id);
        Assert.Equal(0L, (long)count.ExecuteScalar()!);
    }

    [Theory]
    [InlineData("br-national", true)]
    [InlineData("b3", true)]
    [InlineData("0-first.v2_x", true)]
    [InlineData("", false)]
    [InlineData("-x", false)]
    [InlineData("BR", false)]
    [InlineData("a b", false)]
    [InlineData("são-paulo", false)]
    public void RF_022_calendar_names_are_lower_case_text_a_flow_writes(string name, bool valid)
    {
        Assert.Equal(valid, CalendarRules.IsCalendarName(name));
        Assert.False(CalendarRules.IsCalendarName(new string('a', 65)));
        Assert.False(CalendarRules.IsCalendarName(null));
    }

    [Fact]
    public void RF_022_a_holiday_list_refuses_bad_dates_names_and_duplicates_with_the_position()
    {
        var (ok, none) = CalendarRules.Check([("2027-01-01", " Ano novo "), ("2026-12-25", "Natal")]);
        Assert.Null(none);
        Assert.Equal([new CalendarHoliday(new DateOnly(2026, 12, 25), "Natal"), new CalendarHoliday(new DateOnly(2027, 1, 1), "Ano novo")], ok);

        foreach (var (items, problem, position) in new (List<(string?, string?)>, CalendarProblem, int)[]
        {
            ([("2026-02-30", "x")], CalendarProblem.Date, 1),
            ([("2026-12-25", "x"), ("26-12-25", "x")], CalendarProblem.Date, 2),
            ([("2026-1-05", "x")], CalendarProblem.Date, 1),
            ([(" 2026-12-25", "x")], CalendarProblem.Date, 1),
            ([("1899-12-31", "x")], CalendarProblem.Date, 1),
            ([("2200-01-01", "x")], CalendarProblem.Date, 1),
            ([(null, "x")], CalendarProblem.Date, 1),
            ([("2026-12-25", "  ")], CalendarProblem.Name, 1),
            ([("2026-12-25", null)], CalendarProblem.Name, 1),
            ([("2026-12-25", new string('n', 101))], CalendarProblem.Name, 1),
            ([("2026-12-25", "Natal‮")], CalendarProblem.Name, 1),
            ([("2026-12-25", "Na\ttal")], CalendarProblem.Name, 1),
            ([("2026-12-25", "a"), ("2026-12-25", "b")], CalendarProblem.Duplicate, 2),
        })
        {
            var (holidays, issue) = CalendarRules.Check(items);
            Assert.Null(holidays);
            Assert.Equal(new CalendarIssue(problem, position), issue);
        }
    }

    [Fact]
    public void RF_022_an_import_file_is_strict_with_the_line_of_its_first_problem()
    {
        var (holidays, issue) = CalendarRules.ParseImport("﻿2026-12-25;Natal\r\n\n2027-01-01;Confraternização; Universal\n"u8.ToArray());
        Assert.Null(issue);
        Assert.Equal([Christmas, new CalendarHoliday(NewYear.Date, "Confraternização; Universal")], holidays);
        Assert.Empty(CalendarRules.ParseImport([]).Holidays!);

        foreach (var (file, problem, line) in new (byte[], CalendarProblem, int)[]
        {
            (Encoding.UTF8.GetBytes("2026-12-25;Natal\n\n2026-12-31\n"), CalendarProblem.Syntax, 3),
            (Encoding.UTF8.GetBytes("date;name\n"), CalendarProblem.Date, 1),
            (Encoding.UTF8.GetBytes("2026-12-25;Natal\n2026-13-01;x\n"), CalendarProblem.Date, 2),
            (Encoding.UTF8.GetBytes("2026-12-25;\n"), CalendarProblem.Name, 1),
            (Encoding.UTF8.GetBytes("2026-12-25;Natal\n\n2026-12-25;Natal\n"), CalendarProblem.Duplicate, 3),
            ([0x32, 0x30, 0xFF], CalendarProblem.Size, 0),
            (new byte[CalendarRules.MaxImportBytes + 1], CalendarProblem.Size, 0),
        })
        {
            var (none, refused) = CalendarRules.ParseImport(file);
            Assert.Null(none);
            Assert.Equal(new CalendarIssue(problem, line), refused);
        }
    }
}
