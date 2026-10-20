using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Automatos.Poc.Common;

// Both candidate platform databases sit behind this interface (DEC-52).
// Choosing one is ADR-004 and is NOT decided by this PoC code.
public interface IDatabase
{
    string Kind { get; }
    DbConnection Open();
    void EnsureSchema();
    // Drops pooled connections after a failure (e.g. database restart).
    void Reset();
}

public static class DatabaseFactory
{
    public static IDatabase Create(string kind, string target) => kind switch
    {
        "sqlite" => new SqliteDatabase(target),
        "postgres" => new PostgresDatabase(target),
        _ => throw new ArgumentException($"unknown database kind '{kind}' (use sqlite or postgres)"),
    };
}

public sealed class SqliteDatabase(string path) : IDatabase
{
    public string Kind => "sqlite";
    public string Path { get; } = path;

    public DbConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Pooling = false,
            DefaultTimeout = 10,
        }.ToString());
        c.Open();
        // WAL + synchronous=FULL: a committed transaction survives a process
        // crash and a power loss (AP-05).
        c.Exec(null, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA busy_timeout=10000;");
        return c;
    }

    public void EnsureSchema()
    {
        using var c = Open();
        Schema.Apply(c, "INTEGER PRIMARY KEY AUTOINCREMENT");
    }

    public void Reset() { }
}

public sealed class PostgresDatabase(string connectionString) : IDatabase
{
    public string Kind => "postgres";

    private readonly string _cs = new NpgsqlConnectionStringBuilder(connectionString)
    {
        Timeout = 5,
        CommandTimeout = 10,
    }.ToString();

    public DbConnection Open()
    {
        var c = new NpgsqlConnection(_cs);
        c.Open();
        return c;
    }

    public void EnsureSchema()
    {
        using var c = Open();
        Schema.Apply(c, "BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY");
    }

    public void Reset() => NpgsqlConnection.ClearAllPools();
}

// Same tables on both databases. Times are UTC Unix milliseconds (RNF-007).
public static class Schema
{
    public static void Apply(DbConnection c, string identityColumn)
    {
        string[] ddl =
        [
            """
            CREATE TABLE IF NOT EXISTS run_requests (
              idempotency_key TEXT PRIMARY KEY,
              run_id TEXT NOT NULL UNIQUE,
              received_at BIGINT NOT NULL)
            """,
            """
            CREATE TABLE IF NOT EXISTS runs (
              run_id TEXT PRIMARY KEY,
              flow TEXT NOT NULL,
              priority BIGINT NOT NULL,
              seq BIGINT NOT NULL UNIQUE,
              status TEXT NOT NULL,
              enqueued_at BIGINT NOT NULL,
              expires_at BIGINT NOT NULL,
              started_at BIGINT,
              finished_at BIGINT,
              failure TEXT)
            """,
            "CREATE INDEX IF NOT EXISTS ix_runs_status ON runs (status, priority, seq)",
            """
            CREATE TABLE IF NOT EXISTS step_runs (
              run_id TEXT NOT NULL,
              step_key TEXT NOT NULL,
              ordinal BIGINT NOT NULL,
              status TEXT NOT NULL,
              idempotent BIGINT NOT NULL,
              current_attempt BIGINT NOT NULL,
              retry_at BIGINT,
              failure_category TEXT,
              finished_at BIGINT,
              PRIMARY KEY (run_id, step_key))
            """,
            "CREATE INDEX IF NOT EXISTS ix_step_runs_status ON step_runs (status)",
            """
            CREATE TABLE IF NOT EXISTS attempts (
              run_id TEXT NOT NULL,
              step_key TEXT NOT NULL,
              attempt_no BIGINT NOT NULL,
              agent_id TEXT NOT NULL,
              session_id TEXT NOT NULL,
              status TEXT NOT NULL,
              failure_category TEXT,
              reason TEXT,
              dispatched_at BIGINT NOT NULL,
              finished_at BIGINT,
              PRIMARY KEY (run_id, step_key, attempt_no))
            """,
            "CREATE INDEX IF NOT EXISTS ix_attempts_status ON attempts (status, agent_id)",
            """
            CREATE TABLE IF NOT EXISTS results (
              result_id TEXT PRIMARY KEY,
              run_id TEXT NOT NULL,
              step_key TEXT NOT NULL,
              attempt_no BIGINT NOT NULL,
              agent_id TEXT NOT NULL,
              outcome TEXT NOT NULL,
              failure_category TEXT,
              accepted_at BIGINT NOT NULL,
              UNIQUE (run_id, step_key, attempt_no))
            """,
            """
            CREATE TABLE IF NOT EXISTS rejected_results (
              result_id TEXT NOT NULL,
              run_id TEXT NOT NULL,
              step_key TEXT NOT NULL,
              attempt_no BIGINT NOT NULL,
              agent_id TEXT NOT NULL,
              reason TEXT NOT NULL,
              received_at BIGINT NOT NULL)
            """,
            """
            CREATE TABLE IF NOT EXISTS agents (
              agent_id TEXT PRIMARY KEY,
              session_id TEXT NOT NULL,
              incarnation_id TEXT NOT NULL,
              connected_at BIGINT NOT NULL)
            """,
            $"""
            CREATE TABLE IF NOT EXISTS transitions (
              id {identityColumn},
              at BIGINT NOT NULL,
              entity TEXT NOT NULL,
              run_id TEXT NOT NULL,
              step_key TEXT,
              attempt_no BIGINT,
              from_status TEXT,
              to_status TEXT NOT NULL,
              reason TEXT)
            """,
            "CREATE INDEX IF NOT EXISTS ix_transitions_entity ON transitions (entity, to_status)",
        ];
        foreach (var sql in ddl) c.Exec(null, sql);
    }
}

public static class DbExtensions
{
    public static int Exec(this DbConnection c, DbTransaction? tx, string sql, params (string Name, object? Value)[] ps)
    {
        using var cmd = Command(c, tx, sql, ps);
        return cmd.ExecuteNonQuery();
    }

    public static object? Scalar(this DbConnection c, DbTransaction? tx, string sql, params (string Name, object? Value)[] ps)
    {
        using var cmd = Command(c, tx, sql, ps);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public static List<T> Query<T>(this DbConnection c, DbTransaction? tx, string sql, Func<DbDataReader, T> map,
        params (string Name, object? Value)[] ps)
    {
        using var cmd = Command(c, tx, sql, ps);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    public static long L(this DbDataReader r, int i) => Convert.ToInt64(r.GetValue(i));
    public static long? NL(this DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i));
    public static string S(this DbDataReader r, int i) => r.GetString(i);
    public static string? NS(this DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static DbCommand Command(DbConnection c, DbTransaction? tx, string sql, (string Name, object? Value)[] ps)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in ps)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    // SQLite only offers serializable transactions; PostgreSQL uses read committed,
    // which is enough because the core is the single writer (AP-04).
    public static DbTransaction BeginWrite(this DbConnection c) =>
        c.BeginTransaction(c is SqliteConnection ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted);
}
