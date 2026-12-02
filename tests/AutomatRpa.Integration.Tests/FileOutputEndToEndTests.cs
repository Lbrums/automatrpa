using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Orchestration.Queue;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Dispatch;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Protocol.Agent.V1;
using Grpc.Net.Client;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomatRpa.Integration.Tests;

/// <summary>Table and artifact outputs end to end (RF-010, CA-010.3, CA-004.6): a step written with the Python SDK
/// writes a table of more than 2 MiB with <c>ctx.table</c>, an artifact, a kept screenshot and a text over the inline
/// limit; the agent uploads the files over the real transport before the result, and the core loads the table into
/// <c>run.db</c>, registers the artifacts and gives the table value to the flow's outputs.</summary>
public sealed class FileOutputEndToEndTests : IDisposable
{
    private const string Rows = """
        {"manifest_version":1,"name":"test.rows","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "inputs":{"rows":{"type":"int","required":true},"text_bytes":{"type":"int","required":true}},
         "outputs":{"rows":{"type":"table","columns":[{"name":"n","type":"int"},{"name":"label","type":"string"},{"name":"amount","type":"decimal"},{"name":"even","type":"bool"}]},
                    "report":{"type":"artifact"},"text":{"type":"string"}}}
        """;

    private static readonly string Flow = """
        schema: automatrpa/flow/v1
        id: table_rows
        steps:
          - id: rows
            uses: test.rows@1.0.0
            with:
              rows: 30000
              text_bytes: 1500000
        outputs:
          rows: ${{ steps.rows.outputs.rows }}
        """.ReplaceLineEndings("\n");

    private readonly string agentState = Directory.CreateTempSubdirectory("arp-files-agent-").FullName;
    private readonly List<SqliteConnection> connections = [];

