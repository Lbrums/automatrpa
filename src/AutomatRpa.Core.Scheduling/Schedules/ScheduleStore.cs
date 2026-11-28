using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Scheduling.Schedules;

/// <summary>A schedule (<c>schedules</c>; RF-007, DEC-32: it belongs to the environment of its flow and never
/// travels in a promotion package).</summary>
/// <param name="Id">The id.</param>
/// <param name="EnvironmentId">The environment.</param>
/// <param name="FlowId">The flow it triggers.</param>
/// <param name="Name">Its name, a label for people.</param>
/// <param name="Status"><c>active</c> or <c>paused</c>.</param>
/// <param name="RecurrenceJson">The rule (<see cref="Recurrence"/>), as JSON text.</param>
/// <param name="TimeZone">The IANA zone (RNF-007).</param>
/// <param name="ParametersJson">The parameters of every run, a JSON object.</param>
/// <param name="CalendarId">The calendar (RF-022), or null.</param>
/// <param name="NonBusinessDayPolicy"><c>skip</c>, <c>previous</c> or <c>next</c>, with a calendar.</param>
/// <param name="MissedFireToleranceMs">How late a missed fire still runs (DEC-29).</param>
/// <param name="NextFireAt">The next fire, Unix milliseconds in UTC; null when paused or finished (CA-007.2,
/// CA-007.6).</param>
/// <param name="LastFireAt">The latest nominal time the scheduler has handled, whatever its outcome.</param>
/// <param name="CreatedBy">Label of who created it.</param>
/// <param name="CreatedAt">Creation, Unix milliseconds.</param>
/// <param name="UpdatedAt">Last change of its definition or status, Unix milliseconds.</param>
/// <param name="Version">The version of its definition and status, also the ETag; a fire does not change it.</param>
public sealed record ScheduleRecord(
    string Id, string EnvironmentId, string FlowId, string Name, string Status, string RecurrenceJson, string TimeZone, string ParametersJson,
    string? CalendarId, string? NonBusinessDayPolicy, long MissedFireToleranceMs, long? NextFireAt, long? LastFireAt, string CreatedBy, long CreatedAt,
    long UpdatedAt, long Version);

/// <summary>What a person defines of a schedule.</summary>
/// <param name="Name">The name, 1 to 200 characters.</param>
/// <param name="RecurrenceJson">The rule, valid (<see cref="Recurrence.Parse(string, out IReadOnlyList{RecurrenceProblem})"/>).</param>
/// <param name="TimeZone">A known IANA zone.</param>
/// <param name="ParametersJson">A JSON object.</param>
/// <param name="CalendarId">The calendar, or null.</param>
/// <param name="NonBusinessDayPolicy">The policy, with a calendar only.</param>
/// <param name="MissedFireToleranceMs">Zero or more.</param>
public sealed record ScheduleDefinition(
    string Name, string RecurrenceJson, string TimeZone, string ParametersJson, string? CalendarId, string? NonBusinessDayPolicy, long MissedFireToleranceMs);

/// <summary>One nominal time of a schedule and what became of it (<c>schedule_fires</c>; DEC-29, CA-007.5).</summary>
/// <param name="Id">The id.</param>
/// <param name="ScheduleId">The schedule.</param>
/// <param name="DueAt">The nominal time, Unix milliseconds in UTC.</param>
/// <param name="FiredAt">When the scheduler handled it.</param>
/// <param name="Outcome"><c>run_created</c>, <c>run_created_late</c>, <c>dropped_overlap</c>, <c>missed_ignored</c> or
/// <c>skipped_non_business_day</c>.</param>
/// <param name="RunId">The run it created, when it created one.</param>
public sealed record ScheduleFireRecord(string Id, string ScheduleId, long DueAt, long FiredAt, string Outcome, string? RunId);

