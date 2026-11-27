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

/// <summary>The M4 flow language in the run engine (RF-002, RF-003, RF-009, ADR-005, DEC-58, DEC-120), over the real
/// platform database, run store, catalog, publisher, queue and attempt ledger. Attempts are played through the
/// ledger, as the agent session would; the test clock moves time for retries and time limits.</summary>
public sealed class BlockEngineTests
{
    internal const string Work = """
        {"manifest_version":1,"name":"test.work","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "inputs":{"name":{"type":"string","required":true},"note":{"type":"string","default":""}},
         "outputs":{"result":{"type":"string"},"count":{"type":"int"}}}
        """;

    internal const string Idempotent = """
        {"manifest_version":1,"name":"test.idem","version":"1.0.0","contract_version":1,"idempotent":true,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "inputs":{"name":{"type":"string","required":true}},
         "outputs":{"result":{"type":"string"}}}
        """;

    /// <summary>One installation with the two step types, a publisher and the engine.</summary>
    internal sealed class Harness : IDisposable
    {
        private int results;

        public Harness(RunEngineOptions? options = null)
        {
            Options = options ?? new RunEngineOptions { DefaultRetries = 0 };
            Db = new OrchestrationDatabase();
            Db.Execute($"""
                INSERT INTO step_types (id, environment_id, name, origin, created_at) VALUES ('st-work', 'env-test', 'test.work', 'custom', 0), ('st-idem', 'env-test', 'test.idem', 'custom', 0);
                INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, idempotent, created_by, created_at)
                  VALUES ('stv-work', 'st-work', '1.0.0', '{Work.Replace("'", "''", StringComparison.Ordinal)}', 'h', 'h', '1', 0, 't', 0),
                         ('stv-idem', 'st-idem', '1.0.0', '{Idempotent.Replace("'", "''", StringComparison.Ordinal)}', 'h', 'h', '1', 1, 't', 0);
                INSERT INTO environments (id, kind, name) VALUES ('env-prod', 'production', 'prod');
                INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder-prod', 'env-prod', 'prod', 0);
                INSERT INTO step_types (id, environment_id, name, origin, created_at) VALUES ('st-work-prod', 'env-prod', 'test.work', 'custom', 0);
                INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, idempotent, created_by, created_at)
                  VALUES ('stv-work-prod', 'st-work-prod', '1.0.0', '{Work.Replace("'", "''", StringComparison.Ordinal)}', 'h', 'h', '1', 0, 't', 0);
                """);
            Catalog = new InMemoryStepTypeCatalog([StepTypeManifest.Parse(Work), StepTypeManifest.Parse(Idempotent)]);
            Data = new RunDataRoot(Db.DataDirectory);
            var facts = new CatalogStepTypes(Db.Connection);
            Ledger = new AttemptLedger(Db.Connection, Db.Transitions, facts, Db.Clock, NullLogger<AttemptLedger>.Instance, Data, new StepRetries(Options), new State.FlowState(Db.Clock));
            Engine = new RunEngine(Db.Connection, Db.Transitions, facts, new CelExpressionEvaluator(), Data, Db.Clock, NullLogger<RunEngine>.Instance, Options, config: new FakeConfig(Config),
                calendars: new FakeCalendars(Calendars));
            Control = new RunControl(Db.Connection, Db.Transitions, Db.Clock, Data, Options);
            Queue = new RunQueueStore(Db.Connection, Db.Transitions, Db.Clock, Data);
        }

        public RunEngineOptions Options { get; }

        /// <summary>The configuration values of env-test the engine reads (RF-010), JSON by name.</summary>
        public Dictionary<string, string> Config { get; } = new(StringComparer.Ordinal);

        /// <summary>The calendars of env-test the expressions ask (RF-022), by name.</summary>
        public Dictionary<string, AutomatRpa.Abstractions.Environments.BusinessCalendar> Calendars { get; } = new(StringComparer.Ordinal);

        public OrchestrationDatabase Db { get; }

        public InMemoryStepTypeCatalog Catalog { get; }

        public RunDataRoot Data { get; }

        public AttemptLedger Ledger { get; }

        public RunEngine Engine { get; }

        public RunControl Control { get; }

        public RunQueueStore Queue { get; }

        /// <summary>Publishes a flow through the single validator and returns the version id.</summary>
        public (string FlowId, string VersionId) Publish(string yaml, string environment = "env-test")
        {
            var published = new FlowPublisher(Db.Connection, Catalog, Db.Clock).Publish(new FlowPublishRequest(
                environment, environment == "env-test" ? "folder-test" : "folder-prod", "test.flow.yaml", Encoding.UTF8.GetBytes(yaml.ReplaceLineEndings("\n")), FlowOrigin.Cli, "tester"));
            Assert.True(published.IsPublished, string.Join("; ", published.Diagnostics.Select(d => d.ToString())));
            return (published.FlowId!, published.VersionId!);
        }

        /// <summary>Publishes and starts a run.</summary>
        public string Start(string yaml, string parameters = "{}", string environment = "env-test")
        {
            var (flowId, versionId) = Publish(yaml, environment);
            var values = JsonNode.Parse(parameters)!.AsObject();
            var id = Queue.Enqueue(new RunRequest(environment, flowId, versionId, RunPriority.Normal, TriggerKind.Api, "tester", "sha256:00",
                [.. values.Select(p => new RunParameterValue(p.Key, p.Value is JsonArray ? "list<string>" : "string", p.Value!.ToJsonString()))]));
            while (Queue.StartNext(100) is not null)
            {
            }

            return id;
        }