    public void Dispose()
    {
        foreach (var connection in connections)
        {
            connection.Dispose();
        }

        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(agentState, recursive: true);
        }
        catch (IOException)
        {
            // A step process may still hold its directory for a moment on Windows.
        }
    }

    private SqliteConnection Open(CoreServer core)
    {
        var connection = PlatformDatabase.Open(core.DatabasePath);
        connections.Add(connection);
        return connection;
    }

    [Fact]
    public async Task CA_010_3_a_table_written_with_the_sdk_above_the_message_limit_reaches_the_run_store_end_to_end()
    {
        await using var core = await CoreServer.StartAsync();
        var clock = TimeProvider.System;
        using (var seed = Open(core).CreateCommand())
        {
            seed.CommandText = $"""
                INSERT INTO step_types (id, environment_id, name, origin, created_at) VALUES ('st-rows', 'env-dev', 'test.rows', 'custom', 0);
                INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, created_by, created_at)
                  VALUES ('stv-rows', 'st-rows', '1.0.0', '{Rows}', 'h', 'h', '1', 't', 0);
                """;
            seed.ExecuteNonQuery();
        }

        var transitions = new StateTransitions(clock, NullLogger<StateTransitions>.Instance);
        var published = new FlowPublisher(Open(core), new InMemoryStepTypeCatalog([StepTypeManifest.Parse(Rows)]), clock)
            .Publish(new FlowPublishRequest("env-dev", "folder", "rows.flow.yaml", Encoding.UTF8.GetBytes(Flow), FlowOrigin.Cli, "tester"));
        Assert.True(published.IsPublished, string.Join("; ", published.Diagnostics.Select(d => d.ToString())));
        var queue = new RunQueueStore(Open(core), transitions, clock, core.Data);
        var engineConnection = Open(core);
        var engine = new RunEngine(engineConnection, transitions, new CatalogStepTypes(engineConnection), new CelExpressionEvaluator(), core.Data, clock,
            NullLogger<RunEngine>.Instance);
        var loop = new SchedulingLoop(new RunDispatcher(queue, new DispatchLimits(4)),
            new StepDispatcher(engine, core.Hub, new CatalogStepTypes(engineConnection), core.Channel.DispatchAsync), () => core.Channel.CheckLostAsync());
        var runId = queue.Enqueue(new RunRequest("env-dev", published.FlowId!, published.VersionId!, RunPriority.Normal, TriggerKind.Api, "tester", "sha256:00", []));

        var types = new Dictionary<string, string> { ["rows"] = "table", ["report"] = "artifact", ["text"] = "string" };
        var launcher = new StepProcessLauncher(new TableStep(types), Path.Combine(agentState, "attempts"), new RunEndToEndTests.NoLogs(), clock);
        var runner = new AttemptRunner(launcher, new AgentStateStore(agentState), 2, clock, uploader: new DirectUploader(core.Address));
        var agent = core.Agent(CoreServer.AgentA, runner);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var agentRunning = agent.RunAsync(stop.Token);
        var loopRunning = loop.RunAsync(TimeSpan.FromMilliseconds(100), stop.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (core.Scalar($"SELECT state FROM runs WHERE id = '{runId}'") is not ("succeeded" or "failed"))
            {
                Assert.True(DateTime.UtcNow < deadline, "the run did not end");
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            // The run ends when the core commits the result; the agent clears its outbox when the acknowledgement
            // that follows reaches it, so the agent keeps running until then (ADR-007 rule 7).
            await OutboxEmptied(agentState, deadline);
        }
        finally
        {
            await stop.CancelAsync();
            await agentRunning;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loopRunning);
        }

        var runDirectory = core.Data.RunDirectory((string)core.Scalar($"SELECT store_path FROM runs WHERE id = '{runId}'")!);
        using var store = RunStore.Open(runDirectory);
        Assert.True(core.Scalar($"SELECT state FROM runs WHERE id = '{runId}'") is "succeeded",
            $"{core.Scalar($"SELECT failure_category FROM step_runs WHERE run_id = '{runId}'")}");
        var stepRun = (string)core.Scalar($"SELECT id FROM step_runs WHERE run_id = '{runId}' AND node_id = 'rows'")!;
        var outputs = store.Outputs(stepRun);
        var table = store.Tables(stepRun)["rows"];
        Assert.Equal(30000L, table.RowCount);
        var loaded = store.TableRows(table.TableName);
        Assert.Equal(30000, loaded.Count);
        Assert.Equal(new object?[] { 7L, "fake customer 7 " + new string('z', 40), "0.07", null }, loaded[6]);
        Assert.Equal(new object?[] { 8L, "fake customer 8 " + new string('z', 40), "0.08", 1L }, loaded[7]);
        Assert.True(new FileInfo(Path.Combine(runDirectory, "run.db")).Length > 2 * 1024 * 1024);

        // The flow's output is the table value, with the rows the core counted.
        var result = JsonNode.Parse(store.Result()!.Value.OutputsJson)!;
        Assert.Equal(30000L, (long)result["rows"]!["row_count"]!);

        // The artifact output, the kept screenshot and the text over the inline limit are artifacts of the run.
        var artifacts = store.Artifacts();
        Assert.Equal("fake report", File.ReadAllText(Path.Combine(runDirectory, "artifacts", outputs["report"].ArtifactId!)));
        Assert.Contains(artifacts.Values, a => a is { Name: "screen", Kind: "screenshot", MediaType: "image/png" });
        Assert.Equal("artifact", outputs["text"].Type);
        Assert.Equal(1500000, ((string)JsonNode.Parse(File.ReadAllText(Path.Combine(runDirectory, "artifacts", outputs["text"].ArtifactId!)))!).Length);
        Assert.Equal(3, artifacts.Count);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(agentState, "outbox")));
    }

    private static async Task OutboxEmptied(string agentState, DateTime deadline)
    {
        while (Directory.EnumerateFileSystemEntries(Path.Combine(agentState, "outbox")).Any())
        {
            Assert.True(DateTime.UtcNow < deadline, "the agent did not clear its outbox after the result acknowledgement");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private const string Evidence = """
        {"manifest_version":1,"name":"test.evidence","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},"outputs":{"text":{"type":"string"}}}
        """;

    [Fact]
    public async Task CA_013_3_a_failed_step_keeps_its_screenshot_as_an_artifact_of_the_attempt_end_to_end()
    {
        await using var core = await CoreServer.StartAsync();
        var clock = TimeProvider.System;
        using (var seed = Open(core).CreateCommand())
        {
            seed.CommandText = $"""
                INSERT INTO step_types (id, environment_id, name, origin, created_at) VALUES ('st-ev', 'env-dev', 'test.evidence', 'custom', 0);
                INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, created_by, created_at)
                  VALUES ('stv-ev', 'st-ev', '1.0.0', '{Evidence}', 'h', 'h', '1', 't', 0);
                """;
            seed.ExecuteNonQuery();
        }

        var flow = "schema: automatrpa/flow/v1\nid: evidence\nsteps:\n  - id: page\n    uses: test.evidence@1.0.0\n";
        var transitions = new StateTransitions(clock, NullLogger<StateTransitions>.Instance);
        var published = new FlowPublisher(Open(core), new InMemoryStepTypeCatalog([StepTypeManifest.Parse(Evidence)]), clock)
            .Publish(new FlowPublishRequest("env-dev", "folder", "evidence.flow.yaml", Encoding.UTF8.GetBytes(flow), FlowOrigin.Cli, "tester"));
        Assert.True(published.IsPublished, string.Join("; ", published.Diagnostics.Select(d => d.ToString())));
        var queue = new RunQueueStore(Open(core), transitions, clock, core.Data);
        var engineConnection = Open(core);
        var engine = new RunEngine(engineConnection, transitions, new CatalogStepTypes(engineConnection), new CelExpressionEvaluator(), core.Data, clock,
            NullLogger<RunEngine>.Instance);
        var loop = new SchedulingLoop(new RunDispatcher(queue, new DispatchLimits(4)),
            new StepDispatcher(engine, core.Hub, new CatalogStepTypes(engineConnection), core.Channel.DispatchAsync), () => core.Channel.CheckLostAsync());
        var runId = queue.Enqueue(new RunRequest("env-dev", published.FlowId!, published.VersionId!, RunPriority.Normal, TriggerKind.Api, "tester", "sha256:00", []));
        var launcher = new StepProcessLauncher(new FixtureStep("evidence_step.py"), Path.Combine(agentState, "attempts"), new RunEndToEndTests.NoLogs(), clock);
        var runner = new AttemptRunner(launcher, new AgentStateStore(agentState), 2, clock, uploader: new DirectUploader(core.Address));
        var agent = core.Agent(CoreServer.AgentA, runner);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var agentRunning = agent.RunAsync(stop.Token);
        var loopRunning = loop.RunAsync(TimeSpan.FromMilliseconds(100), stop.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (core.Scalar($"SELECT state FROM runs WHERE id = '{runId}'") is not ("succeeded" or "failed"))
            {
                Assert.True(DateTime.UtcNow < deadline, "the run did not end");
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            // The run ends when the core commits the result; the agent clears its outbox when the acknowledgement
            // that follows reaches it, so the agent keeps running until then (ADR-007 rule 7).
            await OutboxEmptied(agentState, deadline);
        }
        finally
        {
            await stop.CancelAsync();
            await agentRunning;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loopRunning);
        }

        // The failure stays the step's: permanent, with its message; the screenshot is an artifact of the attempt.
        Assert.Equal("failed", core.Scalar($"SELECT state FROM runs WHERE id = '{runId}'"));
        Assert.Equal("permanent", core.Scalar($"SELECT failure_category FROM step_runs WHERE run_id = '{runId}'"));
        var runDirectory = core.Data.RunDirectory((string)core.Scalar($"SELECT store_path FROM runs WHERE id = '{runId}'")!);
        using var store = RunStore.Open(runDirectory);
        var shot = Assert.Single(store.Artifacts().Values);
        Assert.Equal(("screenshot", "screenshot", "image/png"), (shot.Name, shot.Kind, shot.MediaType));
        // A dispatch the agent refused while its slots were starting is an attempt too, with no number (ADR-007, `DispatchRefused`): the
        // screenshot belongs to the attempt that ran the step.
        Assert.Equal(core.Scalar($"SELECT a.id FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}' AND a.state <> 'refused'"), shot.AttemptId);
        Assert.Equal("\x89PNG\r\n\x1a\nfake screenshot", Encoding.Latin1.GetString(File.ReadAllBytes(RunStoreFiles.ArtifactFile(runDirectory, shot.Id))));
        // The API finds it by its id (DEC-131); nothing else of the failed attempt is kept.
        Assert.Equal(runId, core.Scalar($"SELECT run_id FROM artifact_locations WHERE artifact_id = '{shot.Id}'"));
        Assert.False(Directory.Exists(Path.Combine(runDirectory, "attempt-files")) && Directory.EnumerateFileSystemEntries(Path.Combine(runDirectory, "attempt-files")).Any());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(agentState, "outbox")));
    }

    /// <summary>An SDK step of the test's <c>Steps</c> folder, run by the machine's Python.</summary>
    private sealed class FixtureStep(string file) : IStepProgramResolver
    {
        public StepProgram Resolve(Dispatch dispatch) =>
            new RunEndToEndTests.FlowSteps().Resolve(dispatch) is var flow
                ? new StepProgram(flow.FileName, ["-I", Path.Combine(AppContext.BaseDirectory, "Steps", file)])
                : throw new InvalidOperationException();
    }

    /// <summary>The SDK step <c>Steps/table_step.py</c>, with the output types of its manifest.</summary>
    private sealed class TableStep(IReadOnlyDictionary<string, string> types) : IStepProgramResolver
    {
        public StepProgram Resolve(Dispatch dispatch) =>
            new RunEndToEndTests.FlowSteps().Resolve(dispatch) is var flow
                ? new StepProgram(flow.FileName, ["-I", Path.Combine(AppContext.BaseDirectory, "Steps", "table_step.py")], types)
                : throw new InvalidOperationException();
    }

    /// <summary>The upload over the agent channel with the test agent's certificate, as
    /// <see cref="CoreAttemptFileUploader"/> does with an enrolled credential.</summary>
    private sealed class DirectUploader(Uri core) : IAttemptFileUploader
    {
        public async Task<AckStatus> UploadAsync(AttemptRef attempt, FileEntry file, string localPath, CancellationToken cancellation)
        {
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    ClientCertificates = [CoreServer.AgentA],
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                        certificate is not null && CertificateFingerprints.Of(new X509Certificate2(certificate)) == CertificateFingerprints.Of(CoreServer.ServerCertificate),
                },
            };
            using var channel = GrpcChannel.ForAddress(core, new GrpcChannelOptions { HttpHandler = handler });
            using var call = new AgentChannel.AgentChannelClient(channel).PutAttemptFile(cancellationToken: cancellation);
            await AttemptFileChunks.WriteAsync(call.RequestStream, attempt, file, localPath, cancellation);
            await call.RequestStream.CompleteAsync();
            return (await call.ResponseAsync).Status;
        }
    }
}