/// <summary>The schedules and their fires, owned by the queue and schedule module (Data model, section 6.6;
/// RNF-020). Every call joins the caller's shared transaction when one is open on the connection
/// (<see cref="PlatformDatabase.BeginShared"/>), so a change and its audit record commit together (RF-020).
/// Callers hold the connection's gate.</summary>
public sealed class ScheduleStore(SqliteConnection connection, TimeProvider clock)
{
    /// <summary>The outcomes of a fire (<c>schedule_fires.outcome</c>).</summary>
    public static class Outcomes
    {
        /// <summary>A fire on time that created its run.</summary>
        public const string RunCreated = "run_created";

        /// <summary>The latest missed fire, within the tolerance, that created its run late (DEC-29).</summary>
        public const string RunCreatedLate = "run_created_late";

        /// <summary>A fire that the overlap policy <c>drop</c> of the flow discarded (CA-007.4, CA-008.5).</summary>
        public const string DroppedOverlap = "dropped_overlap";

        /// <summary>A missed fire that created no run (DEC-29).</summary>
        public const string MissedIgnored = "missed_ignored";

        /// <summary>A nominal time on a non-business day under the policy <c>skip</c> (RF-022).</summary>
        public const string SkippedNonBusinessDay = "skipped_non_business_day";
    }

    private const string Columns = """
        id, environment_id, flow_id, name, status, recurrence, time_zone, parameters, calendar_id, non_business_day_policy,
        missed_fire_tolerance_ms, next_fire_at, last_fire_at, created_by, created_at, updated_at, version
        """;

