using System.Globalization;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Schedules;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>The run request of a fire, as the host builds it, or the problem the test sets.</summary>
internal sealed class FakeRequests : IScheduledRunRequests
{
    public string? Problem { get; set; }

    public int Calls { get; private set; }

    public ScheduledRunRequest Resolve(ScheduleRecord schedule)
    {
        Calls++;
        return Problem is { } problem
            ? new ScheduledRunRequest(null, problem)
            : new ScheduledRunRequest(new RunRequest("env-test", schedule.FlowId, schedule.FlowId + "-v1", RunPriority.Normal, TriggerKind.Schedule,
                "schedule:" + schedule.Name, "sha256:00"), null);
    }
}

/// <summary>The scheduler of RF-007 on a real platform database with the run queue of the orchestration module,
/// wired as the host wires it, and a clock the test moves: the shown fire is the real one (CA-007.2), a fire happens
/// once across restarts (CA-007.3), the overlap policy (CA-007.4), the missed fires of DEC-29 (CA-007.5), a paused
/// schedule (CA-007.6), the skipped non-business days (CA-022.2) and the schedules that cannot fire.</summary>
public sealed class SchedulerTests : IDisposable
{
    private const string Hourly = """{"cron":"0 * * * *"}""";

    private readonly QueueDatabase database = new();
    private readonly SqliteConnection connection;
    private readonly IRunQueueStore queue;
    private readonly FakeRequests requests = new();
    private readonly List<string> log = [];
    private readonly ScheduleStore store;

    public SchedulerTests()
    {
        (var q, connection) = database.QueueWithConnection();
        queue = q;
        store = new ScheduleStore(connection, database.Clock);
    }

    public void Dispose() => database.Dispose();

    private TestClock Clock => database.Clock;

    private Scheduler NewScheduler(IBusinessCalendars? calendars = null, SchedulerOptions? options = null) =>
        new(connection, queue, requests, Clock, calendars, log.Add, options);

    /// <summary>A schedule as the API creates it: the next fire computed once from now.</summary>
    private ScheduleRecord Create(string rule, string flow = "flow-test", string? calendarId = null, string? policy = null, long toleranceMs = 0,
        IBusinessCalendars? calendars = null, string zone = "America/Sao_Paulo")
    {
        var calculator = new ScheduleRules(calendars).Calculate(rule, zone, calendarId, policy).Calculator!;
        lock (PlatformDatabase.Gate(connection))
        {
            return store.Create("env-test", flow, new ScheduleDefinition("nightly", rule, zone, "{}", calendarId, policy, toleranceMs), "active",
                calculator.Next(Clock.GetUtcNow())?.ToUnixTimeMilliseconds(), "tester");
        }
    }

