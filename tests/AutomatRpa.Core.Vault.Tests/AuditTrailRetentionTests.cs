using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Vault.Tests;

/// <summary>The trail as the Auditor reads it and as retention purges it (RF-020, CA-020.2, DEC-135): no change
/// or removal outside the purge, the origin and address kept and chained, filters and pages, a purge that keeps
/// the chain and records itself.</summary>
public sealed class AuditTrailRetentionTests : IDisposable
{
    private static readonly AuditActor Core = new("system", null, "core", "system");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-audit-retention-").FullName;
    private readonly SqliteConnection connection;
    private readonly Clock clock = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly AuditTrail audit;
    private readonly AuditQueries queries;

    public AuditTrailRetentionTests()
    {
        var database = Path.Combine(directory, "platform.db");
        new Migrator(TimeProvider.System).Migrate(database, PlatformMigrations.All);
        connection = PlatformDatabase.Open(database);
        audit = new AuditTrail(connection, clock);
        queries = new AuditQueries(connection);
    }

    public void Dispose()
    {
        connection.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    private static AuditEntry Entry(string action = "flow.create", string? environment = "env-dev", string source = "api", string result = "allowed",
        string actor = "ana", string? address = null) =>
        new("user", "u-" + actor, actor, action, "flow", "f1", "billing", environment, source, result, "c1", "{}", address);

    private long Append(AuditEntry entry)
    {
        using var tx = PlatformDatabase.BeginShared(connection);
        var id = audit.Append(entry);
        tx.Commit();
        return id;
    }

    private void Sql(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private long Count(string where = "1")
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM audit_events WHERE {where};";
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public void CA_020_2_the_trail_refuses_every_change_and_every_removal_outside_the_retention_purge()
    {
        var id = Append(Entry());

        var update = Assert.Throws<SqliteException>(() => Sql($"UPDATE audit_events SET result = 'denied' WHERE id = {id};"));
        var delete = Assert.Throws<SqliteException>(() => Sql($"DELETE FROM audit_events WHERE id = {id};"));

        Assert.Contains("append-only", update.Message, StringComparison.Ordinal);
        Assert.Contains("append-only", delete.Message, StringComparison.Ordinal);
        Assert.Equal(1, Count());
        Assert.Null(audit.FirstBroken());
    }

    [Fact]
    public void RF_020_a_request_s_origin_and_address_are_kept_in_the_record_and_in_its_hash()
    {
        long fromUi, fromApi, fromCli;
        using (AuditOrigin.Enter(new AuditOrigin("ui", "10.1.2.3")))
        {
            fromUi = Append(Entry(source: "api"));
            // A record of the CLI or the core keeps its own source even inside a request.
            fromCli = Append(Entry(source: "cli"));
        }

        using (AuditOrigin.Enter(new AuditOrigin("api", "10.9.9.9")))
        {
            fromApi = Append(Entry(source: "ui"));
        }

        var outside = Append(Entry(source: "api"));
        var rows = queries.List(new AuditFilter(["env-dev"], false), null, 10).ToDictionary(r => r.Id);

        Assert.Equal(("ui", "10.1.2.3"), (rows[fromUi].Source, rows[fromUi].SourceAddress));
        Assert.Equal(("cli", (string?)null), (rows[fromCli].Source, rows[fromCli].SourceAddress));
        Assert.Equal(("api", "10.9.9.9"), (rows[fromApi].Source, rows[fromApi].SourceAddress));
        Assert.Equal(("api", (string?)null), (rows[outside].Source, rows[outside].SourceAddress));
        Assert.Null(AuditOrigin.Current);
        Assert.Null(audit.FirstBroken());

        // The address is part of the hash: changing it breaks the chain at that record.
        Sql($"DROP TRIGGER audit_events_no_update; UPDATE audit_events SET source_address = '10.6.6.6' WHERE id = {fromUi};");
        Assert.Equal(fromUi, audit.FirstBroken());
    }

    [Fact]
    public void RF_020_the_auditor_filters_by_environment_action_actor_result_target_and_period_and_reads_by_pages()
    {
        var first = Append(Entry(action: "flow.create"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Append(Entry(action: "flow.version.revert", environment: "env-prod", result: "denied", actor: "bia"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Append(Entry(action: "admin.get_status", environment: null, source: "ui"));
        clock.Advance(TimeSpan.FromMinutes(1));
        var last = Append(Entry(action: "flow.create", actor: "bia"));
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

        long[] Ids(AuditFilter filter) => [.. queries.List(filter, null, 50).Select(r => r.Id)];

        // Only the environments given, and the installation's records only when asked.
        Assert.Equal(2, Ids(new AuditFilter(["env-dev"], false)).Length);
        Assert.Equal(3, Ids(new AuditFilter(["env-dev"], true)).Length);
        Assert.Empty(Ids(new AuditFilter([], false)));
        Assert.Single(Ids(new AuditFilter([], true)));
        var all = new AuditFilter(["env-dev", "env-prod"], true);
        Assert.Equal([last, first], Ids(all with { Action = "flow.create" }));
        Assert.Equal(3, Ids(all with { Action = "flow." }).Length);
        Assert.Equal(2, Ids(all with { Actor = "bia" }).Length);
        Assert.Single(Ids(all with { Result = "denied" }));
        Assert.Single(Ids(all with { Environment = "env-prod" }));
        Assert.Equal(4, Ids(all with { TargetKind = "flow", TargetId = "f1" }).Length);
        Assert.Empty(Ids(all with { TargetId = "f2" }));
        Assert.Equal(2, Ids(all with { From = start + 60_000, To = start + 180_000 }).Length);

        // Newest first by pages; the export is oldest first, in pages of its own size.
        var page = queries.List(all, null, 2);
        Assert.Equal(last, page[0].Id);
        var next = queries.List(all, page[^1].Id, 2);
        Assert.Equal(first, next[^1].Id);
        Assert.Equal([.. Ids(all).Reverse()], queries.Export(all, page: 1).Select(r => r.Id));
        Assert.All(queries.Export(all), r => Assert.False(string.IsNullOrEmpty(r.Hash)));
    }

    [Fact]
    public void RF_020_the_retention_purge_removes_only_older_records_keeps_the_chain_and_records_itself()
    {
        using (var tx = PlatformDatabase.BeginShared(connection))
        {
            Assert.Equal(0, audit.Purge(clock.GetUtcNow().ToUnixTimeMilliseconds(), Core));
            tx.Commit();
        }

        Append(Entry());
        Append(Entry());
        clock.Advance(TimeSpan.FromDays(40));
        var kept = Append(Entry());
        clock.Advance(TimeSpan.FromDays(1));

        long removed;
        using (var tx = PlatformDatabase.BeginShared(connection))
        {
            removed = audit.Purge(clock.GetUtcNow().AddDays(-30).ToUnixTimeMilliseconds(), Core);
            tx.Commit();
        }

        Assert.Equal(2, removed);
        Assert.Equal(1, Count($"id = {kept}"));
        Assert.Equal(0, Count($"id < {kept}"));
        Assert.Equal(1, Count("action = 'audit.purge' AND detail LIKE '%\"removed\":2%'"));
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT last_purged_id, purged_by FROM audit_anchors;";
            using var row = command.ExecuteReader();
            Assert.True(row.Read());
            Assert.Equal((kept - 1, "core"), (row.GetInt64(0), row.GetString(1)));
        }

        // The mark is down again: the trail refuses a removal once more, and the chain holds.
        Assert.Throws<SqliteException>(() => Sql($"DELETE FROM audit_events WHERE id = {kept};"));
        Append(Entry());
        Assert.Null(audit.FirstBroken());
        Assert.Throws<InvalidOperationException>(() => audit.Purge(0, Core));
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
