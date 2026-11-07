using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Orchestration.Queue;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using AutomatRpa.Flow.Catalog;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomatRpa.Integration.Tests;

/// <summary>Fault injection (N5, Q-TS.4): the core runs as a process of its own and is killed from outside in the
/// middle of runs, then started again on the same data folder, while the agent and its step processes keep going
/// (RF-009, RNF-005, R-15, ADR-007).</summary>
public sealed class CoreRestartTests : IAsyncDisposable
{
    private const string Slow = """
        {"manifest_version":1,"name":"test.slow","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "inputs":{"n":{"type":"int","required":true},"work_ms":{"type":"int","required":true}},
         "outputs":{"n":{"type":"int"}}}
        """;

    // Three steps in a chain, each one's input the output of the one before it, none idempotent: a step that ran
    // twice would show as a second execution file, and an interrupted one would fail its run.
    private static readonly string Flow = """
        schema: automatrpa/flow/v1
        id: chain
        params:
          work_ms: { type: int, required: true }
        steps:
          - id: first
            uses: test.slow@1.0.0
            with: { n: 0, work_ms: "${{ params.work_ms }}" }
          - id: second
            uses: test.slow@1.0.0
            with: { n: "${{ steps.first.outputs.n }}", work_ms: "${{ params.work_ms }}" }
          - id: third
            uses: test.slow@1.0.0
            with: { n: "${{ steps.second.outputs.n }}", work_ms: "${{ params.work_ms }}" }
        outputs:
          n: ${{ steps.third.outputs.n }}
        """.ReplaceLineEndings("\n");

    private readonly string data = Directory.CreateTempSubdirectory("arp-n5-core-").FullName;
    private readonly string executions = Directory.CreateTempSubdirectory("arp-n5-executions-").FullName;
    private readonly string agentState = Directory.CreateTempSubdirectory("arp-n5-agent-").FullName;
    private readonly string attempts = Directory.CreateTempSubdirectory("arp-n5-attempts-").FullName;
    private readonly StringBuilder coreErrors = new();
    private Process? core;

