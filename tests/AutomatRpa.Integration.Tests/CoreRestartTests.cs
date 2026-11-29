using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Host;
using AutomatRpa.Core.Host.Setup;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Platform.Windows;
using AutomatRpa.Protocol.Agent.V1;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Integration.Tests;

/// <summary>Fault injection (N5, Q-TS.4): the product's core host, <c>automatrpa-core run</c> as the product composes
/// it (M3), runs as a process of its own and is killed from outside in the middle of runs, then started again on
/// the same data folder, while the agent and its step processes keep going (RF-009, RNF-005, R-15, ADR-007). The
/// core keeps the product's protocol timings (DEC-69): every restart must reconnect the agent before its lease runs
/// out, or its steps would stop and run again.</summary>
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

    private static readonly AuditActor Tester = new("os_user", "S-1-5-21-1-2-3-500", "FAKE\\core-admin", "cli");

    private readonly string data = Directory.CreateTempSubdirectory("arp-n5-core-").FullName;
    private readonly string executions = Directory.CreateTempSubdirectory("arp-n5-executions-").FullName;
    private readonly string agentState = Directory.CreateTempSubdirectory("arp-n5-agent-").FullName;
    private readonly string attempts = Directory.CreateTempSubdirectory("arp-n5-attempts-").FullName;
    private readonly string adminFolder = Directory.CreateTempSubdirectory("arp-n5-admin-").FullName;

    // The local administration channel of each core this test starts: a pipe of its own on Windows, a socket out
    // of the data folder on Linux. The test never calls it: the setup runs in process (see Prepare).
    private readonly string adminPipe = "automatrpa-admin-n5-" + Guid.NewGuid().ToString("N");
    private readonly StringBuilder coreErrors = new();
    private bool protectorCreated;
    private Process? core;

    public async ValueTask DisposeAsync()
    {
        Kill();
        SqliteConnection.ClearAllPools();
        await Task.Yield();
        if (protectorCreated && OperatingSystem.IsWindows())
        {
            // The setup made the vault's machine key of this data folder (DEC-118).
            CngRsaKeys.Delete(AutomatRpa.Abstractions.Keys.VaultKeyNames.Protector(data));
        }

        foreach (var dir in new[] { data, executions, agentState, attempts, adminFolder })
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

    private string AdminSocket => Path.Combine(adminFolder, "admin.sock");

    /// <summary>The options of a core on the data folder, in this process.</summary>
    private CoreOptions InProcess() => new(data, "1.0.0-n5")
    {
        AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
        ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
        AdminSocket = OperatingSystem.IsWindows() ? null : AdminSocket,
        AdminPipe = OperatingSystem.IsWindows() ? adminPipe : null,
    };

    /// <summary>On Windows the setup creates the vault's CNG machine key of the data folder (ADR-012, DEC-118),
    /// so the test runs only where no installation can own one: a CI runner, or a disposable server with
    /// ARP_INSTALL_TESTS=required, and never over an existing key. Linux keeps its development key in the data
    /// folder.</summary>
    private void SkipUnlessSetupIsSafe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.SkipWhen(Environment.GetEnvironmentVariable("ARP_INSTALL_TESTS") != "required" && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true",
            "the setup creates a CNG machine key of the vault: Windows CI runners, or ARP_INSTALL_TESTS=required on a disposable Windows Server");
        using (var existing = CngRsaKeys.Open(AutomatRpa.Abstractions.Keys.VaultKeyNames.Protector(data)))
        {
            Assert.SkipWhen(existing is not null, "this server has the vault key of an AutomatRPA installation: the test does not touch it");
        }

        protectorCreated = true;
    }

    /// <summary>An installation set up on the data folder as the product does it, by a core in this process: the
    /// initial setup with a TLS certificate (RF-018), the step type published into the catalog with its file
    /// (RF-024), an agent enrolled with a code over the agent channel (DEC-94), the flow published by the single
    /// validator (ADR-005) and <paramref name="runs"/> runs queued. The setup is called in process rather than
    /// over the administration channel, whose transports take the caller from the operating system (ADR-013): a
    /// non-root user on Linux, or a process that is not the core service on Windows, is refused. Returns the run
    /// ids, the agent's certificate and the fingerprint of the core's key.</summary>
    private async Task<(List<string> RunIds, X509Certificate2 Agent, string CoreKey)> Prepare(int runs, int workMs)
    {
        SkipUnlessSetupIsSafe();
        string environmentId;
        string coreKey;
        await using (var setup = await CoreRuntime.StartAsync(InProcess(), cancellation: TestContext.Current.CancellationToken))
        {
            var certificate = TestCertificates.Create("core-n5.test", server: true);
            coreKey = CertificateFingerprints.Of(certificate);
            var result = setup.Setup.Run(new SetupInput("Fake Corp N5", "development", "root.admin", "Root Admin", "fake-Admin-pass-0001".ToCharArray(),
                "fake recovery passphrase n5 0001".ToCharArray(), certificate), Tester);
            environmentId = result.Installation.Environments.Single().Id;
        }

        // Set up: the next start operates, as the service does after the setup.
        await using var core = await CoreRuntime.StartAsync(InProcess(), cancellation: TestContext.Current.CancellationToken);
        Assert.True(core.Operating, "the core operates once the installation is set up");
        var step = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Steps", "flow_step.py"), TestContext.Current.CancellationToken);
        core.StepTypes!.Publish(environmentId, Slow, new Dictionary<string, byte[]> { ["main.py"] = step }, "custom", Tester);

        var agent = TestCertificates.Create("agent-n5.test", server: false);
        using (var connection = PlatformDatabase.Open(DatabasePath))
        {
            var code = new AgentCredentials(connection, new AuditTrail(connection, TimeProvider.System), TimeProvider.System).CreateEnrollment(environmentId, Tester);
            using var folder = connection.CreateCommand();
            folder.CommandText = "INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder', @environment, 'f', 0);";
            folder.Parameters.AddWithValue("@environment", environmentId);
            folder.ExecuteNonQuery();
            var enrolled = await Enroll(core.AgentAddress!, agent, coreKey, code.Code);
            Assert.Equal("development", enrolled.Environment);
        }

        var published = core.PublishFlow(new FlowPublishRequest(environmentId, "folder", "chain.flow.yaml", Encoding.UTF8.GetBytes(Flow), FlowOrigin.Cli, "tester"));
        Assert.True(published.IsPublished, string.Join("; ", published.Diagnostics.Select(d => d.Code)));
        List<string> runIds = [.. Enumerable.Range(0, runs).Select(_ => core.Queue!.Enqueue(new RunRequest(
            environmentId, published.FlowId!, published.VersionId!, RunPriority.Normal, TriggerKind.Api, "tester", "sha256:00",
            [new RunParameterValue("work_ms", "int", workMs.ToString(CultureInfo.InvariantCulture))])))];
        return (runIds, agent, coreKey);
    }

    /// <summary>Enrolls <paramref name="agent"/> with <paramref name="code"/> over the agent channel, pinning the
    /// core's key (DEC-94).</summary>
    private static async Task<EnrollResponse> Enroll(Uri address, X509Certificate2 agent, string coreKey, string code)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = [agent],
                RemoteCertificateValidationCallback = (_, server, _, _) => server is X509Certificate2 x && CertificateFingerprints.Of(x) == coreKey,
            },
        };
        using var channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
        return await new AgentChannel.AgentChannelClient(channel).EnrollAsync(
            new EnrollRequest { Code = code, Name = "agent-n5", AgentVersion = "1.0.0" }, cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>A loopback port free now, for the agent channel of every start of the core.</summary>
    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Starts the product's core host, <c>automatrpa-core run</c>, as a process of its own on the data
    /// folder, with its agent channel on <paramref name="port"/>, and waits until it operates (its log line
    /// "agent channel on ..."). A port just released by a killed process can take a moment to be free again.</summary>
    private async Task StartCore(int port)
    {
        var program = Path.Combine(AppContext.BaseDirectory, "AutomatRpa.Core.Host.dll");
        string[] admin = OperatingSystem.IsWindows() ? ["--admin-pipe", adminPipe] : ["--admin-socket", AdminSocket];
        for (var tries = 1; ; tries++)
        {
            var info = new ProcessStartInfo(DotnetHost(),
                [program, "run", "--data", data, "--agent-endpoint", string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{port}"), "--api-endpoint", "127.0.0.1:0", .. admin])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            var operating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = Process.Start(info)!;
            started.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    return;
                }

                lock (coreErrors)
                {
                    coreErrors.AppendLine(e.Data);
                }

                if (e.Data.StartsWith("agent channel on ", StringComparison.Ordinal))
                {
                    operating.TrySetResult();
                }
            };
            started.OutputDataReceived += (_, _) => { };
            started.BeginErrorReadLine();
            started.BeginOutputReadLine();
            core = started;
            var exited = started.WaitForExitAsync(TestContext.Current.CancellationToken);
            var first = await Task.WhenAny(operating.Task, exited).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            if (first == operating.Task)
            {
                return;
            }

            Assert.True(tries < 20, $"the core did not start: {CoreErrors()}");
            started.Dispose();
            core = null;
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

    /// <summary>The dotnet host running this test, to run the core host the same way.</summary>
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
        var (runIds, agentCertificate, coreKey) = await Prepare(Runs, workMs: 400);
        using var agentKey = agentCertificate;
        var port = FreePort();
        await StartCore(port);
        var launcher = new StepProcessLauncher(new RunEndToEndTests.FlowSteps(executions), attempts, new RunEndToEndTests.NoLogs(), TimeProvider.System);
        var runner = new AttemptRunner(launcher, new AgentStateStore(agentState), 3, TimeProvider.System);
        var agent = new AgentConnection(new AgentConnectionOptions(new Uri($"https://127.0.0.1:{port}"), agentKey,
            coreKey, "1.0.0", 3, ["python-3.12"])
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

    /// <summary>RNF-010 (provisional DEC-149): the update of an installation with runs in progress, as
    /// <c>automatrpa update agent</c> and <c>update core</c> do it. The agent drains (new dispatches refused, its
    /// attempts go on to their results) and stops; the core stops and starts again on the same data; a new agent
    /// process on the same state takes the work again. Nothing is lost and nothing runs twice.</summary>
    [Fact]
    public async Task RNF_010_an_update_with_runs_in_progress_ends_without_loss_or_duplication()
    {
        const int Runs = 6;
        var (runIds, agentCertificate, coreKey) = await Prepare(Runs, workMs: 600);
        using var agentKey = agentCertificate;
        var port = FreePort();
        await StartCore(port);
        var launcher = new StepProcessLauncher(new RunEndToEndTests.FlowSteps(executions), attempts, new RunEndToEndTests.NoLogs(), TimeProvider.System);
        var options = new AgentConnectionOptions(new Uri($"https://127.0.0.1:{port}"), agentKey, coreKey, "1.0.0", 3, ["python-3.12"])
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(200),
        };

        // The agent before the update, with its local drain.
        var drain = new AgentDrain();
        var before = new AttemptRunner(launcher, new AgentStateStore(agentState), 3, TimeProvider.System, drain: drain);
        drain.Count(() => before.InFlight.Count);
        var oldAgent = new AgentConnection(options, before, TimeProvider.System);
        using (var stopOld = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
        {
            var running = oldAgent.RunAsync(stopOld.Token);
            await Until(() => Count("SELECT count(*) FROM step_runs WHERE state = 'succeeded'") >= 2, () => "2 steps complete");
            drain.Draining = true;
            await Until(() => drain.InFlight == 0, () => $"the agent drains; in flight {drain.InFlight}; {Dump()}");
            var drained = Directory.GetFiles(executions).Length;
            await Until(() => Count("SELECT count(*) FROM state_transitions WHERE cause = 'agent_draining'") > 0, () => $"a dispatch is refused while draining; {Dump()}");
            // While it drains, no attempt starts on it.
            Assert.Equal(drained, Directory.GetFiles(executions).Length);
            await stopOld.CancelAsync();
            await running;
        }

        // The core's update: it stops and starts again on the same data folder.
        Kill();
        await StartCore(port);
        Assert.True(Count("SELECT count(*) FROM runs WHERE state IN ('succeeded', 'failed', 'cancelled')") < Runs, "runs are still in progress across the update");

        // The agent after the update: a new process on the same state, not draining.
        var after = new AttemptRunner(launcher, new AgentStateStore(agentState), 3, TimeProvider.System, drain: new AgentDrain());
        var newAgent = new AgentConnection(options, after, TimeProvider.System);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var agentRunning = newAgent.RunAsync(stop.Token);
        try
        {
            await Until(() => Count("SELECT count(*) FROM runs WHERE state IN ('succeeded', 'failed', 'cancelled')") == Runs, () => $"every run ends; {Dump()}");
        }
        finally
        {
            await stop.CancelAsync();
            await agentRunning;
        }

        Assert.True(Runs == Count($"SELECT count(*) FROM runs WHERE state = 'succeeded' AND id IN ({string.Join(",", runIds.Select(r => $"'{r}'"))})"),
            $"a run did not succeed: {Dump()}");
        var completed = Completed();
        Assert.Equal(Runs * 3, completed.Count);
        var started = Directory.GetFiles(executions).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(completed.Select(s => $"{s.Key}.{s.Value}").Order(StringComparer.Ordinal), started);
        // A refusal while draining used no try (ADR-007 rule 9).
        Assert.Equal(0L, Count("SELECT count(*) FROM step_runs WHERE attempts_used > 1"));
    }
}
