using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Vault.Tests;

/// <summary>The audit trail the vault writes to (RF-020): append-only, in the caller's transaction, chained by
/// hash (P1, provisional default of the Data model).</summary>
public sealed class AuditTrailTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("arp-audit-").FullName;
    private readonly SqliteConnection connection;
    private readonly AuditTrail audit;

    public AuditTrailTests()
    {
        var database = Path.Combine(directory, "platform.db");
        new Migrator(TimeProvider.System).Migrate(database, PlatformMigrations.All);
        connection = PlatformDatabase.Open(database);
        audit = new AuditTrail(connection, TimeProvider.System);
    }

    public void Dispose()
    {
        connection.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    private static AuditEntry Entry(string action = "secret.deliver", string actorKind = "system", string source = "system", string result = "allowed",
        string detail = "{}") => new(actorKind, null, "core", action, "secret", "s1", "erp-api", "env-prod", source, result, "run-1", detail);

    private long Append(AuditEntry entry, bool commit = true)
    {
        using var tx = PlatformDatabase.BeginShared(connection);
        var id = audit.Append(entry);
        if (commit)
        {
            tx.Commit();
        }

        return id;
    }

    private void Sql(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void RF_020_records_chain_by_hash_and_a_changed_record_breaks_the_chain()
    {
        var first = Append(Entry());
        var second = Append(Entry(result: "denied"));
        var third = Append(Entry(detail: """{"code":"x"}"""));

        Assert.True(third > second && second > first);
        Assert.Null(audit.FirstBroken());

        // An edit made around the append-only trigger, as someone with the file could do.
        Sql($"DROP TRIGGER audit_events_no_update; UPDATE audit_events SET result = 'allowed' WHERE id = {second};");

        Assert.Equal(second, audit.FirstBroken());
    }

    [Fact]
    public void RF_020_a_removed_record_breaks_the_chain_and_a_purge_continues_from_its_anchor()
    {
        Append(Entry());
        var second = Append(Entry());
        var third = Append(Entry());

        Sql($"DROP TRIGGER IF EXISTS audit_events_no_delete; DELETE FROM audit_events WHERE id = {second};");
        Assert.Equal(third, audit.FirstBroken());

        Sql($"""
            INSERT INTO audit_anchors (last_purged_id, last_purged_hash, purged_at, purged_by)
              SELECT id, hash, 0, 'test' FROM audit_events WHERE id = {third};
            DELETE FROM audit_events;
            """);
        Append(Entry());
        Append(Entry());

        Assert.Null(audit.FirstBroken());
    }

    [Fact]
    public void RF_020_a_record_is_written_only_inside_the_shared_transaction_and_rolls_back_with_it()
    {
        Assert.Throws<InvalidOperationException>(() => audit.Append(Entry()));

        Append(Entry(), commit: false);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM audit_events;";
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Theory]
    [InlineData("robot", "system", "allowed", "{}")]
    [InlineData("system", "email", "allowed", "{}")]
    [InlineData("system", "system", "maybe", "{}")]
    [InlineData("system", "system", "allowed", "[]")]
    public void RF_020_a_record_with_an_unknown_actor_source_result_or_a_detail_that_is_not_an_object_is_refused(
        string actorKind, string source, string result, string detail)
    {
        using var tx = PlatformDatabase.BeginShared(connection);

        Assert.Throws<ArgumentException>(() => audit.Append(Entry(actorKind: actorKind, source: source, result: result, detail: detail)));
    }
}
