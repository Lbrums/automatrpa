using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Orchestration.Attempts;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Orchestration.Queue;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Expressions;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomatRpa.Core.Orchestration.Tests;

/// <summary>The engine of a sequential flow (RF-002, RF-023, ADR-005; M1) over the real platform database, run
/// store, catalog, publisher, queue and attempt ledger. Step attempts are played through the ledger, as the agent
/// session would.</summary>
public sealed class RunEngineTests
{
    private const string Echo = """
        {"manifest_version":1,"name":"test.echo","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},"capabilities":["python-3.12"],
         "inputs":{"message":{"type":"string","required":true},"repeat":{"type":"int","default":1}},
         "outputs":{"echo":{"type":"string"},"length":{"type":"int"}},
         "credentials":{"auth":{"kinds":["token","username_password"]},"proxy":{"kinds":["username_password"]}}}
        """;

    private const string Add = """
        {"manifest_version":1,"name":"test.add","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "inputs":{"a":{"type":"decimal","required":true},"b":{"type":"decimal","required":true}},
         "outputs":{"total":{"type":"decimal"}}}
        """;

    private static readonly string Flow = """
        schema: automatrpa/flow/v1
        id: sample_flow
        params:
          name: { type: string, required: true }
          amount: { type: decimal, default: "10.50" }
        steps:
          - id: greet
            uses: test.echo@1.0.0
            with:
              message: "Hello ${{ params.name }}"
            timeout: 30s
          - id: sum
            uses: test.add@1.0.0
            with:
              a: ${{ params.amount }}
              b: ${{ decimal(steps.greet.outputs.length) }}
        outputs:
          total: ${{ steps.sum.outputs.total }}
          greeting: ${{ steps.greet.outputs.echo }}
        """.ReplaceLineEndings("\n");

    private sealed class Run : IDisposable
    {
        private int results;

        public Run(string flow = "", string parameters = """{"name":"Ana","amount":"10.50"}""", bool catalogComplete = true)
        {
            Db = new OrchestrationDatabase();
            Db.Execute($"""
                INSERT INTO step_types (id, environment_id, name, origin, created_at) VALUES ('st-echo', 'env-test', 'test.echo', 'custom', 0), ('st-add', 'env-test', 'test.add', 'custom', 0);
                INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, created_by, created_at)
                  VALUES ('stv-echo', 'st-echo', '1.0.0', '{Echo.Replace("'", "''", StringComparison.Ordinal)}', 'h', 'h', '1', 't', 0);
                """);
            if (catalogComplete)
            {
                Db.Execute($"""
                    INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, created_by, created_at)
                      VALUES ('stv-add', 'st-add', '1.0.0', '{Add.Replace("'", "''", StringComparison.Ordinal)}', 'h', 'h', '1', 't', 0);
                    """);
            }

            var catalog = new InMemoryStepTypeCatalog([StepTypeManifest.Parse(Echo), StepTypeManifest.Parse(Add)]);
            var published = new FlowPublisher(Db.Connection, catalog, Db.Clock).Publish(new FlowPublishRequest(
                "env-test", "folder-test", "sample.flow.yaml", Encoding.UTF8.GetBytes(flow.Length == 0 ? Flow : flow), FlowOrigin.Cli, "tester"));
            Assert.True(published.IsPublished, string.Join("; ", published.Diagnostics.Select(d => d.ToString())));

            Data = new RunDataRoot(Db.DataDirectory);
            var facts = new CatalogStepTypes(Db.Connection);
            Ledger = new AttemptLedger(Db.Connection, Db.Transitions, facts, Db.Clock, NullLogger<AttemptLedger>.Instance, Data);
            Engine = new RunEngine(Db.Connection, Db.Transitions, facts, new CelExpressionEvaluator(), Data, Db.Clock, NullLogger<RunEngine>.Instance);
            var queue = new RunQueueStore(Db.Connection, Db.Transitions, Db.Clock, Data);
            var values = JsonNode.Parse(parameters)!.AsObject();
            Id = queue.Enqueue(new RunRequest("env-test", published.FlowId!, published.VersionId!, RunPriority.Normal, TriggerKind.Api, "tester", "sha256:00",
                [.. values.Select(p => new RunParameterValue(p.Key, p.Key == "amount" ? "decimal" : "string", p.Value!.ToJsonString()))]));
            Assert.Equal(Id, queue.StartNext(10)!.RunId);
        }