        public string? RunState(string run) => Db.Scalar($"SELECT state FROM runs WHERE id = '{run}'") as string;

        public string? State(string run, string node, string path = "") =>
            Db.Scalar($"SELECT state FROM step_runs WHERE run_id = '{run}' AND node_id = '{node}' AND iteration_path = '{path}'") as string;

        public string? Category(string run) => Db.Scalar($"SELECT failure_category FROM runs WHERE id = '{run}'") as string;

        public RunStore Store(string run) => RunStore.Open(Data.RunDirectory((string)Db.Scalar($"SELECT store_path FROM runs WHERE id = '{run}'")!));

        public (string Status, string? Message, string Outputs) Result(string run)
        {
            using var store = Store(run);
            return store.Result()!.Value;
        }

        /// <summary>The ready step of <paramref name="node"/> (first iteration that matches when several).</summary>
        public static ReadyStep Ready(IReadOnlyList<ReadyStep> ready, string node) => ready.First(r => r.StepId == node);

        public DispatchedAttempt Dispatch(ReadyStep step)
        {
            var attempt = Ledger.Dispatch(step.StepRunId, "agent-test");
            Assert.True(Ledger.Started("agent-test", attempt.Key));
            return attempt;
        }

        public void Report(DispatchedAttempt attempt, AttemptOutcome outcome, string outputs = "{}", string? category = null, string message = "fake failure", string state = "") =>
            Assert.Equal(ResultStatus.Accepted, Ledger.Complete("agent-test",
                new AttemptResult($"result-{++results}", attempt.Key, outcome, category, Db.Clock.GetUtcNow(), outputs, message, StateJson: state)));

        /// <summary>Dispatches, starts and ends the attempt of a ready step.</summary>
        public void Finish(ReadyStep step, AttemptOutcome outcome = AttemptOutcome.Succeeded, string? outputs = null, string? category = null, string message = "fake failure") =>
            Report(Dispatch(step), outcome, outputs ?? $$"""{"result":"{{step.StepId}}","count":1}""", outcome == AttemptOutcome.Failed ? category ?? "permanent" : null, message);

        /// <summary>The step ids (with their iteration paths) whose step runs are in <paramref name="state"/>.</summary>
        public List<string> InState(string run, string state)
        {
            var found = new List<string>();
            using var command = Db.Connection.CreateCommand();
            command.CommandText = $"SELECT node_id, iteration_path FROM step_runs WHERE run_id = '{run}' AND state = '{state}' ORDER BY node_id, iteration_path;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                found.Add(reader.GetString(1).Length == 0 ? reader.GetString(0) : $"{reader.GetString(0)}[{reader.GetString(1)}]");
            }

            return found;
        }

