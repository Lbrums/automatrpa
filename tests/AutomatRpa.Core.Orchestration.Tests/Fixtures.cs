using System.Globalization;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AutomatRpa.Core.Orchestration.Tests;

/// <summary>A clock the test controls (Test strategy, section 8).</summary>
internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Keeps what was logged, to check that a refusal is recorded as an internal error.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, EventId Event, string Message, Exception? Exception)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, eventId, formatter(state, exception), exception));
}

/// <summary>A migrated platform database in its own directory, with the rows a run needs (environment, folder,
/// flow, flow version, agent) and helpers that insert runs, step runs and attempts in their initial state.
/// Ids and values are obviously fake.</summary>
internal sealed class OrchestrationDatabase : IDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly string directory;
    private long sequence;

    public OrchestrationDatabase()
    {
        directory = Directory.CreateTempSubdirectory("arp-orchestration-").FullName;
        var path = Path.Combine(directory, "platform.db");
        new Migrator(Clock).Migrate(path, PlatformMigrations.All);
        Connection = PlatformDatabase.Open(path);
        Transitions = new StateTransitions(Clock, Logger);
        Execute("""
            INSERT INTO environments (id, kind, name) VALUES ('env-test', 'development', 'test');
            INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder-test', 'env-test', 'test', 0);
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at)
              VALUES ('flow-test', 'env-test', 'folder-test', 'sample_flow', 'tester', 0);
            INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at)
              VALUES ('flow-test-v1', 'flow-test', 1, 'fake', 'sha256:00', 'automatrpa/flow/v1', 'cli', 'tester', 0);
            INSERT INTO agents (id, environment_id, name, created_at) VALUES ('agent-test', 'env-test', 'agent-test', 0);
            """);
    }

    public TestClock Clock { get; } = new(Start);

    /// <summary>The data folder for run stores, inside the database's directory.</summary>
    public string DataDirectory => Path.Combine(directory, "data");

    public CapturingLogger<StateTransitions> Logger { get; } = new();

    public SqliteConnection Connection { get; }

    public StateTransitions Transitions { get; }

    /// <summary>Inserts a queued run and records its creation.</summary>
    public string NewRun()
    {
        var id = Next("run");
        var seq = sequence;
        InTransaction(tx =>
        {
            Execute($"""
                INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, queue_seq, trigger_kind, triggered_by,
                                  parameters_hash, requested_at, store_path)
                VALUES ('{id}', 'env-test', 'flow-test', 'flow-test-v1', 'queued', {seq}, 'manual', 'tester', 'sha256:00', 0, 'runs/{id}');
                """, tx);
            Transitions.RecordCreation(tx, EntityKind.Run, id, "created", "tester");
        });
        return id;
    }

    /// <summary>Inserts a pending step run (in a new run unless one is given) and records its creation.</summary>
    public string NewStepRun(string? runId = null, string state = "pending")
    {
        runId ??= NewRun();
        var id = Next("step");
        InTransaction(tx =>
        {
            Execute($"INSERT INTO step_runs (id, run_id, node_id, kind, state) VALUES ('{id}', '{runId}', '{id}', 'step', '{state}');", tx);
            Transitions.RecordCreation(tx, EntityKind.StepRun, id, "created", "system");
        });
        return id;
    }

    /// <summary>Inserts a dispatched attempt (of a new step run unless one is given) and records its creation.</summary>
    public string NewAttempt(string? stepRunId = null)
    {
        stepRunId ??= NewStepRun();
        var id = Next("attempt");
        var seq = sequence;
        InTransaction(tx =>
        {
            Execute($"""
                INSERT INTO attempts (id, step_run_id, number, dispatch_seq, agent_id, state, dispatched_at)
                VALUES ('{id}', '{stepRunId}', 1, {seq}, 'agent-test', 'dispatched', 0);
                """, tx);
            Transitions.RecordCreation(tx, EntityKind.Attempt, id, "dispatch", "system");
        });
        return id;
    }

    /// <summary>A new entity of <paramref name="kind"/> in its first initial state.</summary>
    public string New(EntityKind kind) => kind switch
    {
        EntityKind.Run => NewRun(),
        EntityKind.StepRun => NewStepRun(),
        _ => NewAttempt(),
    };

    /// <summary>Applies one change in its own committed transaction.</summary>
    public long Apply(StateChange change)
    {
        long version = 0;
        InTransaction(tx => version = Transitions.Apply(tx, change));
        return version;
    }

    public void InTransaction(Action<SqliteTransaction> work)
    {
        using var tx = Connection.BeginTransaction();
        work(tx);
        tx.Commit();
    }

    public string? State(EntityKind kind, string id) => Scalar(
        $"SELECT state FROM {Table(kind)} WHERE id = '{id}'") as string;

    public long Count(string sql) => Convert.ToInt64(Scalar(sql), CultureInfo.InvariantCulture);

    public object? Scalar(string sql)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Execute(string sql, SqliteTransaction? transaction = null)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    public static string Table(EntityKind kind) => kind switch
    {
        EntityKind.Run => "runs",
        EntityKind.StepRun => "step_runs",
        _ => "attempts",
    };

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

    private string Next(string prefix) => string.Create(CultureInfo.InvariantCulture, $"{prefix}-{++sequence}");
}
