using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Orchestration.Queue;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Dispatch;
using AutomatRpa.Core.Vault;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Protocol.Agent.V1;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomatRpa.Integration.Tests;

/// <summary>A flow run end to end without a user interface (M1): published, queued, taken out of the queue under
/// the global limit, its steps dispatched over the real transport to an agent that runs real step processes,
/// their results recorded, and the run completed (RF-002, RF-008, RF-009, RF-023, ADR-007).</summary>
public sealed class RunEndToEndTests : IDisposable
{
    private const string Echo = """
        {"manifest_version":1,"name":"test.echo","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},"capabilities":["python-3.12"],
         "inputs":{"message":{"type":"string","required":true}},
         "outputs":{"echo":{"type":"string"},"length":{"type":"int"}},
         "credentials":{"auth":{"kinds":["token"]}}}
        """;

    private const string Add = """
        {"manifest_version":1,"name":"test.add","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "inputs":{"a":{"type":"decimal","required":true},"b":{"type":"decimal","required":true}},
         "outputs":{"total":{"type":"decimal"}}}
        """;

    private static readonly string Flow = """
        schema: automatrpa/flow/v1
        id: greet_and_sum
        params:
          name: { type: string, required: true }
          amount: { type: decimal, required: true }
        steps:
          - id: greet
            uses: test.echo@1.0.0
            with:
              message: ${{ params.name }}
          - id: sum
            uses: test.add@1.0.0
            with:
              a: ${{ params.amount }}
              b: ${{ decimal(steps.greet.outputs.length) }}
        outputs:
          total: ${{ steps.sum.outputs.total }}
        """.ReplaceLineEndings("\n");

    private const string FakeToken = "FAKE-E2E-TOKEN-7f3a-xyzzy";

    private static readonly string FlowWithCredential = Flow.Replace("""
              message: ${{ params.name }}
        """, """
              message: ${{ params.name }}
            credentials: { auth: erp-api }
        """, StringComparison.Ordinal);

    private readonly string agentState = Directory.CreateTempSubdirectory("arp-e2e-agent-").FullName;
    private readonly string attempts = Directory.CreateTempSubdirectory("arp-e2e-attempts-").FullName;
    private readonly string vaultDirectory = Directory.CreateTempSubdirectory("arp-e2e-vault-").FullName;
    private readonly RSA protector = RSA.Create(2048);
    private VaultStore? vault;
    private readonly List<SqliteConnection> connections = [];

