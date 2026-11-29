using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Host;
using AutomatRpa.Core.Host.Setup;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Platform.Windows;
using AutomatRpa.Protocol.Agent.V1;
using Grpc.Net.Client;

namespace AutomatRpa.Integration.Tests;

/// <summary>The load test of RNF-014 at CI scale (DEC-67, DEC-70, provisional DEC-151): one installation with
/// 200 published flows and one agent of 20 slots running real step processes. Runs are triggered through the
/// public API: first one at a time, for the dispatch latency with a free slot, then 200 in the same minute.
/// The queue absorbs the burst and 20 runs at once, no trigger is lost or duplicated, and the p95 latencies stay
/// within the targets: dispatch with a free slot under 2 s, API reads under 500 ms. It runs only with
/// ARP_LOAD_TESTS=required (the manual <c>load</c> workflow), since it takes minutes. The 24-hour soak and the
/// reference server (16 vCPU, 32 GB) are the maintainers' run (docs/quality/load-test.md).</summary>
public sealed class LoadTests : IAsyncDisposable
{
    private const int Flows = 200;
    private const int Slots = 20;
    private const int FreeSlotRuns = 20;
    private const int BurstRuns = 200;
    private const int WorkMs = 1500;
    private const string OperatorPassword = "fake-Operator-pass-0001";

    private const string StepType = """
        {"manifest_version":1,"name":"test.slow","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "inputs":{"n":{"type":"int","required":true},"work_ms":{"type":"int","required":true}},
         "outputs":{"n":{"type":"int"}}}
        """;

    private static readonly AuditActor Tester = new("os_user", "S-1-5-21-1-2-3-500", "FAKE\\core-admin", "cli");

    private readonly string data = Directory.CreateTempSubdirectory("arp-load-core-").FullName;
    private readonly string executions = Directory.CreateTempSubdirectory("arp-load-executions-").FullName;
    private readonly string agentState = Directory.CreateTempSubdirectory("arp-load-agent-").FullName;
    private readonly string attempts = Directory.CreateTempSubdirectory("arp-load-attempts-").FullName;
    private readonly string adminFolder = Directory.CreateTempSubdirectory("arp-load-admin-").FullName;
    private readonly string adminPipe = "automatrpa-admin-load-" + Guid.NewGuid().ToString("N");
    private bool protectorCreated;

    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (protectorCreated && OperatingSystem.IsWindows())
        {
            CngRsaKeys.Delete(AutomatRpa.Abstractions.Keys.VaultKeyNames.Protector(data));
        }