    public async ValueTask DisposeAsync()
    {
        Kill();
        SqliteConnection.ClearAllPools();
        await Task.Yield();
        foreach (var dir in new[] { data, executions, agentState, attempts })
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // A killed process may still hold its files for a moment on Windows.
            }
        }
    }

    private string DatabasePath => Path.Combine(data, "platform.db");

    /// <summary>A migrated platform database with one environment, one agent, the step type and the published
    /// flow, and <paramref name="runs"/> queued runs; the server certificate next to it.</summary>
    private List<string> Prepare(int runs, int workMs)
    {
        new Migrator(TimeProvider.System).Migrate(DatabasePath, PlatformMigrations.All);
        File.WriteAllBytes(Path.Combine(data, "server.pfx"), CoreServer.ServerCertificate.Export(X509ContentType.Pkcs12));
        using var connection = PlatformDatabase.Open(DatabasePath);
        using (var seed = connection.CreateCommand())
        {
            seed.CommandText = $"""
                INSERT INTO environments (id, kind, name) VALUES ('env-dev', 'development', 'dev');
                INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder', 'env-dev', 'f', 0);
                INSERT INTO step_types (id, environment_id, name, origin, created_at) VALUES ('st-slow', 'env-dev', 'test.slow', 'custom', 0);
                INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, idempotent, created_by, created_at)
                  VALUES ('stv-slow', 'st-slow', '1.0.0', '{Slow}', 'h', 'h', '1', 0, 't', 0);
                INSERT INTO agents (id, environment_id, name, created_at) VALUES ('agent-a', 'env-dev', 'a', 0);
                INSERT INTO agent_credentials (id, agent_id, fingerprint, issued_by_os_user, issued_at, expires_at)
                  VALUES ('cred-a', 'agent-a', '{CertificateFingerprints.Of(CoreServer.AgentA)}', 'admin', 0, 9999999999999);
                """;
            seed.ExecuteNonQuery();
        }

        var clock = TimeProvider.System;
        var published = new FlowPublisher(connection, new InMemoryStepTypeCatalog([StepTypeManifest.Parse(Slow)]), clock)
            .Publish(new FlowPublishRequest("env-dev", "folder", "chain.flow.yaml", Encoding.UTF8.GetBytes(Flow), FlowOrigin.Cli, "tester"));
        Assert.True(published.IsPublished);
        var queue = new RunQueueStore(connection, new StateTransitions(clock, NullLogger<StateTransitions>.Instance), clock, new RunDataRoot(data));
        return [.. Enumerable.Range(0, runs).Select(_ => queue.Enqueue(new RunRequest(
            "env-dev", published.FlowId!, published.VersionId!, RunPriority.Normal, TriggerKind.Api, "tester", "sha256:00",
            [new RunParameterValue("work_ms", "int", workMs.ToString(CultureInfo.InvariantCulture))])))];
    }

    /// <summary>Starts the core process on <paramref name="port"/> (0 for a free one) and returns the port it
    /// listens on. A port just released by a killed process can take a moment to be free again.</summary>
    private async Task<int> StartCore(int port)
    {
        var program = Path.Combine(AppContext.BaseDirectory, "AutomatRpa.Integration.CoreProcess.dll");
        for (var tries = 1; ; tries++)
        {
            var info = new ProcessStartInfo(DotnetHost(), [program, data, port.ToString(CultureInfo.InvariantCulture)])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            core = Process.Start(info)!;
            core.ErrorDataReceived += (_, e) =>
            {
                lock (coreErrors)
                {
                    coreErrors.AppendLine(e.Data);
                }
            };
            core.BeginErrorReadLine();
            var line = await core.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            if (line is not null && line.StartsWith("listening ", StringComparison.Ordinal))
            {
                return int.Parse(line["listening ".Length..], CultureInfo.InvariantCulture);
            }

            await core.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(tries < 20, $"the core did not start: {CoreErrors()}");
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Kills the core process at once: no shutdown, no flush, nothing it could do on its way out.</summary>
    private void Kill()
    {
        if (core is { HasExited: false })
        {
            core.Kill(entireProcessTree: true);
            core.WaitForExit();
        }

        core?.Dispose();
        core = null;
    }

    private string CoreErrors()
    {
        lock (coreErrors)
        {
            return coreErrors.ToString();
        }
    }

    /// <summary>The dotnet host running this test, to run the core process the same way.</summary>
    private static string DotnetHost()
    {
        var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (root is not null && File.Exists(Path.Combine(root, name)))
        {
            return Path.Combine(root, name);
        }

        return Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..", name);
    }

    private long Count(string sql)
    {
        using var reader = PlatformDatabase.Open(DatabasePath);
        using var command = reader.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Each step run that succeeded, with the attempt that completed it.</summary>
    private Dictionary<string, string> Completed()
    {
        using var reader = PlatformDatabase.Open(DatabasePath);
        using var command = reader.CreateCommand();
        command.CommandText = "SELECT s.id, a.id FROM step_runs s JOIN attempts a ON a.step_run_id = s.id AND a.state = 'succeeded' WHERE s.state = 'succeeded'";
        using var rows = command.ExecuteReader();
        var completed = new Dictionary<string, string>(StringComparer.Ordinal);
        while (rows.Read())
        {
            completed.Add(rows.GetString(0), rows.GetString(1));
        }

        return completed;
    }

    /// <summary>What did not succeed, for a failure message.</summary>
    private string Dump()
    {
        using var reader = PlatformDatabase.Open(DatabasePath);
        using var command = reader.CreateCommand();
        command.CommandText = """
            SELECT 'run ' || id || ' ' || state || ' ' || coalesce(failure_category, '-') FROM runs WHERE state <> 'succeeded'
            UNION ALL SELECT 'step ' || s.run_id || '/' || s.node_id || ' ' || s.state || ' ' || coalesce(s.failure_category, '-') || ' tries ' || s.attempts_used
              FROM step_runs s JOIN runs r ON r.id = s.run_id WHERE r.state <> 'succeeded'
            UNION ALL SELECT 'attempt ' || s.node_id || ' ' || a.id || ' seq ' || a.dispatch_seq || ' ' || a.state || ' ' || coalesce(a.failure_category, '-')
              FROM attempts a JOIN step_runs s ON s.id = a.step_run_id JOIN runs r ON r.id = s.run_id WHERE r.state <> 'succeeded'
            UNION ALL SELECT 'agent ' || id || ' ' || status FROM agents
            """;
        using var rows = command.ExecuteReader();
        var lines = new List<string>();
        while (rows.Read())
        {
            lines.Add(rows.GetString(0));
        }

        return string.Join("; ", lines) + "; executions: " + string.Join(",", Directory.GetFiles(executions).Select(Path.GetFileName));
    }

    private async Task Until(Func<bool> condition, Func<string> what, int seconds = 120)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            // The message reads the agent's outbox from outside its store: only once, when the wait failed, so it
            // never races with the agent writing a result (a sharing violation on Windows).
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail($"timed out waiting until {what()}; core errors: {CoreErrors()}");
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task CA_009_1_after_the_core_is_killed_in_the_middle_of_runs_no_completed_step_runs_again()
    {
        const int Runs = 6;
        var runIds = Prepare(Runs, workMs: 400);
        var port = await StartCore(0);
        var launcher = new StepProcessLauncher(new RunEndToEndTests.FlowSteps(executions), attempts, new RunEndToEndTests.NoLogs(), TimeProvider.System);
        var runner = new AttemptRunner(launcher, new AgentStateStore(agentState), 3, TimeProvider.System);
        var agent = new AgentConnection(new AgentConnectionOptions(new Uri($"https://127.0.0.1:{port}"), CoreServer.AgentA,
            CertificateFingerprints.Of(CoreServer.ServerCertificate), "1.0.0", 3, ["python-3.12"])
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(200),
        }, runner, TimeProvider.System);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var agentRunning = agent.RunAsync(stop.Token);
        var before = new List<Dictionary<string, string>>();
        try
        {
            // Kill the core three times, each when more steps have completed, so that the kills fall while runs are
            // queued, steps are running and results are on their way.
            foreach (var completed in new[] { 2, 7, 12 })
            {
                await Until(() => Count("SELECT count(*) FROM step_runs WHERE state = 'succeeded'") >= completed, () => $"{completed} steps complete");
                Kill();
                before.Add(Completed());
                await StartCore(port);
            }

            await Until(() => Count("SELECT count(*) FROM runs WHERE state IN ('succeeded', 'failed', 'cancelled')") == Runs,
                () => $"every run ends; runs: {Count("SELECT count(*) FROM runs WHERE state = 'succeeded'")} succeeded; {Dump()}; agent: session {agent.Session is not null}, lease {agent.LeaseValid}, busy {runner.Busy}, last seq {runner.LastDispatchSeq}, in flight {string.Join(",", runner.InFlight.Select(a => a.DispatchSeq))}, outbox {new AgentStateStore(agentState).Pending().Count}");
        }
        finally
        {
            await stop.CancelAsync();
            await agentRunning;
        }

        // Every run succeeded: the core picked each one up again after each restart.
        Assert.True(Runs == Count($"SELECT count(*) FROM runs WHERE state = 'succeeded' AND id IN ({string.Join(",", runIds.Select(r => $"'{r}'"))})"),
            $"a run did not succeed: {Dump()}");
        var after = Completed();
        Assert.Equal(Runs * 3, after.Count);
        // A step completed before a kill kept the attempt that completed it.
        foreach (var snapshot in before)
        {
            Assert.All(snapshot, s => Assert.Equal(s.Value, after[s.Key]));
        }

        // No step ran twice: one execution of each step run, the one of its succeeded attempt.
        var started = Directory.GetFiles(executions).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(after.Select(s => $"{s.Key}.{s.Value}").Order(StringComparer.Ordinal), started);
        Assert.Equal(0L, Count("SELECT count(*) FROM step_runs WHERE attempts_used > 1"));
    }
}
