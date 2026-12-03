extern alias AgentHost;
extern alias CliHost;
extern alias CoreHost;

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using AgentHost::AutomatRpa.Agent.Connection;
using AgentHost::AutomatRpa.Agent.Credentials;
using AgentHost::AutomatRpa.Agent.Hosting;
using AgentHost::AutomatRpa.Agent.Steps;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Keys;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Abstractions.StepTypes;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Protocol.Agent.V1;
using CoreHost::AutomatRpa.Core.Host;
using CoreHost::AutomatRpa.Core.Host.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using AgentProgram = AgentHost::AutomatRpa.Agent.Program;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>A flow run through the product's own composition, with nothing replaced but the Windows key stores:
/// the core host set up by the CLI, step types published into the catalog with their files, the agent of
/// <c>automatrpa-agent run</c> enrolled with a code of the CLI, the step type files fetched over the agent channel
/// and checked against the content hash of each dispatch (Q-AG.3, CA-024.4), the step processes speaking the step
/// contract, and the attempts' logs stored by the core (RF-002, RF-004, RF-009, DEC-88). On Linux the attempts
/// run without the isolation of ADR-006, which has its own suite on Windows Server.</summary>
public sealed partial class ProductEndToEndTests : IAsyncDisposable
{
    private const string Echo = """
        {"manifest_version":1,"name":"test.echo","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "inputs":{"message":{"type":"string","required":true}},
         "outputs":{"echo":{"type":"string"},"length":{"type":"int"}}}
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

    private static readonly string Python = new[] { "python3", "python" }.First(name =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .Any(d => File.Exists(Path.Combine(d, name)) || File.Exists(Path.Combine(d, name + ".exe"))));

    private static readonly AuditActor Tester = new("os_user", "S-1-5-21-1-2-3-500", "FAKE\\core-admin", "cli");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-product-e2e-").FullName;
    private readonly MemoryKeys keys = new();
    private readonly CancellationTokenSource stop = new();
    private CoreRuntime? core;
    private Task<AgentStop>? agent;
    private Task? flushing;
    private AgentService? service;
    private string environmentId = string.Empty;

    private string CoreSocket => Path.Combine(directory, "core-admin", "admin.sock");

    private string AgentState => Path.Combine(directory, "agent");

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        if (agent is not null)
        {
            try
            {
                await agent;
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (flushing is not null)
        {
            await flushing;
        }

        service?.Dispose();
        if (core is not null)
        {
            await core.DisposeAsync();
        }

        keys.Dispose();
        stop.Dispose();
        SqliteConnection.ClearAllPools();
        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // A step process may still hold its directory for a moment.
        }

        Assert.Empty(leaks);
    }

    private static (int Code, string Out, string Err) Run(string? input, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var reader = new StringReader(input ?? string.Empty);
        return (Cli.Run(args, reader, output, error), output.ToString(), error.ToString());
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read)
    {
        using var connection = PlatformDatabase.Open(Path.Combine(directory, "core", "platform.db"));
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var rows = command.ExecuteReader();
        var list = new List<T>();
        while (rows.Read())
        {
            list.Add(read(rows));
        }

        return list;
    }

    private static async Task<T> Eventually<T>(Func<T> read, Func<T, bool> done, int seconds = 90)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var value = read();
            if (done(value) || DateTime.UtcNow > deadline)
            {
                return value;
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Starts the core, sets it up with the CLI and publishes the two step types with the fixture as
    /// their entry file.</summary>
    private async Task StartCore()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport of the administration channel");
        core = await CoreRuntime.StartAsync(new CoreOptions(Path.Combine(directory, "core"), "1.2.3-test")
        {
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = CoreSocket,
            AdminCallers = new CoreCallers(new AdminCaller("FAKE\\core-admin", "S-1-5-21-1-2-3-500", "interactive", 70, 1, true, true, false, false)),
            SchedulingInterval = TimeSpan.FromMilliseconds(100),
            Sessions = new AutomatRpa.Core.Scheduling.Agents.AgentSessionOptions { HeartbeatIntervalMs = 200, LeaseMs = 5000, LostAfterMs = 8000 },
        }, cancellation: TestContext.Current.CancellationToken);
        var setup = Run("fake-Admin-pass-0001\nfake recovery passphrase 0001\n", "setup", "--name", "Fake Corp", "--mode", "development", "--admin", "root.admin",
            "--tls-self-signed", "localhost,127.0.0.1", "--recovery-key-out", Path.Combine(directory, "recovery.key"), "--admin-socket", CoreSocket);
        Assert.True(setup.Code == Cli.Ok, setup.Err);
        environmentId = core.Setup.Current()!.Environments.Single().Id;
        var step = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Steps", "flow_step.py"), TestContext.Current.CancellationToken);
        var files = new Dictionary<string, byte[]> { ["main.py"] = step, ["lib/notes.txt"] = Encoding.UTF8.GetBytes("fake support file\n") };
        core.StepTypes!.Publish(environmentId, Echo, files, "custom", Tester);
        core.StepTypes.Publish(environmentId, Add, files, "custom", Tester);
    }

    private async Task<string> StartAgent(IStepTypeSource? source = null)
    {
        var code = Run(null, "agent", "enrollment-code", "--environment", "development", "--admin-socket", CoreSocket);
        Assert.True(code.Code == Cli.Ok, code.Err);
        var credentials = new AgentCredentialManager(AgentState, keys, TimeProvider.System);
        var enrolled = await credentials.EnrollAsync(new Uri($"https://localhost:{core!.AgentAddress!.Port}"), code.Out.Trim(), "agent-e2e", "9.8.7-test", TestContext.Current.CancellationToken);
        var logs = new AttemptLogShipper(TimeProvider.System);
        var work = AgentProgram.Attempts(AgentState, 2, [], Python, credentials, logs, TimeProvider.System, TextWriter.Null, source);
        flushing = logs.RunAsync(TimeSpan.FromMilliseconds(100), stop.Token);
        service = new AgentService(credentials, work, new AgentServiceOptions("9.8.7-test", 2, []), TextWriter.Null, TimeProvider.System);
        agent = service.RunAsync(stop.Token);
        return enrolled.AgentId;
    }

    private string Enqueue(string name) => Enqueue("greet.flow.yaml", Flow,
        [new RunParameterValue("name", "string", JsonValue.Create(name).ToJsonString()), new RunParameterValue("amount", "decimal", "\"10.50\"")]);

    private string Enqueue(string file, string flow, IReadOnlyList<RunParameterValue> parameters)
    {
        using (var connection = PlatformDatabase.Open(Path.Combine(directory, "core", "platform.db")))
        using (var folder = connection.CreateCommand())
        {
            folder.CommandText = "INSERT OR IGNORE INTO folders (id, environment_id, name, created_at) VALUES ('folder', @environment, 'f', 0);";
            folder.Parameters.AddWithValue("@environment", environmentId);
            folder.ExecuteNonQuery();
        }

        var published = core!.PublishFlow(new FlowPublishRequest(environmentId, "folder", file, Encoding.UTF8.GetBytes(flow), FlowOrigin.Cli, "tester"));
        Assert.True(published.IsPublished, string.Join("; ", published.Diagnostics.Select(d => d.Code)));
        return core.Queue!.Enqueue(new RunRequest(environmentId, published.FlowId!, published.VersionId!, RunPriority.Normal, TriggerKind.Api, "tester", "sha256:00",
            parameters));
    }

    private string State(string runId) => Query($"SELECT state FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();

    [Fact]
    public async Task RF_002_a_flow_runs_on_the_products_core_and_agent_with_step_type_files_fetched_from_the_core()
    {
        await StartCore();
        await StartAgent();

        var runId = Enqueue("Ana");

        Assert.Equal("succeeded", await Eventually(() => State(runId), s => s is "succeeded" or "failed"));
        Assert.Equal(2L, Query($"SELECT count(*) FROM step_runs WHERE run_id = '{runId}' AND state = 'succeeded';", r => r.GetInt64(0)).Single());
        var storePath = Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();
        using (var store = RunStore.Open(Path.Combine(directory, "core", storePath)))
        {
            Assert.Equal(("succeeded", """{"total":"13.50"}"""), (store.Result()!.Value.Status, store.Result()!.Value.OutputsJson));
        }

        // The agent ran the files it fetched: one folder per content hash, complete, with the manifest. Next to them, the
        // catalog folder holds the bootstrap every Python step starts with (DEC-160).
        Assert.True(File.Exists(Path.Combine(AgentState, "step-types", "catalog", "bootstrap.py")));
        var cached = Directory.GetDirectories(Path.Combine(AgentState, "step-types")).Where(d => Path.GetFileName(d) != "catalog").ToArray();
        Assert.Equal(2, cached.Length);
        Assert.All(cached, folder =>
        {
            Assert.True(File.Exists(Path.Combine(folder, ".complete")));
            Assert.True(File.Exists(Path.Combine(folder, "files", "main.py")));
            Assert.Equal("fake support file\n", File.ReadAllText(Path.Combine(folder, "files", "lib", "notes.txt")));
        });
        // The attempt folders are gone once the processes ended (CA-012.4).
        Assert.Empty(Directory.Exists(Path.Combine(AgentState, "attempts")) ? Directory.GetDirectories(Path.Combine(AgentState, "attempts")) : []);
    }

    [Fact]
    public async Task DEC_116_the_initial_catalog_runs_an_api_call_and_a_data_sum_on_the_products_core_and_agent()
    {
        await StartCore();
        // Published with origin standard into the environment, with the SDK the steps import.
        var http = core!.StepTypes!.Listing(environmentId, "std.http.get_json", "1.0.0");
        Assert.NotNull(http);
        Assert.Contains(http.Files, f => f.Path == "sdk/automatrpa/step.py");
        Assert.Equal("standard", Query("SELECT origin FROM step_types WHERE name = 'std.data.csv_sum';", r => r.GetString(0)).Single());
        Assert.NotNull(core.StepTypes.Listing(environmentId, "std.web.page_title", "1.0.0"));
        // DEC-117: the environment has its default folder, created once.
        Assert.Equal(["default"], Query($"SELECT name FROM folders WHERE environment_id = '{environmentId}';", r => r.GetString(0)));
        Assert.Equal(0, AutomatRpa.Core.Identity.DefaultFolders.Ensure(PlatformDatabase.Open(Path.Combine(directory, "core", "platform.db")), [environmentId], TimeProvider.System));
        await StartAgent();

        // The API scenario reads a JSON document from a local server; the data scenario sums a column exactly.
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.MapGet("/rates", () => Results.Json(new { currency = "BRL", rate = 5.25 }));
        await server.StartAsync(TestContext.Current.CancellationToken);
        var url = server.Urls.First() + "/rates";
        var flow = """
            schema: automatrpa/flow/v1
            id: demo_api_data
            params:
              url: { type: string, required: true }
              csv: { type: string, required: true }
            steps:
              - id: fetch
                uses: std.http.get_json@1.0.0
                with: { url: "${{ params.url }}", field: currency }
              - id: total
                uses: std.data.csv_sum@1.0.0
                with: { csv: "${{ params.csv }}", column: amount }
            outputs:
              currency: ${{ steps.fetch.outputs.value }}
              rows: ${{ steps.total.outputs.rows }}
              total: ${{ steps.total.outputs.total }}
            """.ReplaceLineEndings("\n");
        var runId = Enqueue("demo.flow.yaml", flow,
            [new RunParameterValue("url", "string", JsonValue.Create(url).ToJsonString()),
             new RunParameterValue("csv", "string", JsonValue.Create("item,amount\nfake a,10.10\nfake b,0.20\nfake c,3\n").ToJsonString())]);

        Assert.Equal("succeeded", await Eventually(() => State(runId), s => s is "succeeded" or "failed"));
        var storePath = Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();
        using var store = RunStore.Open(Path.Combine(directory, "core", storePath));
        Assert.Equal(("succeeded", """{"currency":"BRL","rows":3,"total":"13.30"}"""), (store.Result()!.Value.Status, store.Result()!.Value.OutputsJson));
    }

    [Fact]
    public async Task DEC_116_a_bad_manifest_is_skipped_and_a_changed_version_is_never_replaced()
    {
        await StartCore();
        var root = Directory.CreateDirectory(Path.Combine(directory, "catalog-test")).FullName;
        WriteStepType(root, "demo.ok", "1.0.0", "demo.ok", "print('v1')\n");
        WriteStepType(root, "demo.bad", "1.0.0", "demo.other", "print('x')\n");
        var log = new List<string>();

        Assert.Equal(["demo.ok@1.0.0"], InitialCatalog.Publish(root, core!.StepTypes!, [environmentId], log.Add));
        Assert.Contains(log, l => l.Contains("demo.bad/1.0.0", StringComparison.Ordinal));
        var before = core.StepTypes!.Listing(environmentId, "demo.ok", "1.0.0")!.ContentHash;
        WriteStepType(root, "demo.ok", "1.0.0", "demo.ok", "print('changed')\n");
        InitialCatalog.Publish(root, core.StepTypes, [environmentId], log.Add);

        Assert.Contains(log, l => l.Contains($"demo.ok@1.0.0 exists in environment {environmentId} with another content", StringComparison.Ordinal));
        Assert.Equal(before, core.StepTypes.Listing(environmentId, "demo.ok", "1.0.0")!.ContentHash);
        Assert.Empty(InitialCatalog.Publish(Path.Combine(root, "missing"), core.StepTypes, [environmentId], log.Add));
    }

    private static void WriteStepType(string root, string folder, string version, string name, string code)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, folder, version)).FullName;
        File.WriteAllText(Path.Combine(path, "manifest.json"),
            $$$"""{"manifest_version":1,"name":"{{{name}}}","version":"{{{version}}}","contract_version":1,"runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"}}""");
        File.WriteAllText(Path.Combine(path, "main.py"), code);
    }

    [Fact]
    public async Task ADR_009_the_log_lines_of_an_attempt_reach_the_cores_run_store_in_order()
    {
        await StartCore();
        await StartAgent();

        var runId = Enqueue("Ana");

        Assert.Equal("succeeded", await Eventually(() => State(runId), s => s is "succeeded" or "failed"));
        var storePath = Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();
        var greet = Query($"SELECT a.id FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}' AND s.node_id = 'greet' AND a.state = 'succeeded';",
            r => r.GetString(0)).Single();
        using var store = new SqliteConnection($"Data Source={Path.Combine(directory, "core", storePath, "run.db")};Mode=ReadOnly;Pooling=False");
        store.Open();
        using var command = store.CreateCommand();
        command.CommandText = "SELECT seq, source, message FROM logs WHERE attempt_id = @attempt ORDER BY seq;";
        command.Parameters.AddWithValue("@attempt", greet);
        var lines = new List<(long Seq, string Source, string Message)>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                lines.Add((rows.GetInt64(0), rows.GetString(1), rows.GetString(2)));
            }
        }

        // On failure, say everything that was seen: the intermittent failure under load (continuity record,
        // section 5) has not been explained yet.
        var attempts = Query($"SELECT a.id || ' ' || s.node_id || ' ' || a.state || ' ' || COALESCE(a.number, '-') FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}' ORDER BY a.dispatch_seq;",
            r => r.GetString(0));
        var seen = $"attempt {greet}; lines: [{string.Join("; ", lines.Select(l => $"{l.Seq} {l.Source} {l.Message}"))}]; attempts: [{string.Join("; ", attempts)}]";
        Assert.True(lines.Any(l => l is { Source: "step", Message: "echoing" }), seen);
        Assert.True(Enumerable.Range(1, lines.Count).Select(i => (long)i).SequenceEqual(lines.Select(l => l.Seq)), seen);
    }

    [Fact]
    public async Task CA_024_4_the_agent_refuses_step_type_files_that_do_not_match_the_hash_of_the_dispatch()
    {
        await StartCore();
        // Between the core and the agent, one byte of a file changes.
        var tampering = new Tampering(() => new CoreStepTypeSource(new AgentCredentialManager(AgentState, keys, TimeProvider.System)));
        await StartAgent(tampering);

        var runId = Enqueue("Ana");

        // The start is refused before any process (ADR-007 rule 9); the core tries again and the run does not end.
        var refused = await Eventually(
            () => Query($"SELECT count(*) FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}' AND a.state NOT IN ('dispatched', 'running');", r => r.GetInt64(0)).Single(),
            count => count >= 1 && tampering.Copies >= 1, 30);
        Assert.True(tampering.Copies >= 1, "the agent never asked for the file");
        Assert.NotEqual("succeeded", State(runId));
        Assert.Equal(0L, Query($"SELECT count(*) FROM step_runs WHERE run_id = '{runId}' AND state = 'succeeded';", r => r.GetInt64(0)).Single());
        // Nothing of the refused version stays on disk as usable.
        Assert.DoesNotContain(Directory.GetDirectories(Path.Combine(AgentState, "step-types")), folder => File.Exists(Path.Combine(folder, ".complete")));
        _ = refused;
    }

    [Fact]
    public async Task RF_026_an_agent_reads_only_the_step_types_of_its_environment_and_needs_a_credential_in_force()
    {
        await StartCore();
        var agentId = await StartAgent();
        var credentials = new AgentCredentialManager(AgentState, keys, TimeProvider.System);
        var source = new CoreStepTypeSource(credentials);
        var known = core!.StepTypes!.Listing(environmentId, "test.echo", "1.0.0")!;

        var listing = await source.ListAsync(new StepTypeRef { Name = "test.echo", Version = "1.0.0" }, TestContext.Current.CancellationToken);
        Assert.Equal(known.ContentHash, listing.StepType.ContentHash);
        Assert.Equal(StepTypeContent.Hash(listing.ManifestJson, listing.Files.Select(f => new StepTypeFile(f.Path, f.Sha256, f.SizeBytes))), listing.StepType.ContentHash);
        await Assert.ThrowsAsync<CredentialException>(() => source.ListAsync(new StepTypeRef { Name = "test.unknown", Version = "1.0.0" }, TestContext.Current.CancellationToken));

        // Revoked: the same certificate reads nothing more (CA-012.1).
        Assert.Equal(Cli.Ok, Run(null, "agent", "revoke", agentId, "--admin-socket", CoreSocket).Code);
        await Assert.ThrowsAsync<CredentialException>(() => source.ListAsync(new StepTypeRef { Name = "test.echo", Version = "1.0.0" }, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RF_024_a_published_version_never_changes_and_its_paths_stay_inside_its_folder()
    {
        await StartCore();
        var store = core!.StepTypes!;
        var files = new Dictionary<string, byte[]> { ["main.py"] = [1, 2, 3] };

        var again = store.Publish(environmentId, Echo, new Dictionary<string, byte[]>
        {
            ["main.py"] = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Steps", "flow_step.py"), TestContext.Current.CancellationToken),
            ["lib/notes.txt"] = Encoding.UTF8.GetBytes("fake support file\n"),
        }, "custom", Tester);

        Assert.Equal(store.Listing(environmentId, "test.echo", "1.0.0")!.ContentHash, again.ContentHash);
        Assert.Throws<InvalidOperationException>(() => store.Publish(environmentId, Echo, files, "custom", Tester));
        foreach (var path in new[] { "../main.py", "/main.py", "a\\b.py", "a//b.py", "c:/x.py", "dir/./x.py", "CON.py", "x.py ", "" })
        {
            var bad = new Dictionary<string, byte[]>(files) { [path] = [1] };
            Assert.Throws<ArgumentException>(() => store.Publish(environmentId, Echo.Replace("1.0.0", "2.0.0", StringComparison.Ordinal), bad, "custom", Tester));
        }

        Assert.Throws<ArgumentException>(() => store.Publish(environmentId, Echo.Replace("1.0.0", "2.0.0", StringComparison.Ordinal),
            new Dictionary<string, byte[]> { ["other.py"] = [1] }, "custom", Tester));
        Assert.Throws<ArgumentException>(() => store.Publish(environmentId, Echo.Replace("1.0.0", "2.0.0", StringComparison.Ordinal),
            new Dictionary<string, byte[]> { ["main.py"] = [1], ["MAIN.py"] = [2] }, "custom", Tester));
        Assert.Null(store.Listing(environmentId, "test.echo", "2.0.0"));
        Assert.Null(store.Listing("another-environment", "test.echo", "1.0.0"));
        Assert.Single(Query("SELECT 1 FROM audit_events WHERE action = 'step_type.publish' AND target_label = 'test.echo 1.0.0';", _ => 1));
    }

    private sealed class CoreCallers(AdminCaller caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }

    /// <summary>Flips the first byte of every file on its way to the agent.</summary>
    private sealed class Tampering(Func<IStepTypeSource> inner) : IStepTypeSource
    {
        private int copies;

        public int Copies => Volatile.Read(ref copies);

        public Task<StepTypeFiles> ListAsync(StepTypeRef stepType, CancellationToken cancellation) => inner().ListAsync(stepType, cancellation);

        public async Task<string> CopyAsync(StepTypeRef stepType, string path, Stream destination, CancellationToken cancellation)
        {
            using var buffer = new MemoryStream();
            var hash = await inner().CopyAsync(stepType, path, buffer, cancellation);
            var bytes = buffer.ToArray();
            bytes[0] ^= 1;
            await destination.WriteAsync(bytes, cancellation);
            Interlocked.Increment(ref copies);
            return hash;
        }
    }

    /// <summary>An in-memory key store standing for the CNG machine keys, which exist only on Windows.</summary>
    private sealed class MemoryKeys : IMachineKeyStore, IDisposable
    {
        private readonly Dictionary<string, ECDsa> stored = new(StringComparer.Ordinal);

        public X509Certificate2 Create(string name, string subject)
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            lock (stored)
            {
                stored.Add(name, key);
            }

            var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256);
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(400));
            return Open(name, created.RawData)!;
        }

        public X509Certificate2? Open(string name, byte[] certificate)
        {
            lock (stored)
            {
                if (!stored.TryGetValue(name, out var key))
                {
                    return null;
                }

                using var publicOnly = X509CertificateLoader.LoadCertificate(certificate);
                using var withKey = publicOnly.CopyWithPrivateKey(key);
                return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
            }
        }

        public void Delete(string name)
        {
            lock (stored)
            {
                if (stored.Remove(name, out var key))
                {
                    key.Dispose();
                }
            }
        }

        public void Dispose()
        {
            lock (stored)
            {
                foreach (var key in stored.Values)
                {
                    key.Dispose();
                }

                stored.Clear();
            }
        }
    }
}
