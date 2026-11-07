using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Persistence.Migrations;

/// <summary>What a migration run did.</summary>
/// <param name="FromVersion">Schema version found before the run (0 for an empty database).</param>
/// <param name="ToVersion">Schema version after the run.</param>
/// <param name="BackupFile">Backup taken before migrating an existing database, or null.</param>
public sealed record MigrationResult(int FromVersion, int ToVersion, string? BackupFile);

/// <summary>Brings the platform database to the latest schema, forward only (RNF-010): every pending
/// migration runs in its own transaction, together with its row in <c>schema_migrations</c>, so a failure
/// leaves the previous version intact. Before migrating a database that already has data, an online backup is
/// written next to it and recorded. A database newer than this code is refused: returning to an older version
/// is done by restoring a backup, never by migrating down.</summary>
public sealed class Migrator(TimeProvider clock)
{
    /// <summary>Applies the pending migrations to the database at <paramref name="path"/>.</summary>
    public MigrationResult Migrate(string path, IReadOnlyList<Migration> migrations)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        Validate(migrations);
        using var connection = PlatformDatabase.Open(path);
        var current = CurrentVersion(connection);
        var latest = migrations.Count == 0 ? 0 : migrations[^1].Version;
        if (current > latest)
        {
            throw new InvalidOperationException(
                $"the database is at schema version {current}, newer than this version of the core ({latest}); restore a backup or install a newer core");
        }

        var pending = migrations.Where(m => m.Version > current).ToList();
        if (pending.Count == 0)
        {
            return new MigrationResult(current, current, null);
        }

        string? backup = null;
        if (current > 0)
        {
            backup = Backup(connection, path, current);
        }

        foreach (var migration in pending)
        {
            Apply(connection, migration, backup);
        }

        return new MigrationResult(current, latest, backup);
    }

    /// <summary>The schema version recorded in the database, 0 when it has no schema yet.</summary>
    public static int CurrentVersion(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var hasTable = PlatformDatabase.Scalar<long>(connection,
            "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'schema_migrations';") > 0;
        return hasTable ? (int)PlatformDatabase.Scalar<long>(connection, "SELECT coalesce(max(version), 0) FROM schema_migrations;") : 0;
    }

    private static void Validate(IReadOnlyList<Migration> migrations)
    {
        for (var i = 0; i < migrations.Count; i++)
        {
            if (migrations[i].Version != i + 1)
            {
                throw new InvalidOperationException($"migrations must be numbered 1..n without gaps; found {migrations[i].Version} at position {i + 1}");
            }
        }
    }

    private void Apply(SqliteConnection connection, Migration migration, string? backup)
    {
        // BEGIN IMMEDIATE takes the write lock up front: the core is the single writer (AP-04).
        using var transaction = connection.BeginTransaction(deferred: false);
        PlatformDatabase.Execute(connection, migration.Sql, transaction);
        using var record = connection.CreateCommand();
        record.Transaction = transaction;
        record.CommandText = """
            INSERT INTO schema_migrations (version, description, applied_at, backup_file)
            VALUES ($version, $description, $applied_at, $backup)
            ON CONFLICT (version) DO UPDATE SET
              description = excluded.description, applied_at = excluded.applied_at, backup_file = excluded.backup_file;
            """;
        record.Parameters.AddWithValue("$version", migration.Version);
        record.Parameters.AddWithValue("$description", migration.Description);
        record.Parameters.AddWithValue("$applied_at", clock.GetUtcNow().ToUnixTimeMilliseconds());
        record.Parameters.AddWithValue("$backup", (object?)backup ?? DBNull.Value);
        record.ExecuteNonQuery();
        transaction.Commit();
    }

    private string Backup(SqliteConnection connection, string path, int version)
    {
        var stamp = clock.GetUtcNow().ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var target = $"{path}.v{version}.{stamp}.bak";
        using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString());
        destination.Open();
        connection.BackupDatabase(destination);
        return target;
    }
}