        public OrchestrationDatabase Db { get; }

        public RunDataRoot Data { get; }

        public AttemptLedger Ledger { get; }

        public RunEngine Engine { get; }

        public string Id { get; }

        public RunStore Store() => RunStore.Open(Data.RunDirectory((string)Db.Scalar($"SELECT store_path FROM runs WHERE id = '{Id}'")!));

        public string? RunState => Db.Scalar($"SELECT state FROM runs WHERE id = '{Id}'") as string;

        public string? StepState(string node) => Db.Scalar($"SELECT state FROM step_runs WHERE run_id = '{Id}' AND node_id = '{node}'") as string;

        /// <summary>Dispatches the ready step to the test agent, starts it and reports how it ended.</summary>
        public void Finish(ReadyStep step, AttemptOutcome outcome, string outputs = "{}", string? category = null)
        {
            var attempt = Ledger.Dispatch(step.StepRunId, "agent-test");
            Assert.True(Ledger.Started("agent-test", attempt.Key));
            Assert.Equal(ResultStatus.Accepted, Ledger.Complete("agent-test",
                new AttemptResult($"result-{++results}", attempt.Key, outcome, category, Db.Clock.GetUtcNow(), outputs, "fake failure")));
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public void RF_002_a_sequence_runs_step_by_step_with_inputs_from_params_and_earlier_outputs()
    {
        using var run = new Run();

        var greet = Assert.Single(run.Engine.Advance(run.Id));
        Assert.Equal(("test.echo", "1.0.0", "stv-echo", 30000u), (greet.StepType, greet.StepVersion, greet.StepTypeVersionId, greet.TimeoutMs));
        Assert.Equal("""{"message":"Hello Ana","repeat":1}""", greet.InputsJson);
        Assert.Equal(["python-3.12"], greet.Capabilities);
        // DEC-120: a step run is created when its node is reached.
        Assert.Equal(["pending", null], new[] { run.StepState("greet"), run.StepState("sum") });

        run.Finish(greet, AttemptOutcome.Succeeded, """{"echo":"Hello Ana","length":9}""");
        var sum = Assert.Single(run.Engine.Advance(run.Id));
        Assert.Equal("""{"a":"10.50","b":"9"}""", sum.InputsJson);

        run.Finish(sum, AttemptOutcome.Succeeded, """{"total":"19.50"}""");
        Assert.Empty(run.Engine.Advance(run.Id));

        Assert.Equal("succeeded", run.RunState);
        using var store = run.Store();
        Assert.Equal(("succeeded", null, """{"total":"19.50","greeting":"Hello Ana"}"""), store.Result());
        Assert.Equal(greet.InputsJson, store.Inputs(greet.StepRunId));
        Assert.NotNull(run.Db.Scalar($"SELECT finished_at FROM runs WHERE id = '{run.Id}'"));
        Assert.Empty(run.Engine.RunningRuns());
    }

    [Fact]
    public void CA_004_7_a_ready_step_names_only_the_credentials_its_manifest_declares_and_the_flow_binds()
    {
        using var run = new Run(Flow.Replace("""
                  message: "Hello ${{ params.name }}"
            """, """
                  message: "Hello ${{ params.name }}"
                credentials: { auth: erp-api }
            """, StringComparison.Ordinal));

        var greet = Assert.Single(run.Engine.Advance(run.Id));

        Assert.Equal(run.Db.Scalar($"SELECT flow_id FROM runs WHERE id = '{run.Id}'"), greet.FlowId);
        Assert.Equal("greet", greet.StepId);
        var credential = Assert.Single(greet.Credentials!);
        Assert.Equal(("auth", "erp-api"), (credential.Name, credential.SecretName));
        Assert.Equal(["token", "username_password"], credential.Kinds);
    }

    [Fact]
    public void CA_011_3_a_step_failed_before_dispatch_fails_as_permanent_and_ends_the_run()
    {
        using var run = new Run();
        var greet = Assert.Single(run.Engine.Advance(run.Id));

        Assert.True(run.Engine.FailBeforeDispatch(run.Id, greet.StepRunId, "permanent", "secret_not_authorized",
            new Dictionary<string, string> { ["credential"] = "auth" }));

        Assert.Equal(("failed", "failed", null), (run.RunState, run.StepState("greet"), run.StepState("sum")));
        Assert.Equal("permanent", run.Db.Scalar($"SELECT failure_category FROM step_runs WHERE id = '{greet.StepRunId}'"));
        Assert.Equal("permanent", run.Db.Scalar($"SELECT failure_category FROM runs WHERE id = '{run.Id}'"));
        Assert.Equal(2L, run.Db.Scalar($"SELECT count(*) FROM state_transitions WHERE entity_id = '{greet.StepRunId}' AND cause = 'secret_not_authorized'"));
        Assert.Equal(0L, run.Db.Scalar($"SELECT count(*) FROM attempts WHERE step_run_id = '{greet.StepRunId}'"));
        using var store = run.Store();
        var (state, error, _) = store.Result()!.Value;
        Assert.Equal("failed", state);
        Assert.Equal("""{"code":"secret_not_authorized","step":"greet","credential":"auth"}""", error);

        Assert.False(run.Engine.FailBeforeDispatch(run.Id, greet.StepRunId, "permanent", "again", new Dictionary<string, string>()));
    }

    [Fact]
    public void RF_011_failing_before_dispatch_only_applies_to_a_pending_step_of_a_running_run()
    {
        using var run = new Run();
        var greet = Assert.Single(run.Engine.Advance(run.Id));
        run.Ledger.Dispatch(greet.StepRunId, "agent-test");

        Assert.False(run.Engine.FailBeforeDispatch(run.Id, greet.StepRunId, "internal", "vault_unavailable", new Dictionary<string, string>()));
        Assert.False(run.Engine.FailBeforeDispatch("no-such-run", greet.StepRunId, "internal", "vault_unavailable", new Dictionary<string, string>()));
        Assert.False(run.Engine.FailBeforeDispatch(run.Id, "no-such-step", "internal", "vault_unavailable", new Dictionary<string, string>()));
        Assert.Throws<ArgumentException>(() => run.Engine.FailBeforeDispatch(run.Id, greet.StepRunId, "transient", "x", new Dictionary<string, string>()));
        Assert.Equal("running", run.StepState("greet"));
    }

    [Fact]
    public void RF_009_advancing_again_changes_nothing_and_offers_the_same_inputs()
    {
        using var run = new Run();

        var first = Assert.Single(run.Engine.Advance(run.Id));
        var again = Assert.Single(run.Engine.Advance(run.Id));

        Assert.Equal(first, again with { Capabilities = first.Capabilities, Credentials = first.Credentials });
        Assert.Equal(1L, run.Db.Scalar($"SELECT count(*) FROM step_runs WHERE run_id = '{run.Id}'"));
        Assert.Equal([run.Id], run.Engine.RunningRuns());
    }

    [Fact]
    public void RF_009_a_step_in_flight_offers_nothing_and_a_refused_dispatch_offers_it_again_with_the_same_inputs()
    {
        using var run = new Run();
        var greet = Assert.Single(run.Engine.Advance(run.Id));
        var attempt = run.Ledger.Dispatch(greet.StepRunId, "agent-test");

        Assert.Empty(run.Engine.Advance(run.Id));

        Assert.True(run.Ledger.Refused("agent-test", attempt.Key));
        Assert.Equal(greet.InputsJson, Assert.Single(run.Engine.Advance(run.Id)).InputsJson);
    }

    [Theory]
    [InlineData(AttemptOutcome.Failed, "transient", "transient")]
    [InlineData(AttemptOutcome.Failed, "permanent", "permanent")]
    [InlineData(AttemptOutcome.Cancelled, null, "internal")]
    public void RF_023_a_step_that_does_not_succeed_fails_the_run_and_no_step_after_it_runs(AttemptOutcome outcome, string? category, string runCategory)
    {
        using var run = new Run();
        var greet = Assert.Single(run.Engine.Advance(run.Id));

        run.Finish(greet, outcome, category: category);
        Assert.Empty(run.Engine.Advance(run.Id));

        // DEC-120: the steps after it are never reached; "skipped" is only for a branch not taken (RF-023).
        Assert.Equal(("failed", null), (run.RunState, run.StepState("sum")));
        Assert.Equal(runCategory, run.Db.Scalar($"SELECT failure_category FROM runs WHERE id = '{run.Id}'"));
        using var store = run.Store();
        var result = store.Result()!.Value;
        Assert.Equal("failed", result.Status);
        Assert.Equal("""{"code":"step_failed","step":"greet"}""", result.Message);
        Assert.Equal("step_failed", run.Db.Scalar($"SELECT cause FROM state_transitions WHERE entity_id = '{run.Id}' ORDER BY id DESC LIMIT 1"));
    }

    [Fact]
    public void ADR_005_an_input_that_cannot_be_resolved_fails_the_step_as_permanent_before_any_attempt()
    {
        var flow = Flow.Replace("b: ${{ decimal(steps.greet.outputs.length) }}", "b: ${{ params.amount / decimal(steps.greet.outputs.length - 9) }}", StringComparison.Ordinal);
        using var run = new Run(flow);
        run.Finish(Assert.Single(run.Engine.Advance(run.Id)), AttemptOutcome.Succeeded, """{"echo":"Hello Ana","length":9}""");

        Assert.Empty(run.Engine.Advance(run.Id));

        Assert.Equal(("failed", "failed"), (run.RunState, run.StepState("sum")));
        Assert.Equal("permanent", run.Db.Scalar($"SELECT failure_category FROM step_runs WHERE run_id = '{run.Id}' AND node_id = 'sum'"));
        Assert.Equal(0L, run.Db.Scalar($"SELECT count(*) FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.node_id = 'sum'"));
        using var store = run.Store();
        Assert.Equal("""{"code":"input_unresolved","step":"sum","input":"b","problem":"error"}""", store.Result()!.Value.Message);
    }

    [Fact]
    public void ADR_005_a_flow_output_that_cannot_be_resolved_fails_the_run()
    {
        var flow = Flow.Replace("total: ${{ steps.sum.outputs.total }}", "total: ${{ steps.sum.outputs.total / decimal(0) }}", StringComparison.Ordinal);
        using var run = new Run(flow);
        run.Finish(Assert.Single(run.Engine.Advance(run.Id)), AttemptOutcome.Succeeded, """{"echo":"x","length":1}""");
        run.Finish(Assert.Single(run.Engine.Advance(run.Id)), AttemptOutcome.Succeeded, """{"total":"1"}""");

        Assert.Empty(run.Engine.Advance(run.Id));

        Assert.Equal("failed", run.RunState);
        using var store = run.Store();
        Assert.Equal("""{"code":"output_unresolved","output":"total","problem":"error"}""", store.Result()!.Value.Message);
    }

    [Fact]
    public void RF_004_a_step_type_no_longer_in_the_catalog_fails_the_run_before_anything_runs()
    {
        using var run = new Run(catalogComplete: false);

        Assert.Empty(run.Engine.Advance(run.Id));

        Assert.Equal("failed", run.RunState);
        Assert.Equal(0L, run.Db.Scalar($"SELECT count(*) FROM step_runs WHERE run_id = '{run.Id}'"));
        using var store = run.Store();
        Assert.Equal("""{"code":"step_type_unavailable","step":"sum","uses":"test.add@1.0.0"}""", store.Result()!.Value.Message);
    }

    [Fact]
    public void RF_010_a_run_whose_store_is_gone_fails_as_interrupted()
    {
        using var run = new Run();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(run.Data.RunDirectory((string)run.Db.Scalar($"SELECT store_path FROM runs WHERE id = '{run.Id}'")!), recursive: true);

        Assert.Empty(run.Engine.Advance(run.Id));

        Assert.Equal(("failed", "interrupted"), (run.RunState, run.Db.Scalar($"SELECT failure_category FROM runs WHERE id = '{run.Id}'")));
    }

    [Fact]
    public void RF_002_a_run_that_is_not_running_is_left_alone()
    {
        using var run = new Run();
        run.Db.Execute($"UPDATE runs SET state = 'cancelled' WHERE id = '{run.Id}'");

        Assert.Empty(run.Engine.Advance(run.Id));
        Assert.Empty(run.Engine.Advance("no-such-run"));
        Assert.Equal(0L, run.Db.Scalar($"SELECT count(*) FROM step_runs WHERE run_id = '{run.Id}'"));
    }

    [Theory]
    [InlineData("250ms", 250)]
    [InlineData("30s", 30_000)]
    [InlineData("5m", 300_000)]
    [InlineData("2h", 7_200_000)]
    [InlineData("1d", 86_400_000)]
    public void RF_003_a_step_timeout_is_read_from_the_flow_duration(string text, double milliseconds)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), RunEngine.Duration(text));
    }

    [Fact]
    public void RF_003_a_step_without_a_timeout_gets_the_default()
    {
        using var run = new Run(Flow.Replace("    timeout: 30s\n", string.Empty, StringComparison.Ordinal));

        Assert.Equal((uint)TimeSpan.FromHours(1).TotalMilliseconds, Assert.Single(run.Engine.Advance(run.Id)).TimeoutMs);
    }
}

