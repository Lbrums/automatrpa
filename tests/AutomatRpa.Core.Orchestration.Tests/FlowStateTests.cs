using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Core.Orchestration.State;
using AutomatRpa.Flow.Types;
using Harness = AutomatRpa.Core.Orchestration.Tests.BlockEngineTests.Harness;

namespace AutomatRpa.Core.Orchestration.Tests;

/// <summary>Persistent state between runs (RF-028, DEC-121): flows read it as <c>state</c> and steps write it with
/// their result, applied by the attempt ledger in the transaction that accepts the result.</summary>
public sealed class FlowStateTests
{
    private static string Flow(string state, string with = "{ name: '${{ string(state.last_id) }}' }") => $$"""
        schema: automatrpa/flow/v1
        id: stateful
        {{state}}
        steps:
          - id: work
            uses: test.work@1.0.0
            with: {{with}}
        """;

    private const string Declared = """
        state:
          variables:
            last_id: { type: int, default: 0 }
        """;

    /// <summary>Runs the flow once; the step answers with <paramref name="state"/> as its state writes.</summary>
    private static (string Run, string Input) RunOnce(Harness h, string yaml, string state, string environment = "env-test")
    {
        var run = h.Start(yaml, environment: environment);
        var step = Harness.Ready(h.Engine.Advance(run), "work");
        var input = (string)JsonNode.Parse(step.InputsJson)!["name"]!;
        h.Report(h.Dispatch(step), AttemptOutcome.Succeeded, """{"result":"r","count":1}""", state: state);
        h.Engine.Advance(run);
        return (run, input);
    }

    private static string? Value(Harness h, string environment, string name) =>
        h.Db.Scalar($"SELECT value FROM state_variables WHERE environment_id = '{environment}' AND name = '{name}'") as string;

    private static string? Cause(Harness h, string run) => h.Db.Scalar($"""
        SELECT t.cause FROM state_transitions t JOIN step_runs s ON s.id = t.entity_id
        WHERE s.run_id = '{run}' AND t.entity_kind = 'step_run' AND t.to_state = 'failed'
        """) as string;

    [Fact]
    public void CA_028_1_a_flow_without_a_state_declaration_cannot_write_state()
    {
        using var h = new Harness();
        var (run, _) = RunOnce(h, Flow(string.Empty, "{ name: x }"), """{"last_id":{"value":5}}""");

        Assert.Equal("failed", h.RunState(run));
        Assert.Equal("state_not_declared", Cause(h, run));
        Assert.Null(h.Db.Scalar("SELECT count(*) FROM state_variables WHERE name = 'last_id' AND value <> 'null'") is long n && n > 0 ? n : null);
    }

    [Fact]
    public void CA_028_2_a_value_written_by_a_run_is_read_by_the_next_run_of_the_same_flow_and_environment()
    {
        using var h = new Harness();
        var (first, input) = RunOnce(h, Flow(Declared), """{"last_id":{"value":41}}""");
        Assert.Equal(("succeeded", "0"), (h.RunState(first), input));

        var (second, read) = RunOnce(h, Flow(Declared), """{"last_id":{"value":42,"expected":41}}""");

        Assert.Equal(("succeeded", "41"), (h.RunState(second), read));
        Assert.Equal("42", Value(h, "env-test", "last_id"));
    }

    [Fact]
    public void CA_028_3_a_conditional_write_with_a_stale_expected_value_fails_without_changing_the_value()
    {
        using var h = new Harness();
        RunOnce(h, Flow(Declared), """{"last_id":{"value":7}}""");

        // Two writes at once: the first one wins and the second, still expecting 0, fails and writes nothing.
        var (run, _) = RunOnce(h, Flow(Declared), """{"last_id":{"value":8,"expected":0}}""");

        Assert.Equal("failed", h.RunState(run));
        Assert.Equal("state_conflict", Cause(h, run));
        Assert.Equal("7", Value(h, "env-test", "last_id"));
        var attempt = (string)h.Db.Scalar($"SELECT a.id FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{run}'")!;
        using var store = h.Store(run);
        Assert.Equal("""{"variable":"last_id"}""", store.Error(attempt)!.DetailsJson);
    }