    private ScheduleRecord Read(string id)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            return store.Get(id)!;
        }
    }

    private List<(DateTimeOffset Due, string Outcome, string? Run)> History(string id)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            return [.. store.Fires(id, null, 1000).Reverse().Select(f => (DateTimeOffset.FromUnixTimeMilliseconds(f.DueAt), f.Outcome, f.RunId))];
        }
    }

    private long Runs(string scheduleId) => (long)database.Scalar($"SELECT count(*) FROM runs WHERE schedule_id = '{scheduleId}';")!;

    private static DateTimeOffset At(string utc) => DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture);

    [Fact]
    public void CA_007_2_the_next_fire_shown_is_the_instant_the_run_is_created()
    {
        // 12:00Z is 09:00 in Sao Paulo: the next fire shown is 10:00 local.
        var schedule = Create(Hourly);
        Assert.Equal(At("2026-11-05T13:00:00Z").ToUnixTimeMilliseconds(), schedule.NextFireAt);
        var scheduler = NewScheduler();

        Clock.Now = At("2026-11-05T12:59:59.999Z");
        Assert.Equal(0, scheduler.Pass());
        Assert.Empty(History(schedule.Id));

        Clock.Now = At("2026-11-05T13:00:00Z");
        Assert.Equal(1, scheduler.Pass());
        var fire = Assert.Single(History(schedule.Id));
        Assert.Equal((At("2026-11-05T13:00:00Z"), ScheduleStore.Outcomes.RunCreated), (fire.Due, fire.Outcome));
        Assert.Equal(("queued", "schedule", schedule.Id, At("2026-11-05T13:00:00Z").ToUnixTimeMilliseconds()),
            ((string)database.Scalar($"SELECT state FROM runs WHERE id = '{fire.Run}';")!, (string)database.Scalar($"SELECT trigger_kind FROM runs WHERE id = '{fire.Run}';")!,
             (string)database.Scalar($"SELECT schedule_id FROM runs WHERE id = '{fire.Run}';")!, (long)database.Scalar($"SELECT requested_at FROM runs WHERE id = '{fire.Run}';")!));

        // The next fire is the rule's next time, and the version of the definition does not change with a fire.
        var after = Read(schedule.Id);
        Assert.Equal((At("2026-11-05T14:00:00Z").ToUnixTimeMilliseconds(), At("2026-11-05T13:00:00Z").ToUnixTimeMilliseconds(), schedule.Version),
            (after.NextFireAt, after.LastFireAt, after.Version));
        Assert.Equal(0, scheduler.Pass());
    }

    [Fact]
    public void CA_007_3_a_restart_or_a_stale_next_fire_never_fires_twice()
    {
        var schedule = Create(Hourly);
        Clock.Now = At("2026-11-05T13:00:00.200Z");
        Assert.Equal(1, NewScheduler().Pass());

        // A restart: a new scheduler on the committed state fires nothing again.
        Assert.Equal(0, NewScheduler().Pass());
        Assert.Equal(1, Runs(schedule.Id));

        // A next fire put back on a time already recorded: the unique key keeps one fire and no second run.
        database.Execute($"UPDATE schedules SET next_fire_at = {At("2026-11-05T13:00:00Z").ToUnixTimeMilliseconds()} WHERE id = '{schedule.Id}';");
        NewScheduler().Pass();
        Assert.Equal(1, Runs(schedule.Id));
        Assert.Single(History(schedule.Id));
        Assert.Equal(At("2026-11-05T14:00:00Z").ToUnixTimeMilliseconds(), Read(schedule.Id).NextFireAt);
    }

    [Fact]
    public void CA_007_3_the_changes_of_summer_time_fire_every_hour_once_through_the_scheduler()
    {
        // New York, 2026-11-01: 01:00 to 02:00 happens twice. An hourly rule fires at 00:00, 01:00 (EDT), 02:00 (EST).
        Clock.Now = At("2026-11-01T03:30:00Z");
        var schedule = Create(Hourly, zone: "America/New_York");
        var scheduler = NewScheduler();
        foreach (var utc in new[] { "2026-11-01T04:00:00Z", "2026-11-01T05:00:00Z", "2026-11-01T06:00:00Z", "2026-11-01T07:00:00Z", "2026-11-01T08:00:00Z" })
        {
            Clock.Now = At(utc);
            scheduler.Pass();
        }

        // 05:00Z is 01:00 EDT and 06:00Z is 01:00 EST, the repeated hour: it fired once, at 05:00Z.
        Assert.Equal(["2026-11-01T04:00:00Z", "2026-11-01T05:00:00Z", "2026-11-01T07:00:00Z", "2026-11-01T08:00:00Z"],
            History(schedule.Id).Select(f => f.Due.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)));
        Assert.All(History(schedule.Id), f => Assert.Equal(ScheduleStore.Outcomes.RunCreated, f.Outcome));
    }

    [Fact]
    public void CA_007_4_a_fire_that_finds_the_flow_running_follows_its_overlap_policy()
    {
        database.Settings("flow-other", "drop");
        var active = database.Queue().Enqueue(QueueDatabase.Request(RunPriority.Normal, "flow-other"));
        var dropped = Create(Hourly, flow: "flow-other");
        // flow-test allows overlap: its fire is queued next to the running run.
        var allowed = Create(Hourly);
        database.Queue().Enqueue(QueueDatabase.Request(RunPriority.Normal));

        Clock.Now = At("2026-11-05T13:00:00Z");
        Assert.Equal(2, NewScheduler().Pass());

        Assert.Equal([(At("2026-11-05T13:00:00Z"), ScheduleStore.Outcomes.DroppedOverlap, (string?)null)], History(dropped.Id));
        Assert.Equal(0, Runs(dropped.Id));
        Assert.Equal(1, Runs(allowed.Id));
        // The dropped fire still moved on to the next time.
        Assert.Equal(At("2026-11-05T14:00:00Z").ToUnixTimeMilliseconds(), Read(dropped.Id).NextFireAt);
        Assert.Equal("queued", (string)database.Scalar($"SELECT state FROM runs WHERE id = '{active}';")!);
    }

    [Fact]
    public void CA_007_5_missed_fires_beyond_the_tolerance_are_all_recorded_and_none_runs()
    {
        var schedule = Create(Hourly);
        // The core was stopped from before 13:00Z until 16:10Z: 13:00, 14:00, 15:00 and 16:00 were missed.
        Clock.Now = At("2026-11-05T16:10:00Z");
        Assert.Equal(4, NewScheduler().Pass());

        Assert.Equal(["13", "14", "15", "16"], History(schedule.Id).Select(f => f.Due.UtcDateTime.Hour.ToString("00", CultureInfo.InvariantCulture)));
        Assert.All(History(schedule.Id), f => Assert.Equal((ScheduleStore.Outcomes.MissedIgnored, (string?)null), (f.Outcome, f.Run)));
        Assert.Equal(0, Runs(schedule.Id));
        Assert.Equal(At("2026-11-05T17:00:00Z").ToUnixTimeMilliseconds(), Read(schedule.Id).NextFireAt);
    }

    [Fact]
    public void CA_007_5_the_latest_missed_fire_within_the_tolerance_runs_once_late()
    {
        var schedule = Create(Hourly, toleranceMs: (long)TimeSpan.FromMinutes(15).TotalMilliseconds);
        Clock.Now = At("2026-11-05T16:10:00Z");
        NewScheduler().Pass();

        var history = History(schedule.Id);
        Assert.Equal([ScheduleStore.Outcomes.MissedIgnored, ScheduleStore.Outcomes.MissedIgnored, ScheduleStore.Outcomes.MissedIgnored, ScheduleStore.Outcomes.RunCreatedLate],
            history.Select(f => f.Outcome));
        Assert.NotNull(history[^1].Run);
        Assert.Equal(1, Runs(schedule.Id));
    }

    [Fact]
    public void CA_007_5_a_single_fire_found_late_follows_the_tolerance_and_one_within_the_grace_is_on_time()
    {
        var strict = Create(Hourly);
        var tolerant = Create(Hourly, toleranceMs: (long)TimeSpan.FromMinutes(10).TotalMilliseconds);
        var scheduler = NewScheduler();

        // 30 s late is on time (the grace of a busy pass); 5 minutes late was missed.
        Clock.Now = At("2026-11-05T13:00:30Z");
        scheduler.Pass();
        Clock.Now = At("2026-11-05T14:05:00Z");
        scheduler.Pass();

        Assert.Equal([ScheduleStore.Outcomes.RunCreated, ScheduleStore.Outcomes.MissedIgnored], History(strict.Id).Select(f => f.Outcome));
        Assert.Equal([ScheduleStore.Outcomes.RunCreated, ScheduleStore.Outcomes.RunCreatedLate], History(tolerant.Id).Select(f => f.Outcome));
    }

    [Fact]
    public void CA_007_5_a_long_stop_of_a_frequent_schedule_is_recorded_in_bounded_transactions()
    {
        var schedule = Create("""{"cron":"* * * * *"}""");
        Clock.Now = At("2026-11-05T12:30:00Z");
        Assert.Equal(30, NewScheduler(options: new SchedulerOptions { MaxFiresPerTransaction = 7 }).Pass());

        // 12:01 to 12:29 were missed; 12:30 is on time and runs.
        var history = History(schedule.Id);
        Assert.Equal(30, history.Count);
        Assert.All(history[..^1], f => Assert.Equal(ScheduleStore.Outcomes.MissedIgnored, f.Outcome));
        Assert.Equal((At("2026-11-05T12:30:00Z"), ScheduleStore.Outcomes.RunCreated), (history[^1].Due, history[^1].Outcome));
        Assert.Equal(At("2026-11-05T12:31:00Z").ToUnixTimeMilliseconds(), Read(schedule.Id).NextFireAt);
    }

    [Fact]
    public void RF_015_a_pass_that_ignores_missed_fires_queues_one_schedule_missed_notice_in_its_transaction()
    {
        var outbox = new RecordingOutbox(connection);
        var missed = Create(Hourly);
        Clock.Now = At("2026-11-05T16:10:00Z");
        new Scheduler(connection, queue, requests, Clock, null, log.Add, null, outbox).Pass();

        var notice = Assert.Single(outbox.Requests);
        Assert.Equal((AutomatRpa.Abstractions.Notifications.NotificationEvent.ScheduleMissed, "flow-test", (string?)null, missed.Id, true),
            (notice.Request.Event, notice.Request.FlowId, notice.Request.RunId, notice.Request.ScheduleId, notice.InTransaction));

        // An on-time fire queues nothing.
        Clock.Now = At("2026-11-05T17:00:10Z");
        new Scheduler(connection, queue, requests, Clock, null, log.Add, null, outbox).Pass();
        Assert.Single(outbox.Requests);
    }

    private sealed class RecordingOutbox(SqliteConnection connection) : AutomatRpa.Abstractions.Notifications.INotificationOutbox
    {
        public List<(AutomatRpa.Abstractions.Notifications.NotificationRequest Request, bool InTransaction)> Requests { get; } = [];

        public int Enqueue(System.Data.Common.DbTransaction transaction, AutomatRpa.Abstractions.Notifications.NotificationRequest request)
        {
            Requests.Add((request, ReferenceEquals(transaction, PlatformDatabase.CurrentTransaction(connection))));
            return 0;
        }
    }

    [Fact]
    public void CA_007_6_a_paused_schedule_has_no_next_fire_and_never_fires()
    {
        var schedule = Create(Hourly);
        lock (PlatformDatabase.Gate(connection))
        {
            Assert.Null(store.SetStatus(schedule.Id, "paused", null, schedule.Version + 5));
            var paused = store.SetStatus(schedule.Id, "paused", null, schedule.Version)!;
            Assert.Equal(("paused", (long?)null, schedule.Version + 1), (paused.Status, paused.NextFireAt, paused.Version));
        }

        Clock.Now = At("2026-11-06T12:00:00Z");
        Assert.Equal(0, NewScheduler().Pass());
        Assert.Empty(History(schedule.Id));
        Assert.Equal(0, Runs(schedule.Id));
    }

    [Fact]
    public void CA_007_1_a_single_run_fires_once_and_finishes()
    {
        var schedule = Create("""{"once":"2026-11-05T10:00"}""");
        Clock.Now = At("2026-11-05T13:00:00Z");
        Assert.Equal(1, NewScheduler().Pass());

        var finished = Read(schedule.Id);
        Assert.Equal(("active", (long?)null), (finished.Status, finished.NextFireAt));
        Clock.Now = At("2026-11-10T13:00:00Z");
        Assert.Equal(0, NewScheduler().Pass());
        Assert.Equal(1, Runs(schedule.Id));
    }

    [Fact]
    public void CA_022_4_adding_a_holiday_recalculates_the_next_fires_of_the_schedules_that_use_the_calendar()
    {
        database.Execute("INSERT INTO calendars (id, environment_id, name, updated_at) VALUES ('cal-test', 'env-test', 'test', 0);");
        var calendars = new ChangingCalendars(FakeCalendars.Weekdays("cal-test"));
        Clock.Now = At("2026-11-05T13:00:00Z");
        var schedule = Create("""{"daily":{"at":["09:00"]}}""", calendarId: "cal-test", policy: "skip", calendars: calendars);
        var other = Create("""{"daily":{"at":["09:00"]}}""");
        var scheduler = NewScheduler(calendars);
        Assert.Equal(0, scheduler.Pass());
        Assert.Equal(At("2026-11-06T12:00:00Z").ToUnixTimeMilliseconds(), Read(schedule.Id).NextFireAt);

        // Friday 2026-11-06 becomes a holiday: the next fire shown moves to Monday before any fire happens.
        calendars.Current = FakeCalendars.Weekdays("cal-test", "2026-11-06") with { Version = 2 };
        Assert.Equal(0, scheduler.Pass());
        Assert.Equal(At("2026-11-09T12:00:00Z").ToUnixTimeMilliseconds(), Read(schedule.Id).NextFireAt);
        Assert.Equal(At("2026-11-06T12:00:00Z").ToUnixTimeMilliseconds(), Read(other.Id).NextFireAt);

        // Removing it moves the fire back; an unchanged version is not read again.
        calendars.Current = FakeCalendars.Weekdays("cal-test") with { Version = 3 };
        scheduler.Pass();
        Assert.Equal(At("2026-11-06T12:00:00Z").ToUnixTimeMilliseconds(), Read(schedule.Id).NextFireAt);
        calendars.Current = FakeCalendars.Weekdays("cal-test", "2026-11-06") with { Version = 3 };
        scheduler.Pass();
        Assert.Equal(At("2026-11-06T12:00:00Z").ToUnixTimeMilliseconds(), Read(schedule.Id).NextFireAt);
        Assert.Empty(History(schedule.Id));
    }

    private sealed class ChangingCalendars(BusinessCalendar initial) : IBusinessCalendars
    {
        public BusinessCalendar Current { get; set; } = initial;

        public BusinessCalendar? Find(string environmentId, string name) => Current.EnvironmentId == environmentId && Current.Name == name ? Current : null;

        public BusinessCalendar? ById(string calendarId) => Current.Id == calendarId ? Current : null;
    }

    [Fact]
    public void CA_022_2_a_time_skipped_on_a_non_business_day_is_recorded_when_the_next_fire_happens()
    {
        // Friday 2026-11-06 is a holiday: the daily 09:00 of that day is skipped, and the next fire shown is Monday's.
        database.Execute("INSERT INTO calendars (id, environment_id, name, updated_at) VALUES ('cal-test', 'env-test', 'test', 0);");
        var calendars = new FakeCalendars(FakeCalendars.Weekdays("cal-test", "2026-11-06"));
        var schedule = Create("""{"daily":{"at":["09:00"]}}""", calendarId: "cal-test", policy: "skip", calendars: calendars);
        Assert.Equal(At("2026-11-09T12:00:00Z").ToUnixTimeMilliseconds(), schedule.NextFireAt);

        Clock.Now = At("2026-11-09T12:00:00Z");
        NewScheduler(calendars).Pass();

        Assert.Equal([(At("2026-11-06T12:00:00Z"), ScheduleStore.Outcomes.SkippedNonBusinessDay), (At("2026-11-07T12:00:00Z"), ScheduleStore.Outcomes.SkippedNonBusinessDay),
            (At("2026-11-08T12:00:00Z"), ScheduleStore.Outcomes.SkippedNonBusinessDay), (At("2026-11-09T12:00:00Z"), ScheduleStore.Outcomes.RunCreated)],
            History(schedule.Id).Select(f => (f.Due, f.Outcome)));
        Assert.Equal(1, Runs(schedule.Id));
    }

    [Fact]
    public void RF_007_a_schedule_whose_calendar_is_not_available_does_not_fire_and_is_logged_once()
    {
        database.Execute("INSERT INTO calendars (id, environment_id, name, updated_at) VALUES ('cal-test', 'env-test', 'test', 0);");
        var schedule = Create("""{"daily":{"at":["10:00"]}}""", calendarId: "cal-test", policy: "next", calendars: new FakeCalendars(FakeCalendars.Weekdays("cal-test")));
        var scheduler = NewScheduler(calendars: null);

        Clock.Now = At("2026-11-05T13:00:00Z");
        Assert.Equal(0, scheduler.Pass());
        Clock.Now = At("2026-11-05T13:00:01Z");
        Assert.Equal(0, scheduler.Pass());

        Assert.Empty(History(schedule.Id));
        Assert.Equal(schedule.NextFireAt, Read(schedule.Id).NextFireAt);
        var line = Assert.Single(log);
        Assert.Contains(schedule.Id, line, StringComparison.Ordinal);
        Assert.Contains("calendar", line, StringComparison.Ordinal);
    }

    [Fact]
    public void RF_007_a_schedule_that_cannot_fire_creates_nothing_and_later_follows_the_missed_fire_policy()
    {
        var schedule = Create(Hourly, toleranceMs: (long)TimeSpan.FromHours(2).TotalMilliseconds);
        var scheduler = NewScheduler(options: new SchedulerOptions { BlockedRetry = TimeSpan.FromMinutes(5) });
        requests.Problem = "the flow has no active version";

        Clock.Now = At("2026-11-05T13:00:00Z");
        Assert.Equal(0, scheduler.Pass());
        Clock.Now = At("2026-11-05T13:01:00Z");
        Assert.Equal(0, scheduler.Pass());
        // Tried once, then left alone until the retry.
        Assert.Equal(1, requests.Calls);
        Assert.Empty(History(schedule.Id));
        Assert.Contains("no active version", Assert.Single(log), StringComparison.Ordinal);

        // The flow gets an active version; at the retry the missed fire is within the tolerance and runs late.
        requests.Problem = null;
        Clock.Now = At("2026-11-05T13:06:00Z");
        Assert.Equal(1, scheduler.Pass());
        Assert.Equal([ScheduleStore.Outcomes.RunCreatedLate], History(schedule.Id).Select(f => f.Outcome));
    }

    [Fact]
    public void RF_007_a_change_between_the_read_and_the_fire_wins_and_a_deleted_schedule_takes_its_fires()
    {
        var schedule = Create(Hourly);
        lock (PlatformDatabase.Gate(connection))
        {
            // A person changes the rule: version 2, the next fire computed from now.
            var changed = store.Update(schedule.Id, new ScheduleDefinition("nightly", """{"cron":"30 * * * *"}""", "America/Sao_Paulo", "{}", null, null, 0),
                At("2026-11-05T12:30:00Z").ToUnixTimeMilliseconds(), schedule.Version)!;
            Assert.Equal(2, changed.Version);
            Assert.Null(store.Update(schedule.Id, new ScheduleDefinition("x", Hourly, "UTC", "{}", null, null, 0), null, 1));
        }

        Clock.Now = At("2026-11-05T12:30:00Z");
        NewScheduler().Pass();
        Assert.Equal([(At("2026-11-05T12:30:00Z"), ScheduleStore.Outcomes.RunCreated)], History(schedule.Id).Select(f => (f.Due, f.Outcome)));

        lock (PlatformDatabase.Gate(connection))
        {
            Assert.False(store.Delete(schedule.Id, 1));
            Assert.True(store.Delete(schedule.Id, null));
            Assert.Null(store.Get(schedule.Id));
        }

        // The fires go with the schedule; the run stays, with no schedule.
        Assert.Equal(0L, database.Scalar($"SELECT count(*) FROM schedule_fires WHERE schedule_id = '{schedule.Id}';"));
        Assert.Equal(1L, database.Scalar("SELECT count(*) FROM runs WHERE trigger_kind = 'schedule' AND schedule_id IS NULL;"));
    }

    [Fact]
    public void RF_007_the_store_lists_schedules_of_an_environment_by_keyset()
    {
        var a = Create(Hourly);
        Clock.Now = Clock.Now.AddMilliseconds(1);
        var b = Create(Hourly, flow: "flow-other");
        lock (PlatformDatabase.Gate(connection))
        {
            Assert.Equal([a.Id, b.Id], store.List("env-test", null, null, null, 10).Select(s => s.Id));
            Assert.Equal([b.Id], store.List("env-test", null, a.CreatedAt, a.Id, 10).Select(s => s.Id));
            Assert.Equal([b.Id], store.List("env-test", "flow-other", null, null, 10).Select(s => s.Id));
            Assert.Empty(store.List("env-none", null, null, null, 10));
        }
    }
}