        public void Dispose() => Db.Dispose();
    }

    private sealed class FakeConfig(Dictionary<string, string> values) : AutomatRpa.Abstractions.Environments.IConfigValues
    {
        public IReadOnlyDictionary<string, string> Values(string environmentId) =>
            environmentId == "env-test" ? values : new Dictionary<string, string>();
    }

    private sealed class FakeCalendars(Dictionary<string, AutomatRpa.Abstractions.Environments.BusinessCalendar> calendars)
        : AutomatRpa.Abstractions.Environments.IBusinessCalendars
    {
        public AutomatRpa.Abstractions.Environments.BusinessCalendar? Find(string environmentId, string name) =>
            environmentId == "env-test" && calendars.TryGetValue(name, out var found) ? found : null;

        public AutomatRpa.Abstractions.Environments.BusinessCalendar? ById(string calendarId) => calendars.Values.FirstOrDefault(c => c.Id == calendarId);
    }

    private static string Flow(string steps, string extra = "") => $"""
        schema: automatrpa/flow/v1
        id: block_flow
        params:
          kind: {"{"} type: string, default: "a" {"}"}
        {extra}
        steps:
        {steps}
        """;

    // ----- CA-002.1: each construct, with its order and final states -----

    [Fact]
    public void CA_002_1_choose_takes_the_first_true_branch_and_skips_the_others()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: pick
                choose:
                  - when: ${{ params.kind == "b" }}
                    steps:
                      - id: on_b
                        uses: test.work@1.0.0
                        with: { name: b }
                    outputs: { picked: '${{ steps.on_b.outputs.result }}' }
                  - when: ${{ params.kind == "a" }}
                    steps:
                      - id: on_a
                        uses: test.work@1.0.0
                        with: { name: a }
                    outputs: { picked: '${{ steps.on_a.outputs.result }}' }
                  - otherwise:
                      steps:
                        - id: on_other
                          uses: test.work@1.0.0
                          with: { name: other }
                      outputs: { picked: none }
              - id: after
                uses: test.work@1.0.0
                with: { name: '${{ steps.pick.outputs.picked }}' }
            """));

        var ready = h.Engine.Advance(run);
        Assert.Equal(["on_a"], ready.Select(r => r.StepId));
        Assert.Equal(["on_b", "on_other"], h.InState(run, "skipped"));
        Assert.Equal("running", h.State(run, "pick"));

        h.Finish(ready[0]);
        var after = Assert.Single(h.Engine.Advance(run));
        Assert.Equal("""{"name":"on_a","note":""}""", after.InputsJson);
        h.Finish(after);
        Assert.Empty(h.Engine.Advance(run));

        Assert.Equal(("succeeded", "succeeded"), (h.RunState(run), h.State(run, "pick")));
    }

    [Fact]
    public void RF_022_expressions_ask_the_calendars_of_the_runs_environment()
    {
        using var h = new Harness();
        // The run starts on Thursday 2026-11-05 (UTC), a holiday of this calendar; the next business day is Monday.
        h.Calendars["b3"] = new("cal-1", "env-test", "b3", AutomatRpa.Abstractions.Environments.BusinessCalendar.Weekdays,
            new HashSet<DateOnly> { new(2026, 11, 5), new(2026, 11, 6) });
        var run = h.Start(Flow("""
              - id: pick
                choose:
                  - when: ${{ calendar.is_business_day("b3", run.started_at) }}
                    steps:
                      - { id: business, uses: test.work@1.0.0, with: { name: business } }
                  - otherwise:
                      steps:
                        - id: holiday
                          uses: test.work@1.0.0
                          with: { name: '${{ string(calendar.next_business_day("b3", run.started_at)) }}' }
            """));

        var ready = Assert.Single(h.Engine.Advance(run));
        Assert.Equal(("holiday", """{"name":"2026-11-09T00:00:00Z","note":""}"""), (ready.StepId, ready.InputsJson));
        Assert.Equal(["business"], h.InState(run, "skipped"));
    }

    [Fact]
    public void RF_022_a_calendar_the_environment_does_not_have_fails_the_run_at_run_time()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: pick
                choose:
                  - when: ${{ calendar.is_business_day("missing", run.started_at) }}
                    steps:
                      - { id: business, uses: test.work@1.0.0, with: { name: business } }
            """));

        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal(("failed", "permanent"), (h.RunState(run), h.Category(run)));
    }

    [Fact]
    public void CA_002_3_a_join_after_a_condition_completes_with_the_branch_not_taken_skipped()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: both
                parallel:
                  branches:
                    - steps:
                        - id: check
                          choose:
                            - when: ${{ params.kind == "z" }}
                              steps:
                                - id: never
                                  uses: test.work@1.0.0
                                  with: { name: never }
                    - steps:
                        - id: other_branch
                          uses: test.work@1.0.0
                          with: { name: other }
              - id: joined
                uses: test.work@1.0.0
                with: { name: joined }
            """));

        var ready = h.Engine.Advance(run);
        Assert.Equal(["other_branch"], ready.Select(r => r.StepId));
        Assert.Equal(("succeeded", "skipped"), (h.State(run, "check"), h.State(run, "never")));

        h.Finish(ready[0]);
        var joined = Assert.Single(h.Engine.Advance(run));
        Assert.Equal("joined", joined.StepId);
        Assert.Equal("succeeded", h.State(run, "both"));
        h.Finish(joined);
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal("succeeded", h.RunState(run));
    }

    [Fact]
    public void CA_002_1_parallel_branches_run_together_and_join_at_the_end_of_the_block()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: fan
                parallel:
                  branches:
                    - steps:
                        - id: left
                          uses: test.work@1.0.0
                          with: { name: left }
                        - id: left_two
                          uses: test.work@1.0.0
                          with: { name: '${{ steps.left.outputs.result }}' }
                    - steps:
                        - id: right
                          uses: test.work@1.0.0
                          with: { name: right }
                  outputs:
                    both: ${{ steps.left_two.outputs.result + "+" + steps.right.outputs.result }}
              - id: after
                uses: test.work@1.0.0
                with: { name: '${{ steps.fan.outputs.both + "/" + steps.right.outputs.result }}' }
            """));

        var ready = h.Engine.Advance(run);
        Assert.Equal(["left", "right"], ready.Select(r => r.StepId));
        h.Finish(Harness.Ready(ready, "right"));
        Assert.All(h.Engine.Advance(run), r => Assert.Equal("left", r.StepId));
        h.Finish(Harness.Ready(ready, "left"));
        h.Finish(Assert.Single(h.Engine.Advance(run)), outputs: """{"result":"L2","count":2}""");

        var after = Assert.Single(h.Engine.Advance(run));
        Assert.Equal("L2+right/right", (string?)JsonNode.Parse(after.InputsJson)!["name"]);
        h.Finish(after);
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal("succeeded", h.RunState(run));
    }

    [Fact]
    public void CA_002_5_a_failed_branch_cancels_its_running_and_waiting_siblings()
    {
        using var h = new Harness(new RunEngineOptions { DefaultRetries = 0 });
        var run = h.Start(Flow("""
              - id: fan
                parallel:
                  branches:
                    - steps:
                        - id: fails
                          uses: test.work@1.0.0
                          with: { name: x }
                    - steps:
                        - id: slow
                          uses: test.work@1.0.0
                          with: { name: y }
                    - steps:
                        - id: retrying
                          uses: test.work@1.0.0
                          with: { name: z }
                          retry: { max: 3, initial: 1h, on: [transient] }
                    - steps:
                        - id: first
                          uses: test.work@1.0.0
                          with: { name: w }
                        - id: never_started
                          uses: test.work@1.0.0
                          with: { name: v }
            """));

        var ready = h.Engine.Advance(run);
        var slow = h.Dispatch(Harness.Ready(ready, "slow"));
        h.Finish(Harness.Ready(ready, "retrying"), AttemptOutcome.Failed, category: "transient");
        h.Finish(Harness.Ready(ready, "first"));
        Assert.Equal("waiting_retry", h.State(run, "retrying"));

        h.Finish(Harness.Ready(ready, "fails"), AttemptOutcome.Failed, category: "permanent");
        Assert.Empty(h.Engine.Advance(run));

        // DEC-58: the running sibling is asked to stop; the one waiting for a retry and the one not started are cancelled.
        var cancel = Assert.Single(h.Engine.Cancellations(run));
        Assert.Equal((slow.StepRunId, "sibling_failed"), (cancel.StepRunId, cancel.Reason));
        Assert.Equal(("cancelled", "cancelled"), (h.State(run, "retrying"), h.State(run, "never_started")));
        Assert.Equal("running", h.RunState(run));

        h.Report(slow, AttemptOutcome.Cancelled);
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal(("failed", "permanent", "failed"), (h.RunState(run), h.Category(run), h.State(run, "fan")));
        Assert.Equal("""{"code":"step_failed","step":"fails"}""", h.Result(run).Message);
    }

    [Fact]
    public void RF_002_a_parallel_block_that_waits_lets_the_other_branches_finish_before_failing()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: fan
                parallel:
                  on_failure: wait
                  branches:
                    - steps:
                        - id: fails
                          uses: test.work@1.0.0
                          with: { name: x }
                    - steps:
                        - id: goes_on
                          uses: test.work@1.0.0
                          with: { name: y }
                        - id: goes_on_two
                          uses: test.work@1.0.0
                          with: { name: z }
            """));

        var ready = h.Engine.Advance(run);
        h.Finish(Harness.Ready(ready, "fails"), AttemptOutcome.Failed);
        h.Finish(Harness.Ready(ready, "goes_on"));
        var next = Assert.Single(h.Engine.Advance(run));
        Assert.Equal("goes_on_two", next.StepId);
        Assert.Empty(h.Engine.Cancellations(run));

        h.Finish(next);
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal(("failed", "succeeded"), (h.RunState(run), h.State(run, "goes_on_two")));
    }

    [Fact]
    public void CA_002_1_a_serial_loop_runs_one_iteration_after_the_other_and_its_outputs_are_a_list()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: each
                foreach:
                  items: ${{ params.names }}
                  as: name
                  steps:
                    - id: per_item
                      uses: test.work@1.0.0
                      with: { name: '${{ name + "#" + string(iteration.index) }}' }
                  outputs:
                    got: ${{ steps.per_item.outputs.result }}
              - id: after
                uses: test.work@1.0.0
                with: { name: '${{ steps.each.outputs.map(i, i.got).join(",") }}' }
            """, "  names: { type: list<string>, default: [] }"), """{"names":["x","y","z"]}""");

        for (var i = 0; i < 3; i++)
        {
            var step = Assert.Single(h.Engine.Advance(run));
            Assert.Equal($$"""{"name":"{{"xyz"[i]}}#{{i}}","note":""}""", step.InputsJson);
            h.Finish(step, outputs: $$"""{"result":"r{{i}}","count":{{i}}}""");
        }

        var after = Assert.Single(h.Engine.Advance(run));
        Assert.Equal("""{"name":"r0,r1,r2","note":""}""", after.InputsJson);
        Assert.Equal(["per_item[0]", "per_item[1]", "per_item[2]"], h.InState(run, "succeeded").Where(s => s.StartsWith("per_item", StringComparison.Ordinal)));
    }

    [Fact]
    public void CA_010_4_each_iteration_of_a_parallel_loop_has_its_own_outputs()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: each
                foreach:
                  items: ${{ params.names }}
                  as: name
                  mode: parallel
                  max_parallel: 2
                  steps:
                    - id: fetch
                      uses: test.work@1.0.0
                      with: { name: '${{ name }}' }
                    - id: use
                      uses: test.work@1.0.0
                      with: { name: '${{ steps.fetch.outputs.result + "@" + name }}' }
                  outputs:
                    got: ${{ steps.use.outputs.result }}
            """, "  names: { type: list<string>, default: [] }") + "\noutputs:\n  all: ${{ steps.each.outputs.map(i, i.got).join(\",\") }}\n", """{"names":["a","b","c"]}""");

        // At most two iterations at once.
        var first = h.Engine.Advance(run);
        Assert.Equal(["0", "1"], first.Select(r => (string)h.Db.Scalar($"SELECT iteration_path FROM step_runs WHERE id = '{r.StepRunId}'")!));
        var slow = h.Dispatch(first[0]);
        h.Finish(first[1], outputs: """{"result":"B","count":1}""");
        var second = h.Engine.Advance(run);
        Assert.Equal(["""{"name":"B@b","note":""}"""], second.Select(r => r.InputsJson));
        h.Finish(second[0], outputs: """{"result":"B@b","count":1}""");
        h.Report(slow, AttemptOutcome.Succeeded, """{"result":"A","count":1}""");
        foreach (var step in h.Engine.Advance(run))
        {
            h.Finish(step, outputs: $$"""{"result":"{{JsonNode.Parse(step.InputsJson)!["name"]}}","count":1}""");
        }

        foreach (var step in h.Engine.Advance(run))
        {
            h.Finish(step, outputs: $$"""{"result":"{{JsonNode.Parse(step.InputsJson)!["name"]}}","count":1}""");
        }

        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal("succeeded", h.RunState(run));
        Assert.Equal("""{"all":"A@a,B@b,c@c"}""", h.Result(run).Outputs);
    }

    [Fact]
    public void CA_002_4_a_loop_over_its_limit_fails_naming_the_limit_and_the_iteration()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: each
                foreach:
                  items: ${{ params.names }}
                  as: name
                  max_iterations: 2
                  steps:
                    - id: per_item
                      uses: test.work@1.0.0
                      with: { name: '${{ name }}' }
            """, "  names: { type: list<string>, default: [] }"), """{"names":["x","y","z"]}""");

        Assert.Empty(h.Engine.Advance(run));

        Assert.Equal(("failed", "permanent"), (h.RunState(run), h.Category(run)));
        Assert.Equal("""{"code":"loop_limit","step":"each","limit":2,"iteration":3}""", h.Result(run).Message);
        Assert.Equal(0L, h.Db.Scalar($"SELECT count(*) FROM step_runs WHERE run_id = '{run}' AND node_id = 'per_item'"));
    }

    [Fact]
    public void RF_002_a_loop_without_a_limit_gets_the_installation_default()
    {
        using var h = new Harness(new RunEngineOptions { DefaultRetries = 0, DefaultMaxIterations = 1 });
        var run = h.Start(Flow("""
              - id: each
                foreach:
                  items: ${{ params.names }}
                  as: name
                  steps:
                    - id: per_item
                      uses: test.work@1.0.0
                      with: { name: '${{ name }}' }
            """, "  names: { type: list<string>, default: [] }"), """{"names":["x","y"]}""");

        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal("""{"code":"loop_limit","step":"each","limit":1,"iteration":2}""", h.Result(run).Message);
    }

    [Theory]
    [InlineData("succeeded", "succeeded", null)]
    [InlineData("failed", "failed", "permanent")]
    public void CA_002_1_a_stop_ends_the_run_at_once_with_its_status_and_message(string status, string runState, string? category)
    {
        using var h = new Harness();
        var run = h.Start(Flow($$$"""
              - id: halt
                stop: { status: {{{status}}}, message: "Nothing to do for ${{ params.kind }}" }
              - id: never
                uses: test.work@1.0.0
                with: { name: never }
            """));

        Assert.Empty(h.Engine.Advance(run));

        Assert.Equal((runState, category), (h.RunState(run), h.Category(run)));
        Assert.Null(h.State(run, "never"));
        Assert.Equal($$"""{"code":"stopped","step":"halt","message":"Nothing to do for a"}""", h.Result(run).Message);
    }

    [Fact]
    public void RF_002_a_stop_in_a_parallel_branch_cancels_the_other_branches_and_ends_the_run()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: fan
                parallel:
                  branches:
                    - steps:
                        - id: work
                          uses: test.work@1.0.0
                          with: { name: x }
                    - steps:
                        - id: gate
                          uses: test.work@1.0.0
                          with: { name: y }
                        - id: halt
                          stop: { status: succeeded, message: done }
            """));

        var ready = h.Engine.Advance(run);
        var work = h.Dispatch(Harness.Ready(ready, "work"));
        h.Finish(Harness.Ready(ready, "gate"));
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal(work.StepRunId, Assert.Single(h.Engine.Cancellations(run)).StepRunId);

        h.Report(work, AttemptOutcome.Cancelled);
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal("succeeded", h.RunState(run));
    }

    // ----- RF-003: retries, capture, final action -----

    [Fact]
    public void CA_003_1_a_transient_failure_is_repeated_the_configured_times_at_the_configured_intervals()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: flaky
                uses: test.work@1.0.0
                with: { name: x }
                retry: { max: 2, backoff: exponential, initial: 10s, max_interval: 15s, on: [transient] }
            """));
        var intervals = new List<TimeSpan>();

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var step = Assert.Single(h.Engine.Advance(run));
            h.Finish(step, AttemptOutcome.Failed, category: "transient");
            if (attempt == 3)
            {
                break;
            }

            Assert.Equal("waiting_retry", h.State(run, "flaky"));
            var due = DateTimeOffset.FromUnixTimeMilliseconds((long)h.Db.Scalar($"SELECT next_attempt_at FROM step_runs WHERE id = '{step.StepRunId}'")!);
            intervals.Add(due - h.Db.Clock.Now);
            h.Db.Clock.Now = due.AddMilliseconds(-1);
            Assert.Empty(h.Engine.Advance(run));
            h.Db.Clock.Now = due;
        }

        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15)], intervals);
        Assert.Equal(("failed", "transient"), (h.RunState(run), h.Category(run)));
        Assert.Equal(3L, h.Db.Scalar($"SELECT count(*) FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{run}'"));
        Assert.Equal(2L, h.Db.Scalar($"SELECT count(*) FROM state_transitions WHERE run_id = '{run}' AND cause = 'retry_scheduled'"));
    }

    [Fact]
    public void RF_003_a_step_without_retry_gets_the_installation_default_for_transient_failures()
    {
        using var h = new Harness(new RunEngineOptions { DefaultRetries = 1, DefaultRetryInitial = TimeSpan.FromSeconds(3) });
        var run = h.Start(Flow("""
              - id: flaky
                uses: test.work@1.0.0
                with: { name: x }
            """));

        h.Finish(Assert.Single(h.Engine.Advance(run)), AttemptOutcome.Failed, category: "transient");
        Assert.Equal("waiting_retry", h.State(run, "flaky"));
        h.Db.Clock.Now += TimeSpan.FromSeconds(3);
        h.Finish(Assert.Single(h.Engine.Advance(run)));
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal("succeeded", h.RunState(run));
    }

    [Theory]
    [InlineData("", "failed")]
    [InlineData("\n    retry: { max: 1, initial: 1s, on: [permanent] }", "waiting_retry")]
    public void CA_003_2_a_permanent_failure_is_not_repeated_unless_configured(string retry, string state)
    {
        using var h = new Harness(new RunEngineOptions { DefaultRetries = 3 });
        var run = h.Start(Flow($$"""
              - id: strict
                uses: test.work@1.0.0
                with: { name: x }{{retry}}
            """));

        h.Finish(Assert.Single(h.Engine.Advance(run)), AttemptOutcome.Failed, category: "permanent");

        Assert.Equal(state, h.State(run, "strict"));
    }

    [Fact]
    public void CA_009_3_an_interrupted_idempotent_step_is_repeated_within_its_retry_limit_and_another_fails()
    {
        using var h = new Harness(new RunEngineOptions { DefaultRetries = 1 });
        // The block waits, so the failure of the step that is not idempotent does not cancel its sibling.
        var run = h.Start(Flow("""
              - id: fan
                parallel:
                  on_failure: wait
                  branches:
                    - steps:
                        - id: safe
                          uses: test.idem@1.0.0
                          with: { name: x }
                    - steps:
                        - id: unsafe
                          uses: test.work@1.0.0
                          with: { name: y }
            """));
        var ready = h.Engine.Advance(run);
        var safe = h.Dispatch(Harness.Ready(ready, "safe"));
        var unsafeAttempt = h.Dispatch(Harness.Ready(ready, "unsafe"));

        h.Ledger.Interrupt("agent-test", safe.Key);
        h.Ledger.Interrupt("agent-test", unsafeAttempt.Key);

        Assert.Equal(("waiting_retry", "failed"), (h.State(run, "safe"), h.State(run, "unsafe")));
        var again = Assert.Single(h.Engine.Advance(run), r => r.StepId == "safe");
        h.Ledger.Interrupt("agent-test", h.Dispatch(again).Key);
        Assert.Equal("failed", h.State(run, "safe"));
    }

    [Theory]
    [InlineData("failed", "failed")]
    [InlineData("recovered", "succeeded")]
    public void CA_003_4_catch_steps_receive_the_error_and_the_block_ends_in_the_declared_state(string outcome, string runState)
    {
        using var h = new Harness();
        var run = h.Start(Flow($$$"""
              - id: guarded
                try:
                  steps:
                    - id: risky
                      uses: test.work@1.0.0
                      with: { name: x }
                  catch:
                    - id: handler
                      uses: test.work@1.0.0
                      with: { name: '${{ error.step + "|" + error.category + "|" + error.message }}' }
                  outcome: {{{outcome}}}
            """));

        h.Finish(Assert.Single(h.Engine.Advance(run)), AttemptOutcome.Failed, category: "permanent", message: "the ERP said no");
        var handler = Assert.Single(h.Engine.Advance(run));
        Assert.Equal("""{"name":"risky|permanent|the ERP said no","note":""}""", handler.InputsJson);
        h.Finish(handler);
        Assert.Empty(h.Engine.Advance(run));

        Assert.Equal((runState, outcome == "recovered" ? "succeeded" : "failed"), (h.RunState(run), h.State(run, "guarded")));
    }

    [Fact]
    public void RF_003_a_step_that_fails_before_dispatch_inside_a_try_goes_to_its_catch()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: guarded
                try:
                  steps:
                    - id: needs_secret
                      uses: test.work@1.0.0
                      with: { name: x }
                  catch:
                    - id: handler
                      uses: test.work@1.0.0
                      with: { name: '${{ error.message }}' }
                  outcome: recovered
            """));
        var step = Assert.Single(h.Engine.Advance(run));

        Assert.True(h.Engine.FailBeforeDispatch(run, step.StepRunId, "permanent", "secret_not_authorized", new Dictionary<string, string> { ["credential"] = "auth" }));

        var handler = Assert.Single(h.Engine.Advance(run));
        Assert.Equal("""{"name":"secret_not_authorized","note":""}""", handler.InputsJson);
    }

    [Theory]
    [InlineData("failure", "fail")]
    [InlineData("failure", "stop")]
    [InlineData("always", "succeed")]
    public void CA_003_5_the_final_action_runs_on_failure_and_on_an_explicit_stop_with_failure(string on, string ending)
    {
        using var h = new Harness();
        var main = ending == "stop" ? """
              - id: halt
                stop: { status: failed, message: "gave up" }
            """ : """
              - id: main_step
                uses: test.work@1.0.0
                with: { name: x }
            """;
        var run = h.Start(Flow(main) + $$$"""

            finally:
              on: {{{on}}}
              steps:
                - id: notify
                  uses: test.work@1.0.0
                  with: { name: '${{ run.status }}' }
            """);

        var ready = h.Engine.Advance(run);
        if (ending != "stop")
        {
            h.Finish(Assert.Single(ready), ending == "fail" ? AttemptOutcome.Failed : AttemptOutcome.Succeeded);
            ready = h.Engine.Advance(run);
        }

        var notify = Assert.Single(ready);
        Assert.Equal(ending == "succeed" ? """{"name":"succeeded","note":""}""" : """{"name":"failed","note":""}""", notify.InputsJson);
        Assert.Equal("running", h.RunState(run));
        h.Finish(notify);
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal(ending == "succeed" ? "succeeded" : "failed", h.RunState(run));
        Assert.Equal("succeeded", h.State(run, RunEngine.FinallyNode));
    }

    [Fact]
    public void RF_003_a_final_action_on_failure_does_not_run_after_a_success()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: main_step
                uses: test.work@1.0.0
                with: { name: x }
            """) + """

            finally:
              on: failure
              steps:
                - id: notify
                  uses: test.work@1.0.0
                  with: { name: n }
            """);

        h.Finish(Assert.Single(h.Engine.Advance(run)));
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal("succeeded", h.RunState(run));
        Assert.Null(h.State(run, RunEngine.FinallyNode));
    }

    // ----- Time limits and cancellation -----

    [Fact]
    public void RF_003_a_run_over_its_time_limit_cancels_its_steps_and_fails_as_timeout()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: long_step
                uses: test.work@1.0.0
                with: { name: x }
            """, "run: { timeout: 1m }"));
        var attempt = h.Dispatch(Assert.Single(h.Engine.Advance(run)));

        h.Db.Clock.Now += TimeSpan.FromMinutes(1);
        Assert.Empty(h.Engine.Advance(run));
        var cancel = Assert.Single(h.Engine.Cancellations(run));
        Assert.Equal("run_timeout", cancel.Reason);

        h.Report(attempt, AttemptOutcome.Cancelled);
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal(("failed", "timeout"), (h.RunState(run), h.Category(run)));
        Assert.Equal("""{"code":"run_timeout"}""", h.Result(run).Message);
    }

    [Fact]
    public void RF_008_a_running_run_cancelled_by_a_person_stops_its_steps_and_ends_cancelled()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: fan
                parallel:
                  branches:
                    - steps:
                        - id: one
                          uses: test.work@1.0.0
                          with: { name: x }
                    - steps:
                        - id: two
                          uses: test.work@1.0.0
                          with: { name: y }
            """));
        var ready = h.Engine.Advance(run);
        var one = h.Dispatch(Harness.Ready(ready, "one"));

        Assert.True(h.Control.RequestCancel(run, "tester"));
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal(one.StepRunId, Assert.Single(h.Engine.Cancellations(run)).StepRunId);
        Assert.Equal("cancelled", h.State(run, "two"));

        h.Report(one, AttemptOutcome.Cancelled);
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal("cancelled", h.RunState(run));
        Assert.False(h.Control.RequestCancel(run, "tester"));
    }

    // ----- RF-009: manual resume -----

    [Fact]
    public void CA_009_6_a_manual_resume_continues_from_the_failed_step_reusing_the_outputs_of_the_others()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: first
                uses: test.work@1.0.0
                with: { name: x }
              - id: second
                uses: test.work@1.0.0
                with: { name: '${{ steps.first.outputs.result }}' }
              - id: third
                uses: test.work@1.0.0
                with: { name: '${{ steps.second.outputs.result }}' }
            """));
        h.Finish(Assert.Single(h.Engine.Advance(run)), outputs: """{"result":"F","count":1}""");
        h.Finish(Assert.Single(h.Engine.Advance(run)), AttemptOutcome.Failed, category: "permanent");
        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal("failed", h.RunState(run));

        Assert.Equal(ResumeOutcome.Resumed, h.Control.Resume(run, "operator"));

        var second = Assert.Single(h.Engine.Advance(run));
        Assert.Equal(("second", """{"name":"F","note":""}"""), (second.StepId, second.InputsJson));
        h.Finish(second, outputs: """{"result":"S","count":2}""");
        var third = Assert.Single(h.Engine.Advance(run));
        Assert.Equal("""{"name":"S","note":""}""", third.InputsJson);
        h.Finish(third);
        Assert.Empty(h.Engine.Advance(run));

        Assert.Equal("succeeded", h.RunState(run));
        Assert.Equal(1L, h.Db.Scalar($"SELECT count(*) FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{run}' AND s.node_id = 'first'"));
        Assert.Equal((1L, 1L), (h.Db.Scalar($"SELECT resume_count FROM runs WHERE id = '{run}'"), h.Db.Scalar($"SELECT count(*) FROM run_resumes WHERE run_id = '{run}'")));
        Assert.Equal(ResumeOutcome.NotResumable, h.Control.Resume(run, "operator"));
    }

    [Fact]
    public void CA_009_6_a_run_whose_data_was_erased_cannot_be_resumed()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: only
                uses: test.work@1.0.0
                with: { name: x }
            """));
        h.Finish(Assert.Single(h.Engine.Advance(run)), AttemptOutcome.Failed);
        Assert.Empty(h.Engine.Advance(run));
        h.Db.Execute($"UPDATE runs SET data_purged_at = 1 WHERE id = '{run}'");

        Assert.Equal(ResumeOutcome.DataPurged, h.Control.Resume(run, "operator"));
        Assert.Equal(ResumeOutcome.NotFound, h.Control.Resume("no-such-run", "operator"));
    }

    // ----- Whole-run retry and subflows -----

    [Fact]
    public void RF_003_a_failed_run_is_retried_as_a_new_run_after_its_delay_up_to_its_maximum()
    {
        using var h = new Harness();
        var run = h.Start(Flow("""
              - id: only
                uses: test.work@1.0.0
                with: { name: x }
            """, "run: { on_failure: { retry_run: { max: 1, delay: 30m } } }"), """{"kind":"b"}""");
        h.Finish(Assert.Single(h.Engine.Advance(run)), AttemptOutcome.Failed);
        Assert.Empty(h.Engine.Advance(run));

        Assert.Empty(h.Control.QueueRunRetries());
        h.Db.Clock.Now += TimeSpan.FromMinutes(30);
        var retry = Assert.Single(h.Control.QueueRunRetries());
        Assert.Empty(h.Control.QueueRunRetries());

        Assert.Equal(("queued", "retry_run", run, 1L), (h.RunState(retry), h.Db.Scalar($"SELECT trigger_kind FROM runs WHERE id = '{retry}'"),
            h.Db.Scalar($"SELECT retry_of_run_id FROM runs WHERE id = '{retry}'"), h.Db.Scalar($"SELECT retry_number FROM runs WHERE id = '{retry}'")));
        using (var store = h.Store(retry))
        {
            Assert.Equal("\"b\"", store.Parameters()["kind"].ValueJson);
        }

        while (h.Queue.StartNext(100) is not null)
        {
        }

        h.Finish(Assert.Single(h.Engine.Advance(retry)), AttemptOutcome.Failed);
        Assert.Empty(h.Engine.Advance(retry));
        h.Db.Clock.Now += TimeSpan.FromHours(1);
        Assert.Empty(h.Control.QueueRunRetries());
    }

    [Fact]
    public void RF_002_a_subflow_runs_the_published_version_as_a_step_and_returns_its_outputs()
    {
        using var h = new Harness();
        h.Publish("""
            schema: automatrpa/flow/v1
            id: child_flow
            params:
              who: { type: string, required: true }
            steps:
              - id: inner
                uses: test.work@1.0.0
                with: { name: '${{ "child of " + params.who }}' }
            outputs:
              said: ${{ steps.inner.outputs.result }}
            """);
        var run = h.Start(Flow("""
              - id: call
                flow: child_flow@1
                with: { who: '${{ params.kind }}' }
              - id: after
                uses: test.work@1.0.0
                with: { name: '${{ string(steps.call.outputs.said) }}' }
            """));

        Assert.Empty(h.Engine.Advance(run));
        var child = (string)h.Db.Scalar($"SELECT child_run_id FROM step_runs WHERE run_id = '{run}' AND node_id = 'call'")!;
        Assert.Equal(("running", "subflow"), (h.RunState(child), h.Db.Scalar($"SELECT trigger_kind FROM runs WHERE id = '{child}'")));
        var inner = Assert.Single(h.Engine.Advance(child));
        Assert.Equal("""{"name":"child of a","note":""}""", inner.InputsJson);
        h.Finish(inner, outputs: """{"result":"hello","count":1}""");
        Assert.Empty(h.Engine.Advance(child));
        Assert.Equal("succeeded", h.RunState(child));

        var after = Assert.Single(h.Engine.Advance(run));
        Assert.Equal("""{"name":"hello","note":""}""", after.InputsJson);
    }

    [Fact]
    public void RF_002_a_subflow_deeper_than_the_limit_fails()
    {
        using var h = new Harness(new RunEngineOptions { DefaultRetries = 0, MaxSubflowDepth = 0 });
        h.Publish("""
            schema: automatrpa/flow/v1
            id: child_flow
            steps:
              - id: inner
                uses: test.work@1.0.0
                with: { name: x }
            """);
        var run = h.Start(Flow("""
              - id: call
                flow: child_flow@1
            """));

        Assert.Empty(h.Engine.Advance(run));
        Assert.Equal("failed", h.RunState(run));
        Assert.Equal("""{"code":"subflow_depth","step":"call","limit":0}""", h.Result(run).Message);
    }

    // ----- CA-002.2: determinism -----

    [Fact]
    public void CA_002_2_two_runs_with_the_same_inputs_and_step_results_take_the_same_path()
    {
        using var h = new Harness();
        const string Steps = """
              - id: pick
                choose:
                  - when: ${{ params.kind == "a" }}
                    steps:
                      - id: each
                        foreach:
                          items: ${{ ["x", "y"] }}
                          as: item
                          steps:
                            - id: per_item
                              uses: test.work@1.0.0
                              with: { name: '${{ item }}' }
                  - otherwise:
                      - id: other
                        uses: test.work@1.0.0
                        with: { name: o }
            """;
        var paths = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var run = h.Start(Flow(Steps));
            var order = new List<string>();
            while (h.Engine.Advance(run) is { Count: > 0 } ready)
            {
                foreach (var step in ready)
                {
                    order.Add(step.StepId + step.InputsJson);
                    h.Finish(step);
                }
            }

            paths.Add(string.Join(" > ", order) + " | " + string.Join(",", h.InState(run, "skipped")) + " | " + h.RunState(run));
        }

        Assert.Equal(paths[0], paths[1]);
        Assert.Contains("per_item{\"name\":\"y\",\"note\":\"\"}", paths[0], StringComparison.Ordinal);
    }
}