        foreach (var folder in new[] { data, executions, agentState, attempts, adminFolder })
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                // A step process may still hold a file for a moment; the temporary folder is left behind.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return ValueTask.CompletedTask;
    }

    private string DatabasePath => Path.Combine(data, "platform.db");

    private CoreOptions Options() => new(data, "1.0.0-load")
    {
        AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
        ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
        AdminSocket = OperatingSystem.IsWindows() ? null : Path.Combine(adminFolder, "admin.sock"),
        AdminPipe = OperatingSystem.IsWindows() ? adminPipe : null,
        // DEC-151: the reference server's default (16 vCPU × 1.25 = 20), on whatever runner this is.
        RunLimit = Slots,
        // One client triggers 200 runs in a minute: above the default of 120 requests a minute (DEC-147).
        RateLimits = new AutomatRpa.Core.Host.Api.ApiRateLimitOptions { RequestsPerMinute = 0 },
    };

    [Fact]
    public async Task RNF_014_200_flows_and_200_triggers_in_a_minute_run_20_at_once_within_the_latency_targets()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("ARP_LOAD_TESTS") != "required",
            "the load test runs in the manual load workflow, with ARP_LOAD_TESTS=required");
        SkipUnlessSetupIsSafe();
        var cancel = TestContext.Current.CancellationToken;

        // The installation: setup, the step type, 200 flows, an operator and an enrolled agent.
        string environmentId;
        string coreKey;
        await using (var setup = await CoreRuntime.StartAsync(Options(), cancellation: cancel))
        {
            var coreCertificate = TestCertificates.Create("core-load.test", server: true);
            coreKey = CertificateFingerprints.Of(coreCertificate);
            environmentId = setup.Setup.Run(new SetupInput("Fake Corp Load", "development", "root.admin", "Root Admin", "fake-Admin-pass-0001".ToCharArray(),
                "fake recovery passphrase load 0001".ToCharArray(), coreCertificate), Tester).Installation.Environments.Single().Id;
        }

        await using var core = await CoreRuntime.StartAsync(Options(), cancellation: cancel);
        Assert.True(core.Operating);
        var step = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Steps", "flow_step.py"), cancel);
        core.StepTypes!.Publish(environmentId, StepType, new Dictionary<string, byte[]> { ["main.py"] = step }, "custom", Tester);
        using var agentCertificate = TestCertificates.Create("agent-load.test", server: false);
        using (var connection = PlatformDatabase.Open(DatabasePath))
        {
            Sql(connection, "INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder', @e, 'f', 0);", environmentId);
            Sql(connection, """
                INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES ('operator', 'load.operator', 'Load Operator', 'local', @hash, 0);
                INSERT INTO role_grants (id, user_id, role, environment_id, folder_id, granted_by, granted_at) VALUES ('grant', 'operator', 'operator', @e, NULL, 'test', 0);
                """, environmentId, ("@hash", PasswordHasher.Hash(OperatorPassword.ToCharArray())));
            var code = new AgentCredentials(connection, new AuditTrail(connection, TimeProvider.System), TimeProvider.System).CreateEnrollment(environmentId, Tester);
            await Enroll(core.AgentAddress!, agentCertificate, coreKey, code.Code);
        }

        var published = Stopwatch.StartNew();
        for (var i = 1; i <= Flows; i++)
        {
            var result = core.PublishFlow(new FlowPublishRequest(environmentId, "folder", $"load{i:000}.flow.yaml", Encoding.UTF8.GetBytes(Flow(i)), FlowOrigin.Cli, "tester"));
            Assert.True(result.IsPublished, string.Join("; ", result.Diagnostics.Select(d => d.Code)));
        }

        var publishMs = published.ElapsedMilliseconds;

        // The agent: 20 slots, a real step process for each attempt.
        var launcher = new StepProcessLauncher(new RunEndToEndTests.FlowSteps(executions), attempts, new RunEndToEndTests.NoLogs(), TimeProvider.System);
        var runner = new AttemptRunner(launcher, new AgentStateStore(agentState), Slots, TimeProvider.System);
        var agent = new AgentConnection(new AgentConnectionOptions(core.AgentAddress!, agentCertificate, coreKey, "1.0.0", Slots, ["python-3.12"]), runner, TimeProvider.System);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var agentRunning = agent.RunAsync(stop.Token);
        using var api = Client(core.ApiAddress!, coreKey);
        try
        {
            await Until(() => agent.Session is not null, () => "the agent connects", 60);
            var token = await Login(api);
            api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // 1. One at a time: the time from the trigger to the step's dispatch, with slots free.
            var single = new List<string>();
            for (var i = 0; i < FreeSlotRuns; i++)
            {
                single.Add(await Trigger(api, i % Flows + 1, $"load-free-{i:000}"));
                await Task.Delay(250, cancel);
            }

            await Until(() => Count("SELECT count(*) FROM runs WHERE state = 'succeeded'") == FreeSlotRuns, () => $"the single runs end; {Dump()}", 120);
            var dispatch = DispatchLatencies(single);

            // 2. 200 triggers in the same minute, while a reader lists the runs and a sampler counts the runs that run.
            var reads = new List<long>();
            var running = 0L;
            using var sampling = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var reader = Task.Run(async () =>
            {
                while (!sampling.IsCancellationRequested)
                {
                    var watch = Stopwatch.StartNew();
                    using var answer = await api.GetAsync(new Uri("runs?limit=50", UriKind.Relative), CancellationToken.None);
                    answer.EnsureSuccessStatusCode();
                    _ = await answer.Content.ReadAsByteArrayAsync(CancellationToken.None);
                    lock (reads)
                    {
                        reads.Add(watch.ElapsedMilliseconds);
                    }

                    running = Math.Max(running, Count("SELECT count(*) FROM attempts WHERE state IN ('dispatched', 'running')"));
                    await Task.Delay(200, CancellationToken.None);
                }
            }, CancellationToken.None);

            var burst = Stopwatch.StartNew();
            var triggered = await Task.WhenAll(Enumerable.Range(0, BurstRuns).Chunk(BurstRuns / 8).Select(chunk => Task.Run(async () =>
            {
                var ids = new List<string>();
                foreach (var i in chunk)
                {
                    ids.Add(await Trigger(api, i % Flows + 1, $"load-burst-{i:000}"));
                }

                return ids;
            }, cancel)));
            var triggerMs = burst.ElapsedMilliseconds;
            await Until(() => Count("SELECT count(*) FROM runs WHERE state IN ('succeeded', 'failed', 'cancelled', 'expired')") == FreeSlotRuns + BurstRuns,
                () => $"every run ends; {Count("SELECT count(*) FROM runs WHERE state = 'succeeded'")} succeeded; {Dump()}", 600);
            var drainedMs = burst.ElapsedMilliseconds;
            await sampling.CancelAsync();
            await reader;

            var burstIds = triggered.SelectMany(ids => ids).ToList();
            var p95Dispatch = Percentile(dispatch, 95);
            var p95Read = Percentile(reads, 95);
            var report = string.Create(CultureInfo.InvariantCulture,
                $"RNF-014 load on {Environment.ProcessorCount} vCPU ({RuntimeInformation.OSDescription}): {Flows} flows published in {publishMs} ms; {BurstRuns} triggers in {triggerMs} ms, all runs ended {drainedMs} ms after the first; most attempts at once {running}; dispatch with a free slot p95 {p95Dispatch} ms (max {dispatch.Max()}); GET /runs p95 {p95Read} ms (max {reads.Max()}) over {reads.Count} reads");
            TestContext.Current.TestOutputHelper?.WriteLine(report);
            // The load workflow shows the measurements in its summary.
            if (Environment.GetEnvironmentVariable("ARP_LOAD_REPORT") is { Length: > 0 } reportFile)
            {
                await File.AppendAllTextAsync(reportFile, report + Environment.NewLine, cancel);
            }

            // The burst came in within the minute; nothing lost, nothing duplicated, everything succeeded.
            Assert.True(triggerMs < 60_000, $"the {BurstRuns} triggers took {triggerMs} ms");
            Assert.Equal(BurstRuns, burstIds.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(FreeSlotRuns + BurstRuns, Count("SELECT count(*) FROM runs"));
            Assert.True(FreeSlotRuns + BurstRuns == Count("SELECT count(*) FROM runs WHERE state = 'succeeded'"), $"a run did not succeed: {Dump()}");
            Assert.Equal(FreeSlotRuns + BurstRuns, Directory.GetFiles(executions).Length);
            Assert.Equal(0L, Count("SELECT count(*) FROM step_runs WHERE attempts_used > 1"));
            // The queue absorbed the burst and the limit held: 20 at once, never more.
            Assert.Equal(Slots, running);
            Assert.True(p95Dispatch <= 2_000, $"dispatch with a free slot, p95 {p95Dispatch} ms");
            Assert.True(p95Read <= 500, $"GET /runs, p95 {p95Read} ms");
        }
        finally
        {
            await stop.CancelAsync();
            await agentRunning;
        }
    }

    private static string Flow(int i) => string.Create(CultureInfo.InvariantCulture, $$$"""
        schema: automatrpa/flow/v1
        id: load{{{i:000}}}
        params:
          work_ms: { type: int, required: true }
        steps:
          - id: work
            uses: test.slow@1.0.0
            with: { n: {{{i}}}, work_ms: "${{ params.work_ms }}" }
        outputs:
          n: ${{ steps.work.outputs.n }}
        """).ReplaceLineEndings("\n");

    private void SkipUnlessSetupIsSafe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using (var existing = CngRsaKeys.Open(AutomatRpa.Abstractions.Keys.VaultKeyNames.Protector(data)))
        {
            Assert.SkipWhen(existing is not null, "this server has the vault key of an AutomatRPA installation: the test does not touch it");
        }

        protectorCreated = true;
    }

    private static HttpClient Client(Uri address, string coreKey)
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 16,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, server, _, _) => server is X509Certificate2 x && CertificateFingerprints.Of(x) == coreKey,
            },
        };
        return new HttpClient(handler) { BaseAddress = new Uri(address, "/api/v1/") };
    }

    private static async Task<string> Login(HttpClient api)
    {
        using var answer = await api.PostAsJsonAsync(new Uri("tokens", UriKind.Relative),
            new { username = "load.operator", password = OperatorPassword }, TestContext.Current.CancellationToken);
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var body = await answer.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken);
        return (string)body!["token"]!;
    }

    /// <summary>Triggers flow <c>load&lt;n&gt;</c> through <c>POST /runs</c> with an idempotency key, and returns the run's id.</summary>
    private static async Task<string> Trigger(HttpClient api, int flow, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("runs", UriKind.Relative))
        {
            Content = JsonContent.Create(new
            {
                flow = new { key = string.Create(CultureInfo.InvariantCulture, $"load{flow:000}") },
                // The development environment runs a version named in the request; each flow has one.
                version = 1,
                parameters = new { work_ms = WorkMs },
            }),
        };
        request.Headers.Add("Idempotency-Key", key);
        using var answer = await api.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(answer.StatusCode == HttpStatusCode.Created, $"POST /runs answered {(int)answer.StatusCode}: {text}");
        return (string)JsonNode.Parse(text)!["id"]!;
    }

    private static async Task Enroll(Uri address, X509Certificate2 agent, string coreKey, string code)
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
        await new AgentChannel.AgentChannelClient(channel).EnrollAsync(
            new EnrollRequest { Code = code, Name = "agent-load", AgentVersion = "1.0.0" }, cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>For each run, the milliseconds from its trigger to the dispatch of its first attempt.</summary>
    private List<long> DispatchLatencies(List<string> runs)
    {
        using var connection = PlatformDatabase.Open(DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT min(a.dispatched_at) - r.requested_at FROM runs r JOIN step_runs s ON s.run_id = r.id JOIN attempts a ON a.step_run_id = s.id
            WHERE r.id IN ({string.Join(",", runs.Select(r => $"'{r}'"))}) GROUP BY r.id
            """;
        using var rows = command.ExecuteReader();
        var latencies = new List<long>();
        while (rows.Read())
        {
            latencies.Add(rows.GetInt64(0));
        }

        Assert.Equal(runs.Count, latencies.Count);
        return latencies;
    }

    private static long Percentile(List<long> values, int percent)
    {
        var sorted = values.Order().ToList();
        return sorted[Math.Clamp((int)Math.Ceiling(percent / 100.0 * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    private static void Sql(Microsoft.Data.Sqlite.SqliteConnection connection, string sql, string environmentId, params (string Name, object Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@e", environmentId);
        foreach (var (name, value) in values)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    private long Count(string sql)
    {
        using var reader = PlatformDatabase.Open(DatabasePath);
        using var command = reader.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private string Dump()
    {
        using var reader = PlatformDatabase.Open(DatabasePath);
        using var command = reader.CreateCommand();
        // The failures by category, so a failed load says why (attempt and step run states with their category).
        command.CommandText = """
            SELECT 'runs ' || state || ' ' || count(*) FROM runs GROUP BY state
            UNION ALL SELECT 'runs failed as ' || coalesce(failure_category, '-') || ' ' || count(*) FROM runs WHERE state = 'failed' GROUP BY failure_category
            UNION ALL SELECT 'step runs ' || state || ' ' || coalesce(failure_category, '-') || ' ' || count(*) FROM step_runs WHERE state <> 'succeeded' GROUP BY state, failure_category
            UNION ALL SELECT 'attempts ' || state || ' ' || coalesce(failure_category, '-') || ' ' || count(*) FROM attempts WHERE state <> 'succeeded' GROUP BY state, failure_category
            UNION ALL SELECT 'agent ' || status FROM agents
            """;
        using var rows = command.ExecuteReader();
        var lines = new List<string>();
        while (rows.Read())
        {
            lines.Add(rows.GetString(0));
        }

        return string.Join("; ", lines);
    }

    private static async Task Until(Func<bool> condition, Func<string> what, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail($"timed out waiting until {what()}");
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}
