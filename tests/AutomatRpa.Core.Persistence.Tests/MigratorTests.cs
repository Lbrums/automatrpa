using System.Text.RegularExpressions;
using AutomatRpa.Core.Persistence.Migrations;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Persistence.Tests;

public partial class MigratorTests
{
    private static int Current => PlatformMigrations.All[^1].Version;

    private static readonly DateTimeOffset Now = new(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);

    [GeneratedRegex(@"^CREATE\s+(?:VIRTUAL\s+)?TABLE\s+(\w+)", RegexOptions.Multiline)]
    private static partial Regex CreateTable();

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void ADR_004_empty_database_gets_the_accepted_schema()
    {
        using var db = new TempDatabase();
        var result = new Migrator(new FixedClock(Now)).Migrate(db.Path, PlatformMigrations.All);

        Assert.Equal(new MigrationResult(0, Current, null), result);
        using var c = PlatformDatabase.Open(db.Path);
        var expected = PlatformMigrations.All.SelectMany(m => CreateTable().Matches(m.Sql)).Select(m => m.Groups[1].Value).ToHashSet();
        foreach (var table in expected)
        {
            Assert.Equal(1, Scalar(c, $"SELECT count(*) FROM sqlite_schema WHERE name = '{table}'"));
        }

        Assert.True(expected.Count > 50, $"only {expected.Count} tables found in the migration");
        Assert.Equal(Now.ToUnixTimeMilliseconds(), Scalar(c, "SELECT applied_at FROM schema_migrations WHERE version = 1"));
        Assert.Equal(0, Scalar(c, "SELECT count(*) FROM pragma_foreign_key_check"));
        using var integrity = c.CreateCommand();
        integrity.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", integrity.ExecuteScalar());
    }

    [Fact]
    public void ADR_004_connections_use_wal_full_sync_and_foreign_keys()
    {
        using var db = new TempDatabase();
        using var c = PlatformDatabase.Open(db.Path);
        using var mode = c.CreateCommand();
        mode.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", mode.ExecuteScalar());
        Assert.Equal(2, Scalar(c, "PRAGMA synchronous"));
        Assert.Equal(1, Scalar(c, "PRAGMA foreign_keys"));
        Assert.True(Version.Parse(c.ServerVersion) >= PlatformDatabase.MinimumSqliteVersion);
    }

    [Fact]
    public void RF_019_upgrading_the_M2_schema_preserves_users_and_adds_durable_login_windows()
    {
        using var db = new TempDatabase();
        var migrator = new Migrator(new FixedClock(Now));
        migrator.Migrate(db.Path, [PlatformMigrations.All[0]]);
        using (var initial = PlatformDatabase.Open(db.Path))
        using (var insert = initial.CreateCommand())
        {
            insert.CommandText = "INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES ('fake-id', 'fake-user', 'Fake User', 'local', 'fake-hash', 0)";
            insert.ExecuteNonQuery();
        }

        var result = migrator.Migrate(db.Path, PlatformMigrations.All);
        Assert.Equal(1, result.FromVersion);
        Assert.Equal(Current, result.ToVersion);
        Assert.NotNull(result.BackupFile);
        Assert.True(File.Exists(result.BackupFile));
        using var upgraded = PlatformDatabase.Open(db.Path);
        Assert.Equal(1, Scalar(upgraded, "SELECT COUNT(*) FROM users WHERE id = 'fake-id' AND password_hash = 'fake-hash'"));
        Assert.Equal(0, Scalar(upgraded, "SELECT COUNT(*) FROM auth_login_failures"));
        Assert.Equal(0, Scalar(upgraded, "SELECT COUNT(*) FROM pragma_foreign_key_check"));
    }

    [Fact]
    public void RNF_010_running_again_changes_nothing()
    {
        using var db = new TempDatabase();
        var migrator = new Migrator(new FixedClock(Now));
        migrator.Migrate(db.Path, PlatformMigrations.All);
        var again = migrator.Migrate(db.Path, PlatformMigrations.All);
        Assert.Equal(new MigrationResult(Current, Current, null), again);
    }

    [Fact]
    public void RNF_010_pending_migration_runs_after_an_online_backup()
    {
        using var db = new TempDatabase();
        var migrator = new Migrator(new FixedClock(Now));
        migrator.Migrate(db.Path, PlatformMigrations.All);
        Migration[] withNext = [.. PlatformMigrations.All, new(Current + 1, "test step", "CREATE TABLE test_next (id TEXT PRIMARY KEY) STRICT;")];

        var result = migrator.Migrate(db.Path, withNext);

        Assert.Equal(Current, result.FromVersion);
        Assert.Equal(Current + 1, result.ToVersion);
        Assert.NotNull(result.BackupFile);
        Assert.True(File.Exists(result.BackupFile));
        using (var backup = new SqliteConnection($"Data Source={result.BackupFile};Pooling=False"))
        {
            backup.Open();
            Assert.Equal(Current, Scalar(backup, "SELECT max(version) FROM schema_migrations"));
            Assert.Equal(0, Scalar(backup, "SELECT count(*) FROM sqlite_schema WHERE name = 'test_next'"));
        }

        using var c = PlatformDatabase.Open(db.Path);
        Assert.Equal(Current + 1, Migrator.CurrentVersion(c));
        using var recorded = c.CreateCommand();
        recorded.CommandText = $"SELECT backup_file FROM schema_migrations WHERE version = {Current + 1}";
        Assert.Equal(result.BackupFile, recorded.ExecuteScalar());
    }

    [Fact]
    public void RNF_010_failed_migration_leaves_the_previous_version_intact()
    {
        using var db = new TempDatabase();
        var migrator = new Migrator(new FixedClock(Now));
        migrator.Migrate(db.Path, PlatformMigrations.All);
        Migration[] broken = [.. PlatformMigrations.All, new(Current + 1, "broken", "CREATE TABLE half_done (id TEXT) STRICT; THIS IS NOT SQL;")];

        Assert.Throws<SqliteException>(() => migrator.Migrate(db.Path, broken));

        using var c = PlatformDatabase.Open(db.Path);
        Assert.Equal(Current, Migrator.CurrentVersion(c));
        Assert.Equal(0, Scalar(c, "SELECT count(*) FROM sqlite_schema WHERE name = 'half_done'"));
    }

    [Fact]
    public void RNF_010_database_newer_than_the_code_is_refused()
    {
        using var db = new TempDatabase();
        var migrator = new Migrator(new FixedClock(Now));
        migrator.Migrate(db.Path, [.. PlatformMigrations.All, new(Current + 1, "future", "SELECT 1;")]);

        var error = Assert.Throws<InvalidOperationException>(() => migrator.Migrate(db.Path, PlatformMigrations.All));
        Assert.Contains("newer than this version", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RNF_010_migrations_must_be_numbered_without_gaps()
    {
        using var db = new TempDatabase();
        Migration[] gap = [.. PlatformMigrations.All, new(Current + 2, "gap", "SELECT 1;")];
        Assert.Throws<InvalidOperationException>(() => new Migrator(new FixedClock(Now)).Migrate(db.Path, gap));
    }
}
