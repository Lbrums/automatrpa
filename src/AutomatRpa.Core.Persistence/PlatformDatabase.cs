using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Persistence;

/// <summary>Opens connections to the platform database with the settings of ADR-004 and the data model: WAL,
/// <c>synchronous=FULL</c> (every acknowledged state change survives a power loss, AP-05) and foreign keys on
/// (they are off by default in SQLite, per connection).</summary>
public static class PlatformDatabase
{
    /// <summary>Oldest SQLite library the schema supports: STRICT tables need 3.37.</summary>
    public static readonly Version MinimumSqliteVersion = new(3, 37, 0);

    /// <summary>Opens a connection, creating the file if needed, and applies the per-connection settings.</summary>
    public static SqliteConnection Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            var version = Version.Parse(connection.ServerVersion);
            if (version < MinimumSqliteVersion)
            {
                throw new InvalidOperationException($"SQLite {version} is older than {MinimumSqliteVersion}, which the schema needs");
            }

            Execute(connection, "PRAGMA journal_mode = WAL;");
            Execute(connection, "PRAGMA synchronous = FULL;");
            Execute(connection, "PRAGMA foreign_keys = ON;");
            Execute(connection, "PRAGMA busy_timeout = 5000;");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SqliteConnection, SqliteTransaction> Current = [];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SqliteConnection, Lock> Gates = [];

    /// <summary>The one lock of <paramref name="connection"/>. A connection serves one call at a time, so every
    /// component that shares it takes this lock around its use: two components that kept locks of their own could
    /// begin transactions on the same connection at once from different threads, and SQLite refuses the second.</summary>
    public static Lock Gate(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Gates.GetValue(connection, _ => new Lock());
    }

    /// <summary>Begins a write transaction (BEGIN IMMEDIATE) that other modules can join through
    /// <see cref="CurrentTransaction"/>. A change that spans two modules (an agent status and its history row,
    /// for example) then commits or rolls back as one, while each module still writes only its own tables
    /// (RNF-020).</summary>
    public static SqliteTransaction BeginShared(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var transaction = connection.BeginTransaction();
        Current.AddOrUpdate(connection, transaction);
        return transaction;
    }

    /// <summary>The transaction begun with <see cref="BeginShared"/> on <paramref name="connection"/>, while it is
    /// still open; null otherwise.</summary>
    public static SqliteTransaction? CurrentTransaction(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Current.TryGetValue(connection, out var transaction) && transaction.Connection is not null ? transaction : null;
    }

    internal static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    internal static T? Scalar<T>(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        var value = command.ExecuteScalar();
        return value is null or DBNull ? default : (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }
}
