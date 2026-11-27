using System.Globalization;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Core.Orchestration.Attempts;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Protocol.Agent.V1;
using DispatchMessage = AutomatRpa.Protocol.Agent.V1.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>The step type versions of the test database: which are idempotent (DEC-22) and their manifests.</summary>
internal sealed class FakeStepTypes(params string[] idempotent) : IStepTypeFacts
{
    /// <summary>A manifest without outputs, for the versions whose results carry none.</summary>
    public const string NoOutputs = """
        {"manifest_version":1,"name":"http.request","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"}}
        """;

    /// <summary>A manifest with typed outputs (CA-004.6).</summary>
    public const string Typed = """
        {"manifest_version":1,"name":"http.request","version":"3.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "outputs":{"total":{"type":"decimal"},"at":{"type":"datetime"},"tags":{"type":"list<string>"}}}
        """;

    /// <summary>A manifest with a table output, an artifact output and a text output (RF-010, CA-004.6).</summary>
    public const string Files = """
        {"manifest_version":1,"name":"http.request","version":"5.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "outputs":{"rows":{"type":"table","columns":[{"name":"n","type":"int"},{"name":"label","type":"string"},{"name":"amount","type":"decimal"},{"name":"ok","type":"bool"}]},
                    "report":{"type":"artifact"},"text":{"type":"string"}}}
        """;

    public bool IsIdempotent(string stepTypeVersionId) => idempotent.Contains(stepTypeVersionId);

    public string? VersionId(string environmentId, string name, string version) => null;

    public string? Manifest(string stepTypeVersionId) => stepTypeVersionId switch
    {
        SessionDatabase.Typed => Typed,
        SessionDatabase.WithFiles => Files,
        SessionDatabase.Idempotent or SessionDatabase.NotIdempotent => NoOutputs,
        _ => null,
    };
}

/// <summary>Keeps log lines in memory, once per position.</summary>
internal sealed class MemoryLogStore : IAttemptLogStore
{
    public Dictionary<string, SortedDictionary<ulong, AttemptLogLine>> Lines { get; } = new(StringComparer.Ordinal);

    public ulong Append(AttemptKey attempt, IReadOnlyList<AttemptLogLine> lines)
    {
        if (!Lines.TryGetValue(attempt.AttemptId, out var stored))
        {
            Lines[attempt.AttemptId] = stored = [];
        }

        foreach (var line in lines)
        {
            stored.TryAdd(line.Seq, line);
        }

        ulong through = 0;
        while (stored.ContainsKey(through + 1))
        {
            through++;
        }

        return through;
    }
}

/// <summary>A migrated platform database with two agents of the development environment (certificates
/// <c>fp-agent-a</c> and <c>fp-agent-b</c>), one with a revoked credential (<c>fp-revoked</c>), two step types
/// (one idempotent) and a hub over the real ledger. Values are obviously fake.</summary>
internal sealed class SessionDatabase : IDisposable
{
    public const string Idempotent = "stv-idempotent";
    public const string NotIdempotent = "stv-plain";

    /// <summary>A version whose manifest declares typed outputs (CA-004.6).</summary>
    public const string Typed = "stv-typed";

    /// <summary>A version whose manifest declares table and artifact outputs (RF-010).</summary>
    public const string WithFiles = "stv-files";

    /// <summary>A version the catalog cannot give a manifest for.</summary>
    public const string Unknown = "stv-unknown";

    private readonly string directory;
    private int steps;

    public SessionDatabase(AgentSessionOptions? options = null, bool withAudit = true)
    {
        directory = Directory.CreateTempSubdirectory("arp-session-").FullName;
        var path = Path.Combine(directory, "platform.db");
        new Migrator(Clock).Migrate(path, PlatformMigrations.All);
        Connection = PlatformDatabase.Open(path);
        Execute("""
            INSERT INTO environments (id, kind, name) VALUES ('env-dev', 'development', 'dev');
            INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder', 'env-dev', 'f', 0);
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('flow', 'env-dev', 'folder', 'sample', 't', 0);
            INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at)
              VALUES ('flow-v1', 'flow', 1, 'fake', 'sha256:00', 'automatrpa/flow/v1', 'cli', 't', 0);
            INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, queue_seq, trigger_kind, triggered_by, parameters_hash, requested_at, store_path)
              VALUES ('run', 'env-dev', 'flow', 'flow-v1', 'queued', 1, 'manual', 't', 'sha256:00', 0, 'runs/run');
            INSERT INTO step_types (id, environment_id, name, origin, created_at) VALUES ('st', 'env-dev', 'http.request', 'standard', 0);
            INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, idempotent, created_by, created_at)
              VALUES ('stv-idempotent', 'st', '1.0.0', '{}', 'h', 'h', '1', 1, 't', 0), ('stv-plain', 'st', '2.0.0', '{}', 'h', 'h', '1', 0, 't', 0),
              ('stv-typed', 'st', '3.0.0', '{}', 'h', 'h', '1', 0, 't', 0), ('stv-unknown', 'st', '4.0.0', '{}', 'h', 'h', '1', 0, 't', 0),
              ('stv-files', 'st', '5.0.0', '{}', 'h', 'h', '1', 0, 't', 0);
            INSERT INTO agents (id, environment_id, name, created_at) VALUES ('agent-a', 'env-dev', 'a', 0), ('agent-b', 'env-dev', 'b', 0), ('agent-c', 'env-dev', 'c', 0);
            INSERT INTO agent_credentials (id, agent_id, fingerprint, issued_by_os_user, issued_at, expires_at, revoked_at) VALUES
              ('cred-a', 'agent-a', 'fp-agent-a', 'admin', 0, 9999999999999, NULL),
              ('cred-b', 'agent-b', 'fp-agent-b', 'admin', 0, 9999999999999, NULL),
              ('cred-c', 'agent-c', 'fp-revoked', 'admin', 0, 9999999999999, 1);
            """);
        Data = new RunDataRoot(Path.Combine(directory, "data"));
        RunStore.Create(Data.RunDirectory("runs/run"), "run", "sample", 1, Clock.GetUtcNow(), []).Dispose();
        var transitions = new StateTransitions(Clock, NullLogger<StateTransitions>.Instance);
        Ledger = new AttemptLedger(Connection, transitions, new FakeStepTypes(Idempotent), Clock, NullLogger<AttemptLedger>.Instance, Data);
        this.options = options;
        this.withAudit = withAudit;
        Hub = NewHub();
    }