    [Fact]
    public void RF_028_the_writes_of_a_result_are_all_or_none_and_must_fit_the_declared_type()
    {
        using var h = new Harness();
        var yaml = Flow("""
            state:
              variables:
                last_id: { type: int, default: 0 }
                note: { type: string }
            """);
        var (run, _) = RunOnce(h, yaml, """{"note":{"value":"kept?"},"last_id":{"value":"not an int"}}""");

        Assert.Equal("state_wrong_type", Cause(h, run));
        Assert.Null(Value(h, "env-test", "note"));
    }

    [Fact]
    public void RF_028_a_value_larger_than_the_limit_is_refused()
    {
        using var h = new Harness();
        var big = new string('x', FlowState.MaxValueBytes);
        var (run, _) = RunOnce(h, Flow("""
            state:
              variables:
                note: { type: string }
            """, "{ name: x }"), """{"note":{"value":""" + "\"" + big + "\"}}");

        Assert.Equal("state_too_large", Cause(h, run));
    }

    [Fact]
    public void CA_028_4_a_flow_outside_the_writers_of_a_global_variable_cannot_write_it()
    {
        using var h = new Harness();
        var yaml = Flow("""
            state:
              globals:
                counter: { type: int }
            """, "{ name: '${{ string(state.counter) }}' }");
        var (flowId, _) = h.Publish(yaml);
        var (otherFlow, _) = h.Publish("schema: automatrpa/flow/v1\nid: other\nsteps:\n  - { id: work, uses: test.work@1.0.0, with: { name: x } }\n");
        using (var tx = h.Db.Connection.BeginTransaction())
        {
            Assert.NotNull(new FlowState(h.Db.Clock).DeclareGlobal(tx, "env-test", "counter", FlowType.IntType, JsonValue.Create(1), [otherFlow], "admin"));
            tx.Commit();
        }

        var (refused, read) = RunOnce(h, yaml, """{"counter":{"value":2}}""");
        Assert.Equal(("failed", "state_not_writer", "1"), (h.RunState(refused), Cause(h, refused), read));
        Assert.Equal("1", Value(h, "env-test", "counter"));

        using (var tx = h.Db.Connection.BeginTransaction())
        {
            var global = FlowState.List(tx, "env-test").Single(v => v.Name == "counter");
            new FlowState(h.Db.Clock).Correct(tx, global, JsonValue.Create(1), [flowId], "admin");
            tx.Commit();
        }

        var (allowed, _) = RunOnce(h, yaml, """{"counter":{"value":2,"expected":1}}""");
        Assert.Equal("succeeded", h.RunState(allowed));
        Assert.Equal("2", Value(h, "env-test", "counter"));
    }

    [Fact]
    public void CA_028_5_values_written_in_development_are_not_seen_in_production()
    {
        using var h = new Harness();
        RunOnce(h, Flow(Declared), """{"last_id":{"value":99}}""", "env-test");

        var (run, read) = RunOnce(h, Flow(Declared), """{"last_id":{"value":1}}""", "env-prod");

        Assert.Equal(("succeeded", "0"), (h.RunState(run), read));
        Assert.Equal(("99", "1"), (Value(h, "env-test", "last_id"), Value(h, "env-prod", "last_id")));
    }

    [Fact]
    public void RF_028_a_failed_step_writes_no_state()
    {
        using var h = new Harness();
        var run = h.Start(Flow(Declared));
        var step = Harness.Ready(h.Engine.Advance(run), "work");
        h.Report(h.Dispatch(step), AttemptOutcome.Failed, category: "permanent", state: """{"last_id":{"value":5}}""");

        Assert.Null(Value(h, "env-test", "last_id"));
    }
}