/// <summary>The catalog's answers about step type versions (RF-004, DEC-22), read only through its contract.</summary>
public sealed class CatalogStepTypesTests
{
    [Fact]
    public void RF_004_the_catalog_finds_versions_by_name_and_exact_version_and_reads_their_facts()
    {
        using var db = new OrchestrationDatabase();
        db.Execute("""
            INSERT INTO step_types (id, environment_id, name, origin, created_at) VALUES ('st', 'env-test', 'test.step', 'custom', 0);
            INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, idempotent, created_by, created_at)
              VALUES ('v1', 'st', '1.0.0', '{"name":"test.step"}', 'h', 'h', '1', 1, 't', 0), ('v2', 'st', '2.0.0', '{}', 'h', 'h', '1', 0, 't', 0);
            """);
        var catalog = new CatalogStepTypes(db.Connection);

        Assert.Equal(("v1", "v2"), (catalog.VersionId("env-test", "test.step", "1.0.0"), catalog.VersionId("env-test", "test.step", "2.0.0")));
        Assert.Null(catalog.VersionId("env-test", "test.step", "1.0"));
        Assert.Null(catalog.VersionId("env-other", "test.step", "1.0.0"));
        Assert.Equal((true, false, false), (catalog.IsIdempotent("v1"), catalog.IsIdempotent("v2"), catalog.IsIdempotent("nope")));
        Assert.Equal(("{\"name\":\"test.step\"}", null), (catalog.Manifest("v1"), catalog.Manifest("nope")));
    }
}
