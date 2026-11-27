using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Orchestration.Queue;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>A clock the test controls (Test strategy, section 8).</summary>
internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>A migrated platform database with one environment, two flows with a version each, and run queues over
/// it. The flow <c>flow-test</c> has the overlap policy <c>allow</c> without a limit of its own, so only the global
/// limit applies to it; <c>flow-other</c> has no settings (the defaults). Values are obviously fake.</summary>
internal sealed class QueueDatabase : IDisposable
{
    private readonly string directory;
    private readonly List<SqliteConnection> connections = [];

    public QueueDatabase()
    {
        directory = Directory.CreateTempSubdirectory("arp-queue-").FullName;
        Path = System.IO.Path.Combine(directory, "platform.db");
        new Migrator(Clock).Migrate(Path, PlatformMigrations.All);
        using var c = PlatformDatabase.Open(Path);
        using var command = c.CreateCommand();
        command.CommandText = """
            INSERT INTO environments (id, kind, name) VALUES ('env-test', 'development', 'test');
            INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder-test', 'env-test', 'test', 0);
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at)
              VALUES ('flow-test', 'env-test', 'folder-test', 'sample_flow', 'tester', 0);
            INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at)
              VALUES ('flow-test-v1', 'flow-test', 1, 'fake', 'sha256:00', 'automatrpa/flow/v1', 'cli', 'tester', 0);
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at)
              VALUES ('flow-other', 'env-test', 'folder-test', 'other_flow', 'tester', 0);
            INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at)
              VALUES ('flow-other-v1', 'flow-other', 1, 'fake', 'sha256:00', 'automatrpa/flow/v1', 'cli', 'tester', 0);
            INSERT INTO flow_settings (flow_id, overlap_policy, updated_by, updated_at) VALUES ('flow-test', 'allow', 'tester', 0);
            """;
        command.ExecuteNonQuery();
    }

    public string Path { get; }

    /// <summary>The data folder the queues create run stores in.</summary>
    public string DataDirectory => System.IO.Path.Combine(directory, "data");

    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));

    /// <summary>A queue on its own connection, as each core worker would have.</summary>
    public RunQueueStore Queue() => QueueWithConnection().Queue;

    /// <summary>A queue on its own connection, and the connection, for an audit trail that joins its transactions.</summary>
    public (RunQueueStore Queue, SqliteConnection Connection) QueueWithConnection()
    {
        var connection = PlatformDatabase.Open(Path);
        connections.Add(connection);
        return (new RunQueueStore(connection, new StateTransitions(Clock, NullLogger<StateTransitions>.Instance), Clock, new RunDataRoot(DataDirectory)),
            connection);
    }

    /// <summary>Closes every connection of the queues, as a stop of the core does.</summary>
    public void CloseQueues()
    {
        foreach (var c in connections)
        {
            c.Dispose();
        }

        connections.Clear();
        SqliteConnection.ClearAllPools();
    }

    public static RunRequest Request(RunPriority priority, string flow = "flow-test") =>
        new("env-test", flow, flow + "-v1", priority, TriggerKind.Api, "service:test-client", "sha256:00");

    /// <summary>Sets the settings of <paramref name="flow"/> as the API would (RF-008).</summary>
    public void Settings(string flow, string policy, long? limit = null, long? waitMs = null, string priority = "normal")
    {
        using var c = PlatformDatabase.Open(Path);
        new FlowSettingsStore(c, Clock).Write(flow, new FlowSettingsRecord(limit, policy, waitMs, priority), null, "tester");
    }

    public object? Scalar(string sql)
    {
        using var c = PlatformDatabase.Open(Path);
        using var command = c.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Execute(string sql)
    {
        using var c = PlatformDatabase.Open(Path);
        using var command = c.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        foreach (var c in connections)
        {
            c.Dispose();
        }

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