    public void Dispose()
    {
        foreach (var connection in connections)
        {
            connection.Dispose();
        }

        vault?.Dispose();
        protector.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var dir in new[] { agentState, attempts, vaultDirectory })
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // A step process may still hold its directory for a moment on Windows.
            }
        }
    }

    private SqliteConnection Open(CoreServer core)
    {
        var connection = PlatformDatabase.Open(core.DatabasePath);
        connections.Add(connection);
        return connection;
    }

    /// <summary>The core's side: catalog, publication, queue, engine and scheduling loop, each on its own
    /// connection as the host would give them.</summary>
    private (SchedulingLoop Loop, RunQueueStore Queue, string FlowId, string VersionId) Core(CoreServer core, string flow, bool authorize, string secretEnvironment = "env-dev")
    {
        var clock = TimeProvider.System;
        using (var seed = Open(core).CreateCommand())
        {
            seed.CommandText = $"""
                INSERT INTO step_types (id, environment_id, name, origin, created_at) VALUES ('st-echo', 'env-dev', 'test.echo', 'custom', 0), ('st-add', 'env-dev', 'test.add', 'custom', 0);
                INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, created_by, created_at)
                  VALUES ('stv-echo', 'st-echo', '1.0.0', '{Echo}', 'h', 'h', '1', 't', 0), ('stv-add', 'st-add', '1.0.0', '{Add}', 'h', 'h', '1', 't', 0);
                """;
            seed.ExecuteNonQuery();
        }

        var transitions = new StateTransitions(clock, NullLogger<StateTransitions>.Instance);
        var published = new FlowPublisher(Open(core), new InMemoryStepTypeCatalog([StepTypeManifest.Parse(Echo), StepTypeManifest.Parse(Add)]), clock)
            .Publish(new FlowPublishRequest("env-dev", "folder", "greet.flow.yaml", Encoding.UTF8.GetBytes(flow), FlowOrigin.Cli, "tester"));
        Assert.True(published.IsPublished);
        var secrets = Secrets(Open(core), published.FlowId!, authorize, secretEnvironment);

        var queue = new RunQueueStore(Open(core), transitions, clock, core.Data);
        var engineConnection = Open(core);
        var engine = new RunEngine(engineConnection, transitions, new CatalogStepTypes(engineConnection), new CelExpressionEvaluator(), core.Data, clock,
            NullLogger<RunEngine>.Instance);
        var steps = new StepDispatcher(engine, core.Hub, new CatalogStepTypes(engineConnection), core.Channel.DispatchAsync, secrets: secrets);
        var loop = new SchedulingLoop(new RunDispatcher(queue, new DispatchLimits(4)), steps, () => core.Channel.CheckLostAsync());
        return (loop, queue, published.FlowId!, published.VersionId!);
    }

    /// <summary>A real vault store with the secret <c>erp-api</c>, a token, authorized for the flow only when
    /// <paramref name="authorize"/> (RF-011). The protector is an RSA key held by the test.</summary>
    private SecretService Secrets(SqliteConnection connection, string flowId, bool authorize, string environmentId)
    {
        var clock = TimeProvider.System;
        var path = Path.Combine(vaultDirectory, VaultStore.FileName);
        VaultStore.Create(path, new ProtectorKey("test", "p", protector.ExportSubjectPublicKeyInfo()), RecoveryKey.Create("fake recovery passphrase e2e").PublicKey, clock);
        vault = VaultStore.Open(path, new Keys(protector), clock);
        var service = new SecretService(connection, vault, new AuditTrail(connection, clock), new EnvironmentKinds(connection), clock);
        var admin = new AuditActor("os_user", null, "FAKE\\admin", "cli");
        service.Create(environmentId, "erp-api", "token", Encoding.UTF8.GetBytes($$"""{"token":"{{FakeToken}}"}"""), allFlows: false, admin);
        if (authorize && environmentId == "env-dev")
        {
            service.Authorize(environmentId, "erp-api", flowId, admin);
        }

        return service;
    }

    private static RunRequest Request(string flowId, string versionId, string name) => new(
        "env-dev", flowId, versionId, RunPriority.Normal, TriggerKind.Api, "tester", "sha256:00",
        [new RunParameterValue("name", "string", JsonValue.Create(name).ToJsonString()), new RunParameterValue("amount", "decimal", "\"10.50\"")]);

    private static async Task Until(Func<bool> condition, Func<string> what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"timed out waiting until {what()}");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private async Task<string> RunToTheEnd(CoreServer core, string name, string? flow = null, bool authorize = true, IStepLogSink? logs = null, string secretEnvironment = "env-dev")
    {
        var (loop, queue, flowId, versionId) = Core(core, flow ?? Flow, authorize, secretEnvironment);
        var runId = queue.Enqueue(Request(flowId, versionId, name));
        var launcher = new StepProcessLauncher(new FlowSteps(), attempts, logs ?? new NoLogs(), TimeProvider.System);
        var agent = core.Agent(CoreServer.AgentA, new AttemptRunner(launcher, new AgentStateStore(agentState), 2, TimeProvider.System));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var agentRunning = agent.RunAsync(stop.Token);
        var loopRunning = loop.RunAsync(TimeSpan.FromMilliseconds(100), stop.Token);
        try
        {
            await Until(() => core.Scalar($"SELECT state FROM runs WHERE id = '{runId}'") is "succeeded" or "failed",
                () => $"the run ends; now: {Dump(core, runId)}; sessions: {string.Join(",", core.Hub.OpenSessions().Select(o => $"{o.Session.AgentId}/{o.Session.EnvironmentId}/{o.Session.Slots}/{string.Join("+", o.Session.Capabilities)}/{o.Running}"))}; loop: {loopRunning.Exception?.InnerException?.ToString() ?? loopRunning.Status.ToString()}");
            return runId;
        }
        finally
        {
            await stop.CancelAsync();
            await agentRunning;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loopRunning);
        }
    }

    [Fact]
    public async Task RF_002_a_published_flow_runs_end_to_end_through_the_queue_the_agent_and_its_step_processes()
    {
        await using var core = await CoreServer.StartAsync();

        var runId = await RunToTheEnd(core, "Ana");

        Assert.Equal("succeeded", core.Scalar($"SELECT state FROM runs WHERE id = '{runId}'"));
        Assert.Equal(2L, core.Scalar($"SELECT count(*) FROM step_runs WHERE run_id = '{runId}' AND state = 'succeeded'"));
        Assert.Equal(2L, core.Scalar($"SELECT count(*) FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}' AND a.state = 'succeeded'"));
        using var store = RunStore.Open(core.Data.RunDirectory((string)core.Scalar($"SELECT store_path FROM runs WHERE id = '{runId}'")!));
        Assert.Equal(("succeeded", """{"total":"13.50"}"""), (store.Result()!.Value.Status, store.Result()!.Value.OutputsJson));
        // Every state change has its history row (CA-023.2): queued, running, succeeded for the run.
        Assert.Equal(["queued", "running", "succeeded"], History(core, runId));
    }

    [Fact]
    public async Task RF_023_a_step_that_fails_ends_the_run_and_the_next_step_never_runs()
    {
        await using var core = await CoreServer.StartAsync();

        var runId = await RunToTheEnd(core, "boom");

        Assert.Equal(("failed", "permanent"), (core.Scalar($"SELECT state FROM runs WHERE id = '{runId}'"), core.Scalar($"SELECT failure_category FROM runs WHERE id = '{runId}'")));
        // DEC-120: the next step is never reached, so it has no step run.
        Assert.Null(core.Scalar($"SELECT state FROM step_runs WHERE run_id = '{runId}' AND node_id = 'sum'"));
        using var store = RunStore.Open(core.Data.RunDirectory((string)core.Scalar($"SELECT store_path FROM runs WHERE id = '{runId}'")!));
        // The attempt that failed: an earlier dispatch of the same step may have been refused (the lease is valid
        // only once the first heartbeat is acknowledged, ADR-007 rules 3 and 9), which is slower on Windows.
        var greet = (string?)core.Scalar($"SELECT a.id FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}' AND s.node_id = 'greet' AND a.state = 'failed'");
        Assert.True(greet is not null, Dump(core, runId));
        Assert.Equal("the fake step was told to fail", store.Error(greet)!.Message);
    }

    [Fact]
    public async Task CA_011_4_an_authorized_step_receives_its_secret_over_stdin_and_every_log_shows_it_masked()
    {
        await using var core = await CoreServer.StartAsync();
        var logs = new Logs();

        var runId = await RunToTheEnd(core, "Ana", FlowWithCredential, logs: logs);

        Assert.Equal("succeeded", core.Scalar($"SELECT state FROM runs WHERE id = '{runId}'"));
        // The step proves it got the value by logging it, once through the protocol and once on stdout.
        Assert.Contains(logs.Lines, l => l == "using token ***");
        Assert.Contains(logs.Lines, l => l == "stdout token ***");
        Assert.DoesNotContain(logs.Lines, l => l.Contains(FakeToken, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CA_011_6_the_delivery_to_the_step_is_audited_and_no_platform_file_holds_the_value()
    {
        await using var core = await CoreServer.StartAsync();

        var runId = await RunToTheEnd(core, "Ana", FlowWithCredential);

        var greet = (string)core.Scalar($"SELECT id FROM step_runs WHERE run_id = '{runId}' AND node_id = 'greet'")!;
        // One audited delivery per dispatch of the step: a dispatch the agent refused (its lease is valid only once
        // the first heartbeat is acknowledged, ADR-007 rules 3 and 9) had its own delivery.
        var dispatches = (long)core.Scalar($"SELECT count(*) FROM attempts WHERE step_run_id = '{greet}'")!;
        Assert.True(dispatches >= 1, Dump(core, runId));
        Assert.Equal(dispatches, core.Scalar($"""
            SELECT count(*) FROM audit_events WHERE action = 'secret.deliver' AND result = 'allowed' AND target_label = 'erp-api'
              AND correlation_id = '{runId}' AND json_extract(detail, '$.step_run_id') = '{greet}' AND json_extract(detail, '$.step') = 'greet'
            """));
        Assert.Equal(1L, core.Scalar($"SELECT count(*) FROM attempts WHERE step_run_id = '{greet}' AND state = 'succeeded'"));
        SqliteConnection.ClearAllPools();
        var needle = Encoding.UTF8.GetBytes(FakeToken);
        var files = Directory.GetFiles(Path.GetDirectoryName(core.DatabasePath)!, "*", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(vaultDirectory)).Concat(Directory.GetFiles(agentState, "*", SearchOption.AllDirectories));
        Assert.All(files, f => Assert.Equal(-1, ReadShared(f).AsSpan().IndexOf(needle)));
    }

    [Fact]
    public async Task CA_011_3_a_step_of_a_flow_not_authorized_gets_no_secret_and_fails_as_permanent()
    {
        await using var core = await CoreServer.StartAsync();

        var runId = await RunToTheEnd(core, "Ana", FlowWithCredential, authorize: false);

        Assert.Equal(("failed", "permanent"), (core.Scalar($"SELECT state FROM runs WHERE id = '{runId}'"), core.Scalar($"SELECT failure_category FROM runs WHERE id = '{runId}'")));
        Assert.Equal(("failed", "permanent"), (core.Scalar($"SELECT state FROM step_runs WHERE run_id = '{runId}' AND node_id = 'greet'"),
            core.Scalar($"SELECT failure_category FROM step_runs WHERE run_id = '{runId}' AND node_id = 'greet'")));
        Assert.Equal(0L, core.Scalar($"SELECT count(*) FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}'"));
        Assert.Equal(1L, core.Scalar("SELECT count(*) FROM audit_events WHERE action = 'secret.deliver' AND result = 'denied'"));
    }

    [Fact]
    public async Task CA_026_1_a_development_run_naming_a_credential_that_exists_only_in_production_fails_without_its_value()
    {
        await using var core = await CoreServer.StartAsync();
        core.Scalar("INSERT INTO environments (id, kind, name) VALUES ('env-prod', 'production', 'prod');");

        // The secret exists only in production (RF-026, mixed mode): the development run names it all the same.
        var runId = await RunToTheEnd(core, "Ana", FlowWithCredential, secretEnvironment: "env-prod");

        Assert.Equal(("failed", "permanent"), (core.Scalar($"SELECT state FROM runs WHERE id = '{runId}'"), core.Scalar($"SELECT failure_category FROM runs WHERE id = '{runId}'")));
        Assert.Equal(0L, core.Scalar($"SELECT count(*) FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}'"));
        Assert.Equal(1L, core.Scalar("SELECT count(*) FROM audit_events WHERE action = 'secret.deliver' AND result = 'denied' AND environment_id = 'env-dev'"));
        Assert.Equal(0L, core.Scalar("SELECT count(*) FROM audit_events WHERE action = 'secret.deliver' AND result = 'allowed'"));
        Assert.DoesNotContain(FakeToken, Dump(core, runId), StringComparison.Ordinal);
    }

    /// <summary>The states of the run, its steps and attempts, for a failure message.</summary>
    private static string Dump(CoreServer core, string runId)
    {
        using var reader = PlatformDatabase.Open(core.DatabasePath);
        using var command = reader.CreateCommand();
        command.CommandText = $"""
            SELECT 'run ' || state || ' ' || coalesce(failure_category, '-') FROM runs WHERE id = '{runId}'
            UNION ALL SELECT 'step ' || node_id || ' ' || state || ' ' || coalesce(failure_category, '-') FROM step_runs WHERE run_id = '{runId}'
            UNION ALL SELECT 'attempt ' || a.state || ' ' || coalesce(a.failure_category, '-') || ' ' || a.agent_id FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}'
            UNION ALL SELECT 'agent ' || id || ' ' || status FROM agents
            """;
        using var rows = command.ExecuteReader();
        var lines = new List<string>();
        while (rows.Read())
        {
            lines.Add(rows.GetString(0));
        }

        return string.Join("; ", lines);
    }

    private static List<string> History(CoreServer core, string runId)
    {
        using var reader = PlatformDatabase.Open(core.DatabasePath);
        using var command = reader.CreateCommand();
        command.CommandText = $"SELECT to_state FROM state_transitions WHERE entity_id = '{runId}' ORDER BY id";
        using var rows = command.ExecuteReader();
        var states = new List<string>();
        while (rows.Read())
        {
            states.Add(rows.GetString(0));
        }

        return states;
    }

    /// <summary>The Python of the machine running <c>Steps/flow_step.py</c> for every test step type, with
    /// <paramref name="arguments"/> after the script.</summary>
    internal sealed class FlowSteps(params string[] arguments) : IStepProgramResolver
    {
        private static readonly string Python = new[] { "python3", "python" }.First(name =>
            (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
                .Any(d => File.Exists(Path.Combine(d, name)) || File.Exists(Path.Combine(d, name + ".exe"))));

        public StepProgram Resolve(Dispatch dispatch) => new(Python, ["-I", Path.Combine(AppContext.BaseDirectory, "Steps", "flow_step.py"), .. arguments]);
    }

    internal sealed class NoLogs : IStepLogSink
    {
        public void Write(AttemptRef attempt, LogLevel level, LogSource source, string message, string fieldsJson)
        {
        }
    }

    /// <summary>Keeps every log line the agent writes, after masking.</summary>
    private sealed class Logs : IStepLogSink
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> lines = new();

        public IReadOnlyList<string> Lines => [.. lines];

        public void Write(AttemptRef attempt, LogLevel level, LogSource source, string message, string fieldsJson) => lines.Enqueue(message);
    }

    private sealed class Keys(RSA key) : IProtectorKeys
    {
        public RSA? Open(string kind, string keyName)
        {
            var copy = RSA.Create();
            copy.ImportParameters(key.ExportParameters(includePrivateParameters: true));
            return copy;
        }
    }

    /// <summary>The bytes of <paramref name="path"/>, read while SQLite still holds the file open: Windows refuses a
    /// read that does not share writes and deletes with it. SQLite removes its <c>-wal</c> and <c>-shm</c> files when
    /// the last connection closes, so a file listed a moment ago may be gone: it then holds nothing.</summary>
    private static byte[] ReadShared(string path)
    {
        // The -shm file is the WAL index: page numbers and checksums, never row data. Windows keeps parts of it
        // locked while a connection is open, so it is not read.
        if (path.EndsWith("-shm", StringComparison.Ordinal))
        {
            return [];
        }

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            file.CopyTo(copy);
            return copy.ToArray();
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }
}