    private readonly AgentSessionOptions? options;
    private readonly bool withAudit;

    private AgentSessionHub NewHub() => new(Connection, Ledger, new AgentStateHistory(Connection, Clock), Logs, options ?? new AgentSessionOptions(), Clock,
        withAudit ? new AutomatRpa.Core.Audit.AuditTrail(Connection, Clock) : null);

    /// <summary>A core restart: a new hub on the same database, with no session in memory.</summary>
    public void Restart() => Hub = NewHub();

    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));

    public SqliteConnection Connection { get; }

    public AttemptLedger Ledger { get; }

    /// <summary>The data folder, with the run store of the one run.</summary>
    public RunDataRoot Data { get; }

    /// <summary>Opens the run store of the one run.</summary>
    public RunStore OpenRunStore() => RunStore.Open(Data.RunDirectory("runs/run"));

    public MemoryLogStore Logs { get; } = new();

    public AgentSessionHub Hub { get; private set; }

    public static AgentMessage Hello(uint protocol = 1, string version = "1.0.0", ulong lastDispatchSeq = 0, params AttemptRef[] inFlight)
    {
        var hello = new Hello { ProtocolVersion = protocol, AgentVersion = version, IncarnationId = "inc-1", Slots = 2, LastDispatchSeq = lastDispatchSeq };
        hello.Capabilities.Add("python-3.12");
        hello.InFlight.AddRange(inFlight);
        return new AgentMessage { Hello = hello };
    }

    public static AgentMessage Heartbeat(long sentAt, ulong lastDispatchSeq, params AttemptRef[] inFlight)
    {
        var heartbeat = new Heartbeat { SentAtAgentMs = sentAt, LastDispatchSeq = lastDispatchSeq };
        heartbeat.InFlight.AddRange(inFlight);
        return new AgentMessage { Heartbeat = heartbeat };
    }

    public static AgentMessage Result(string resultId, AttemptRef attempt, Outcome outcome = Outcome.Succeeded, string outputsJson = "{}") =>
        new() { Result = new StepResult { ResultId = resultId, Attempt = attempt, Outcome = outcome, OutputsJson = outputsJson, FinishedAtUnixMs = 1 } };

    public AgentSession Connect(string fingerprint = "fp-agent-a")
    {
        var outcome = Hub.Open(fingerprint, Hello());
        Assert.Equal(CoreMessage.BodyOneofCase.Welcome, outcome.Replies[0].BodyCase);
        return outcome.Session!;
    }

    /// <summary>A pending step run of the run, of the given step type version.</summary>
    public string NewStepRun(string stepTypeVersion = NotIdempotent)
    {
        var id = string.Create(CultureInfo.InvariantCulture, $"step-{++steps}");
        Execute($"INSERT INTO step_runs (id, run_id, node_id, kind, state, step_type_version_id) VALUES ('{id}', 'run', '{id}', 'step', 'pending', '{stepTypeVersion}');");
        return id;
    }

    /// <summary>Dispatches a new step run to the session's agent and reports it started.</summary>
    public AttemptRef Running(AgentSession session, string stepTypeVersion = NotIdempotent)
    {
        var dispatch = Hub.Dispatch(session, NewStepRun(stepTypeVersion), new DispatchMessage()).Dispatch;
        Assert.Empty(Hub.Receive(session, new AgentMessage { Started = new AttemptStarted { Attempt = dispatch.Attempt } }));
        return dispatch.Attempt;
    }

    public object? Scalar(string sql)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    public void Execute(string sql)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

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
}