    /// <summary>The schedule <paramref name="id"/>, or null.</summary>
    public ScheduleRecord? Get(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        using var command = Command($"SELECT {Columns} FROM schedules WHERE id = @id;", ("@id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    /// <summary>The schedules of <paramref name="environmentId"/>, optionally of one flow, oldest first, after the
    /// keyset position (<paramref name="afterCreatedAt"/>, <paramref name="afterId"/>); at most
    /// <paramref name="limit"/>.</summary>
    public IReadOnlyList<ScheduleRecord> List(string environmentId, string? flowId, long? afterCreatedAt, string? afterId, int limit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        using var command = Command($"""
            SELECT {Columns} FROM schedules
            WHERE environment_id = @environment AND (@flow IS NULL OR flow_id = @flow)
              AND (@after_at IS NULL OR created_at > @after_at OR (created_at = @after_at AND id > @after_id))
            ORDER BY created_at, id LIMIT @limit;
            """, ("@environment", environmentId), ("@flow", flowId), ("@after_at", afterCreatedAt), ("@after_id", afterId ?? string.Empty), ("@limit", limit));
        return ReadAll(command);
    }

    /// <summary>The active schedules due at <paramref name="now"/> (index <c>schedules_due</c>), the earliest first,
    /// leaving out <paramref name="excluded"/>.</summary>
    public IReadOnlyList<ScheduleRecord> Due(long now, IReadOnlyCollection<string> excluded, int limit)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        using var command = Command($"""
            SELECT {Columns} FROM schedules
            WHERE status = 'active' AND next_fire_at IS NOT NULL AND next_fire_at <= @now
              AND id NOT IN (SELECT value FROM json_each(@excluded))
            ORDER BY next_fire_at LIMIT @limit;
            """, ("@now", now), ("@excluded", new System.Text.Json.Nodes.JsonArray([.. excluded.Select(e => (System.Text.Json.Nodes.JsonNode?)e)]).ToJsonString()), ("@limit", limit));
        return ReadAll(command);
    }

    /// <summary>Creates a schedule.</summary>
    public ScheduleRecord Create(string environmentId, string flowId, ScheduleDefinition definition, string status, long? nextFireAt, string createdBy)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var id = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
        using var command = Command("""
            INSERT INTO schedules (id, environment_id, flow_id, name, status, recurrence, time_zone, parameters, calendar_id, non_business_day_policy,
                                   missed_fire_tolerance_ms, next_fire_at, created_by, created_at, updated_at)
            VALUES (@id, @environment, @flow, @name, @status, @recurrence, @zone, @parameters, @calendar, @policy, @tolerance, @next, @by, @now, @now);
            """, ("@id", id), ("@environment", environmentId), ("@flow", flowId), ("@status", status), ("@next", nextFireAt), ("@by", createdBy), ("@now", now));
        Definition(command, definition);
        command.ExecuteNonQuery();
        return Get(id)!;
    }

    /// <summary>Replaces the definition and the next fire of <paramref name="id"/> and raises its version; null when
    /// <paramref name="expectedVersion"/> is given and stale, or the schedule is gone.</summary>
    public ScheduleRecord? Update(string id, ScheduleDefinition definition, long? nextFireAt, long? expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(definition);
        using var command = Command("""
            UPDATE schedules SET name = @name, recurrence = @recurrence, time_zone = @zone, parameters = @parameters, calendar_id = @calendar,
                non_business_day_policy = @policy, missed_fire_tolerance_ms = @tolerance, next_fire_at = @next, updated_at = @now, version = version + 1
            WHERE id = @id AND (@expected IS NULL OR version = @expected);
            """, ("@id", id), ("@next", nextFireAt), ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@expected", expectedVersion));
        Definition(command, definition);
        return command.ExecuteNonQuery() == 1 ? Get(id) : null;
    }

    /// <summary>Sets the status and the next fire of <paramref name="id"/> and raises its version; null as in
    /// <see cref="Update"/>.</summary>
    public ScheduleRecord? SetStatus(string id, string status, long? nextFireAt, long? expectedVersion)
    {
        using var command = Command("""
            UPDATE schedules SET status = @status, next_fire_at = @next, updated_at = @now, version = version + 1
            WHERE id = @id AND (@expected IS NULL OR version = @expected);
            """, ("@id", id), ("@status", status), ("@next", nextFireAt), ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@expected", expectedVersion));
        return command.ExecuteNonQuery() == 1 ? Get(id) : null;
    }

    /// <summary>Deletes <paramref name="id"/> and its fires (<c>ON DELETE CASCADE</c>); its runs keep their history
    /// with no schedule (<c>ON DELETE SET NULL</c>). False when it is gone or <paramref name="expectedVersion"/> is
    /// stale.</summary>
    public bool Delete(string id, long? expectedVersion)
    {
        using var command = Command("DELETE FROM schedules WHERE id = @id AND (@expected IS NULL OR version = @expected);", ("@id", id), ("@expected", expectedVersion));
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>The fires of <paramref name="scheduleId"/>, the latest nominal time first, before
    /// <paramref name="beforeDueAt"/> when given; at most <paramref name="limit"/>.</summary>
    public IReadOnlyList<ScheduleFireRecord> Fires(string scheduleId, long? beforeDueAt, int limit)
    {
        using var command = Command("""
            SELECT id, schedule_id, due_at, fired_at, outcome, run_id FROM schedule_fires
            WHERE schedule_id = @schedule AND (@before IS NULL OR due_at < @before) ORDER BY due_at DESC LIMIT @limit;
            """, ("@schedule", scheduleId), ("@before", beforeDueAt), ("@limit", limit));
        using var reader = command.ExecuteReader();
        var fires = new List<ScheduleFireRecord>();
        while (reader.Read())
        {
            fires.Add(new ScheduleFireRecord(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return fires;
    }

    /// <summary>Whether a fire of <paramref name="scheduleId"/> at <paramref name="dueAt"/> is recorded.</summary>
    internal bool HasFire(string scheduleId, long dueAt)
    {
        using var command = Command("SELECT 1 FROM schedule_fires WHERE schedule_id = @schedule AND due_at = @due;", ("@schedule", scheduleId), ("@due", dueAt));
        return command.ExecuteScalar() is not null;
    }

    /// <summary>Records a fire. With <paramref name="ignoreExisting"/>, a nominal time already recorded is left as it
    /// is; otherwise the unique key <c>(schedule_id, due_at)</c> refuses it (CA-007.3).</summary>
    internal void RecordFire(string scheduleId, long dueAt, long firedAt, string outcome, string? runId, bool ignoreExisting)
    {
        using var command = Command($"""
            INSERT {(ignoreExisting ? "OR IGNORE " : string.Empty)}INTO schedule_fires (id, schedule_id, due_at, fired_at, outcome, run_id)
            VALUES (@id, @schedule, @due, @fired, @outcome, @run);
            """, ("@id", Guid.CreateVersion7(clock.GetUtcNow()).ToString()), ("@schedule", scheduleId), ("@due", dueAt), ("@fired", firedAt), ("@outcome", outcome),
            ("@run", runId));
        command.ExecuteNonQuery();
    }

    /// <summary>The calendars the active schedules use (RF-022).</summary>
    internal IReadOnlyList<string> CalendarsInUse()
    {
        using var command = Command("SELECT DISTINCT calendar_id FROM schedules WHERE status = 'active' AND calendar_id IS NOT NULL ORDER BY calendar_id;");
        using var reader = command.ExecuteReader();
        var list = new List<string>();
        while (reader.Read())
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }

    /// <summary>The active schedules of <paramref name="calendarId"/> whose next fire is after <paramref name="now"/>.</summary>
    internal IReadOnlyList<ScheduleRecord> Upcoming(string calendarId, long now)
    {
        using var command = Command($"""
            SELECT {Columns} FROM schedules
            WHERE status = 'active' AND calendar_id = @calendar AND next_fire_at IS NOT NULL AND next_fire_at > @now ORDER BY id;
            """, ("@calendar", calendarId), ("@now", now));
        return ReadAll(command);
    }

    /// <summary>Moves the next fire of an active schedule from <paramref name="expectedNext"/> to
    /// <paramref name="nextFireAt"/>, with the latest handled time; false when the schedule changed meanwhile
    /// (another version, paused, deleted or another next fire).</summary>
    internal bool Advance(string id, long version, long expectedNext, long? nextFireAt, long? lastFireAt)
    {
        using var command = Command("""
            UPDATE schedules SET next_fire_at = @next, last_fire_at = coalesce(@last, last_fire_at)
            WHERE id = @id AND version = @version AND status = 'active' AND next_fire_at = @expected;
            """, ("@id", id), ("@version", version), ("@expected", expectedNext), ("@next", nextFireAt), ("@last", lastFireAt));
        return command.ExecuteNonQuery() == 1;
    }

    private static void Definition(SqliteCommand command, ScheduleDefinition definition)
    {
        command.Parameters.AddWithValue("@name", definition.Name);
        command.Parameters.AddWithValue("@recurrence", definition.RecurrenceJson);
        command.Parameters.AddWithValue("@zone", definition.TimeZone);
        command.Parameters.AddWithValue("@parameters", definition.ParametersJson);
        command.Parameters.AddWithValue("@calendar", (object?)definition.CalendarId ?? DBNull.Value);
        command.Parameters.AddWithValue("@policy", (object?)definition.NonBusinessDayPolicy ?? DBNull.Value);
        command.Parameters.AddWithValue("@tolerance", definition.MissedFireToleranceMs);
    }

    private static List<ScheduleRecord> ReadAll(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var list = new List<ScheduleRecord>();
        while (reader.Read())
        {
            list.Add(Read(reader));
        }

        return list;
    }

    private static ScheduleRecord Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7),
        r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9), r.GetInt64(10), r.IsDBNull(11) ? null : r.GetInt64(11),
        r.IsDBNull(12) ? null : r.GetInt64(12), r.GetString(13), r.GetInt64(14), r.GetInt64(15), r.GetInt64(16));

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
