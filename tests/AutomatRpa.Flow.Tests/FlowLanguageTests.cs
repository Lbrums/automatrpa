using System.Text;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Diagnostics;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Tests;

/// <summary>The semantic phase over the whole flow language of M4 (RF-001, RF-002, RF-003, ADR-005): the blocks,
/// what each expression sees (ADR-005, "Contexto disponível"), block outputs, the loop, the capture, subflows, the
/// final action, the flow state and the step retry.</summary>
public class FlowLanguageTests
{
    private const string Head = "schema: automatrpa/flow/v1\nid: sample\n";

    private static FlowValidationResult Validate(string text, IFlowCatalog? flows = null) =>
        new FlowValidator(SemanticTests.Catalog, new CelExpressionChecker(), flows: flows ?? SemanticTests.Flows)
            .Validate("sample.flow.yaml", Encoding.UTF8.GetBytes(Head + text));

    private static void Valid(string text, IFlowCatalog? flows = null)
    {
        var result = Validate(text, flows);
        Assert.True(result.IsValid, string.Join(", ", result.Diagnostics.Select(d => $"{d.Code} {d.Path} {string.Join(";", d.Arguments.Select(a => $"{a.Key}={a.Value}"))}")));
    }

    private static FlowDiagnostic Single(string text, IFlowCatalog? flows = null) => Assert.Single(Validate(text, flows).Diagnostics);

    private static IEnumerable<(string Code, string Path)> Codes(string text) => Validate(text).Diagnostics.Select(d => (d.Code, d.Path));

    [Fact]
    public void ADR_005_the_example_flow_validates_with_the_test_catalog()
    {
        // The example of ADR-005, section "Exemplo", with its one business-calendar condition replaced: the
        // calendars of RF-022 arrive in M5, and calendar.is_business_day is not in the expression library yet.
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Corpus", "valid", "reconcile_orders.flow.yaml"));
        const string Calendar = "${{ calendar.is_business_day(\"br-national\", params.reference_date) }}";
        Assert.Contains(Calendar, text, StringComparison.Ordinal);
        var adapted = text.Replace(Calendar, "${{ params.reference_date.getDayOfWeek() != 0 }}", StringComparison.Ordinal);

        var result = new FlowValidator(SemanticTests.Catalog).Validate("reconcile_orders.flow.yaml", Encoding.UTF8.GetBytes(adapted));

        Assert.True(result.IsValid, string.Join(", ", result.Diagnostics.Select(d => $"{d.Code} {d.Path}")));
    }

    [Fact]
    public void CA_002_6_a_cycle_outside_a_loop_cannot_be_written_or_is_rejected()
    {
        // The flow is a tree with no jumps: a node can only use what completed before it. A reference forward,
        // to the node itself, or from inside a block to the block, would close a cycle, and is not visible.
        var forward = Single("""
            steps:
              - { id: first, uses: http.request@1.0.0, with: { url: "${{ string(steps.second.outputs.status) }}" } }
              - { id: second, uses: http.request@1.0.0, with: { url: x } }
            """);
        var itself = Single("""
            steps:
              - { id: self, uses: http.request@1.0.0, with: { url: "${{ string(steps.self.outputs.status) }}" } }
            """);
        var block = Single("""
            steps:
              - id: outer
                choose:
                  - when: ${{ steps.outer.status == "succeeded" }}
                    steps:
                      - { id: inner, uses: http.request@1.0.0, with: { url: x } }
            """);
        var loop = Single("""
            params:
              xs: { type: list<string> }
            steps:
              - id: each
                foreach:
                  items: ${{ params.xs }}
                  as: x
                  steps:
                    - { id: body, uses: http.request@1.0.0, with: { url: "${{ string(size(steps.each.outputs)) }}" } }
                  outputs:
                    n: ${{ x }}
            """);

        var all = new[] { forward, itself, block, loop };
        Assert.All(all, d => Assert.Equal(DiagnosticCodes.ExpressionStepNotVisible, d.Code));
        Assert.Equal("second self outer each", string.Join(" ", all.Select(d => d.Arguments["step"])));
    }

    [Fact]
    public void RF_002_steps_inside_a_choose_are_seen_outside_only_through_its_outputs()
    {
        const string Block = """
            steps:
              - id: route
                choose:
                  - when: ${{ true }}
                    steps:
                      - { id: inner, uses: http.request@1.0.0, with: { url: x } }
                    outputs:
                      code: ${{ steps.inner.outputs.status }}
                  - otherwise:
                      steps:
                        - { id: other, uses: http.request@1.0.0, with: { url: y } }
                      outputs:
                        code: ${{ steps.other.outputs.status }}
            """;

        Valid(Block + "\noutputs:\n  code: ${{ steps.route.outputs.code + 1 }}\n  status: ${{ steps.route.status }}\n");
        var d = Single(Block + "\noutputs:\n  code: ${{ steps.inner.outputs.status }}\n");
        Assert.Equal((DiagnosticCodes.ExpressionStepNotVisible, "inner"), (d.Code, d.Arguments["step"]));

        // The block output keeps the type of the branch values.
        var typed = Single(Block + "\n  - { id: t, uses: helpdesk.create_ticket@1.3.0, credentials: { auth: a }, with: { title: \"${{ steps.route.outputs.code }}\" } }\n");
        Assert.Equal((DiagnosticCodes.FlowTypeMismatch, "int"), (typed.Code, typed.Arguments["actual"]));
    }

    [Fact]
    public void RF_002_each_branch_provides_the_same_outputs_with_the_same_types()
    {
        var names = Single("""
            steps:
              - id: c
                choose:
                  - when: ${{ true }}
                    steps:
                      - { id: a, uses: http.request@1.0.0, with: { url: x } }
                    outputs: { code: "${{ steps.a.outputs.status }}" }
                  - when: ${{ false }}
                    steps:
                      - { id: b, uses: http.request@1.0.0, with: { url: x } }
                  - otherwise:
                      - { id: s, stop: { status: failed, message: no } }
            """);
        Assert.Equal((DiagnosticCodes.FlowBranchOutputsMismatch, "steps[0].choose[1]", "code", ""),
            (names.Code, names.Path, names.Arguments["expected"], names.Arguments["actual"]));

        var types = Single("""
            steps:
              - id: c
                choose:
                  - when: ${{ true }}
                    steps:
                      - { id: a, uses: http.request@1.0.0, with: { url: x } }
                    outputs: { code: "${{ steps.a.outputs.status }}" }
                  - otherwise:
                      steps:
                        - { id: b, uses: http.request@1.0.0, with: { url: x } }
                      outputs: { code: fixed }
            """);
        Assert.Equal((DiagnosticCodes.FlowOutputTypeConflict, "steps[0].choose[1].otherwise.outputs.code", "code", "int, string"),
            (types.Code, types.Path, types.Arguments["output"], types.Arguments["types"]));
    }

    [Fact]
    public void RF_002_a_branch_that_ends_in_a_stop_provides_no_outputs()
    {
        Valid("""
            steps:
              - id: c
                choose:
                  - when: ${{ true }}
                    steps:
                      - { id: a, uses: http.request@1.0.0, with: { url: x } }
                    outputs: { code: "${{ steps.a.outputs.status }}" }
                  - otherwise:
                      - { id: s, stop: { status: succeeded, message: "nothing to do on ${{ run.flow_id }}" } }
            outputs:
              code: ${{ steps.c.outputs.code }}
            """);
    }

    [Fact]
    public void RF_002_a_choose_with_outputs_needs_an_otherwise()
    {
        var d = Single("""
            steps:
              - id: c
                choose:
                  - when: ${{ true }}
                    steps:
                      - { id: a, uses: http.request@1.0.0, with: { url: x } }
                    outputs: { code: "${{ steps.a.outputs.status }}" }
            """);

        Assert.Equal((DiagnosticCodes.FlowOutputsWithoutOtherwise, "steps[0]", "c"), (d.Code, d.Path, d.Arguments["block"]));
    }

    [Theory]
    [InlineData("${{ 1 }}", DiagnosticCodes.FlowTypeMismatch)]
    [InlineData("${{ 'yes' }}", DiagnosticCodes.FlowTypeMismatch)]
    [InlineData("true", DiagnosticCodes.FlowExpressionRequired)]
    [InlineData("on ${{ true }}", DiagnosticCodes.FlowExpressionRequired)]
    [InlineData("${{ params.ghost }}", DiagnosticCodes.ExpressionUndefined)]
    [InlineData("${{ true", DiagnosticCodes.ExpressionUnclosed)]
    public void RF_002_a_condition_is_a_whole_boolean_expression(string when, string code)
    {
        var d = Single($"steps:\n  - id: c\n    choose:\n      - when: \"{when}\"\n        steps:\n          - {{ id: a, uses: http.request@1.0.0, with: {{ url: x }} }}\n");

        Assert.Equal((code, "steps[0].choose[0].when"), (d.Code, d.Path));
    }

    [Fact]
    public void RF_002_a_condition_on_a_value_known_at_run_time_is_accepted()
    {
        Valid("steps:\n  - id: c\n    choose:\n      - when: ${{ config.enabled }}\n        steps:\n          - { id: a, uses: http.request@1.0.0, with: { url: x } }\n");
    }

    [Fact]
    public void RF_002_otherwise_is_the_last_branch()
    {
        var d = Single("""
            steps:
              - id: c
                choose:
                  - when: ${{ true }}
                    steps: [{ id: a, uses: http.request@1.0.0, with: { url: x } }]
                  - otherwise: [{ id: b, uses: http.request@1.0.0, with: { url: x } }]
                  - otherwise: [{ id: e, uses: http.request@1.0.0, with: { url: x } }]
            """);

        Assert.Equal((DiagnosticCodes.FlowOtherwiseNotLast, "steps[0].choose[1].otherwise"), (d.Code, d.Path));
    }

    [Fact]
    public void RF_002_parallel_branches_do_not_see_each_other_and_the_join_sees_them_all()
    {
        const string Branches = """
            steps:
              - id: gather
                parallel:
                  branches:
                    - steps:
                        - { id: left, uses: http.request@1.0.0, with: { url: x } }
                    - steps:
                        - { id: right, uses: http.request@1.0.0, with: { url: "URL" } }
                  outputs:
                    total: ${{ steps.left.outputs.status + steps.right.outputs.status }}
            """;

        Valid(Branches.Replace("URL", "y", StringComparison.Ordinal) +
            "\noutputs:\n  total: ${{ steps.gather.outputs.total }}\n  left: ${{ steps.left.outputs.status }}\n  status: ${{ steps.gather.status }}\n");
        var d = Single(Branches.Replace("URL", "${{ string(steps.left.outputs.status) }}", StringComparison.Ordinal));
        Assert.Equal((DiagnosticCodes.ExpressionStepNotVisible, "left", "steps[0].parallel.branches[1].steps[0].with.url"),
            (d.Code, d.Arguments["step"], d.Path));
    }

    [Fact]
    public void RF_002_a_loop_sees_its_item_and_index_and_gives_a_list_of_outputs()
    {
        Valid("""
            params:
              codes: { type: list<string>, required: true }
            steps:
              - id: each
                foreach:
                  items: ${{ params.codes.filter(c, c != "") }}
                  as: code
                  mode: parallel
                  max_parallel: 2
                  steps:
                    - { id: get, uses: http.request@1.0.0, with: { url: "https://x.example/${{ code.upperAscii() }}/${{ iteration.index }}" } }
                  outputs:
                    status: ${{ steps.get.outputs.status }}
                    index: ${{ iteration.index }}
            outputs:
              statuses: ${{ steps.each.outputs.map(o, o.status) }}
              count: ${{ size(steps.each.outputs) }}
              state: ${{ steps.each.status }}
            """);
    }

    [Fact]
    public void RF_002_the_loop_variable_has_the_item_type_of_the_list()
    {
        var d = Single("""
            params:
              counts: { type: list<int> }
            steps:
              - id: each
                foreach:
                  items: ${{ params.counts }}
                  as: n
                  steps:
                    - { id: t, uses: helpdesk.create_ticket@1.3.0, credentials: { auth: a }, with: { title: "${{ n }}", priority: "${{ n }}" } }
            """);

        Assert.Equal((DiagnosticCodes.FlowTypeMismatch, "steps[0].foreach.steps[0].with.title", "int"), (d.Code, d.Path, d.Arguments["actual"]));
    }

    [Fact]
    public void RF_002_steps_inside_a_loop_are_not_visible_after_it()
    {
        var d = Single("""
            params:
              xs: { type: list<string> }
            steps:
              - id: each
                foreach:
                  items: ${{ params.xs }}
                  as: x
                  steps:
                    - { id: body, uses: http.request@1.0.0, with: { url: "${{ x }}" } }
            outputs:
              last: ${{ steps.body.outputs.status }}
            """);

        Assert.Equal((DiagnosticCodes.ExpressionStepNotVisible, "body"), (d.Code, d.Arguments["step"]));
        Assert.Contains((DiagnosticCodes.ExpressionUndefined, "outputs.index"), Codes("""
            params:
              xs: { type: list<string> }
            steps:
              - id: each
                foreach: { items: "${{ params.xs }}", as: x, steps: [{ id: body, uses: http.request@1.0.0, with: { url: "${{ x }}" } }] }
            outputs:
              index: ${{ iteration.index }}
            """));
    }

    [Theory]
    [InlineData("${{ 1 }}", DiagnosticCodes.FlowTypeMismatch)]
    [InlineData("${{ params.xs }} and more", DiagnosticCodes.FlowExpressionRequired)]
    [InlineData("[a, b]", DiagnosticCodes.FlowExpressionRequired)]
    public void RF_002_the_items_of_a_loop_are_a_whole_list_expression(string items, string code)
    {
        var d = Single($"params:\n  xs: {{ type: list<string> }}\nsteps:\n  - id: l\n    foreach:\n      items: \"{items}\"\n      as: x\n      steps:\n        - {{ id: a, uses: http.request@1.0.0, with: {{ url: x }} }}\n");

        Assert.Equal((code, "steps[0].foreach.items"), (d.Code, d.Path));
    }

    [Theory]
    [InlineData("in")]
    [InlineData("loop")]
    [InlineData("params")]
    [InlineData("iteration")]
    [InlineData("error")]
    [InlineData("config")]
    public void ADR_005_the_loop_variable_cannot_take_a_reserved_name(string name)
    {
        var d = Single($"params:\n  xs: {{ type: list<string> }}\nsteps:\n  - id: l\n    foreach:\n      items: ${{{{ params.xs }}}}\n      as: {name}\n      steps:\n        - {{ id: a, uses: http.request@1.0.0, with: {{ url: x }} }}\n");

        Assert.Equal((DiagnosticCodes.FlowReservedName, "steps[0].foreach.as", name), (d.Code, d.Path, d.Arguments["name"]));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("      mode: serial\n", true)]
    [InlineData("      mode: parallel\n", false)]
    public void RF_002_max_parallel_needs_a_parallel_loop(string mode, bool refused)
    {
        var result = Validate($"params:\n  xs: {{ type: list<string> }}\nsteps:\n  - id: l\n    foreach:\n      items: ${{{{ params.xs }}}}\n      as: x\n{mode}      max_parallel: 3\n      steps:\n        - {{ id: a, uses: http.request@1.0.0, with: {{ url: x }} }}\n");

        (string, string)[] expected = refused ? [(DiagnosticCodes.FlowMaxParallelSerial, "steps[0].foreach.max_parallel")] : [];
        Assert.Equal(expected, result.Diagnostics.Select(d => (d.Code, d.Path)));
    }

    [Fact]
    public void RF_003_catch_sees_the_error_but_not_the_protected_steps()
    {
        Valid("""
            steps:
              - id: guarded
                try:
                  steps:
                    - { id: risky, uses: http.request@1.0.0, with: { url: x } }
                  catch:
                    - { id: alert, uses: email.send@1.0.0, credentials: { smtp: s }, with: { to: a@example.com, subject: "${{ error.step + ': ' + error.category }}", body: "${{ error.message }}" } }
            """);

        var d = Single("""
            steps:
              - id: guarded
                try:
                  steps:
                    - { id: risky, uses: http.request@1.0.0, with: { url: x } }
                  catch:
                    - { id: alert, uses: email.send@1.0.0, credentials: { smtp: s }, with: { to: a@example.com, subject: "${{ string(steps.risky.outputs.status) }}" } }
            """);
        Assert.Equal((DiagnosticCodes.ExpressionStepNotVisible, "risky"), (d.Code, d.Arguments["step"]));
    }

    [Fact]
    public void RF_003_error_is_visible_only_inside_catch()
    {
        var result = Validate("""
            steps:
              - id: guarded
                try:
                  steps:
                    - { id: risky, uses: http.request@1.0.0, with: { url: x } }
                  catch:
                    - { id: alert, uses: http.request@1.0.0, with: { url: x } }
            outputs:
              e: ${{ error.message }}
            """);

        Assert.Equal(new[] { (DiagnosticCodes.ExpressionUndefined, "outputs.e") }, result.Diagnostics.Select(d => (d.Code, d.Path)));
    }

    [Fact]
    public void RF_003_a_recovered_try_provides_its_outputs_from_the_catch_too()
    {
        const string Try = """
            steps:
              - id: fetch
                try:
                  steps:
                    - { id: primary, uses: http.request@1.0.0, with: { url: x } }
                  outputs:
                    code: ${{ steps.primary.outputs.status }}
                  catch: CATCH
                  outcome: OUTCOME
            outputs:
              code: ${{ steps.fetch.outputs.code }}
            """;
        static string With(string handler, string outcome) =>
            Try.Replace("CATCH", handler, StringComparison.Ordinal).Replace("OUTCOME", outcome, StringComparison.Ordinal);

        Valid(With("{ steps: [{ id: fallback, uses: http.request@1.0.0, with: { url: y } }], outputs: { code: \"${{ steps.fallback.outputs.status }}\" } }", "recovered"));
        Valid(With("[{ id: alert, uses: http.request@1.0.0, with: { url: y } }]", "failed"));
        Valid(With("[{ id: give_up, stop: { status: failed, message: \"${{ error.message }}\" } }]", "recovered"));

        var bare = Single(With("[{ id: alert, uses: http.request@1.0.0, with: { url: y } }]", "recovered"));
        Assert.Equal((DiagnosticCodes.FlowBranchOutputsMismatch, "steps[0].try.catch", "code", ""),
            (bare.Code, bare.Path, bare.Arguments["expected"], bare.Arguments["actual"]));
        var other = Single(With("{ steps: [{ id: fallback, uses: http.request@1.0.0, with: { url: y } }], outputs: { result: x } }", "recovered"));
        Assert.Equal((DiagnosticCodes.FlowBranchOutputsMismatch, "steps[0].try.catch.outputs", "result"), (other.Code, other.Path, other.Arguments["actual"]));
        var type = Single(With("{ steps: [{ id: fallback, uses: http.request@1.0.0, with: { url: y } }], outputs: { code: none } }", "recovered"));
        Assert.Equal((DiagnosticCodes.FlowOutputTypeConflict, "steps[0].try.catch.outputs.code"), (type.Code, type.Path));
    }

    [Fact]
    public void RF_002_a_stop_message_is_checked_as_text()
    {
        Valid("steps:\n  - { id: s, stop: { status: succeeded, message: \"done for ${{ run.id }}\" } }\n");
        var d = Single("steps:\n  - { id: s, stop: { status: failed, message: \"${{ params.ghost }}\" } }\n");
        Assert.Equal((DiagnosticCodes.ExpressionUndefined, "steps[0].stop.message"), (d.Code, d.Path));
        var list = Single("params:\n  xs: { type: list<int> }\nsteps:\n  - { id: s, stop: { status: failed, message: \"${{ params.xs }}\" } }\n");
        Assert.Equal(DiagnosticCodes.FlowTypeMismatch, list.Code);
    }

    [Fact]
    public void RF_003_the_final_action_sees_the_run_status_parameters_and_state_but_no_step()
    {
        const string Flow = """
            params:
              owner: { type: string, required: true }
            state:
              variables:
                last: { type: int, default: 0 }
            steps:
              - { id: main, uses: http.request@1.0.0, with: { url: x } }
            finally:
              on: always
              steps:
                - { id: first, uses: http.request@1.0.0, with: { url: "${{ params.owner + run.status + string(state.last) + config.base }}" } }
                - { id: second, uses: http.request@1.0.0, with: { url: "${{ string(steps.first.outputs.status) }}" } }
            """;

        Valid(Flow);
        var d = Single(Flow.Replace("steps.first.outputs.status", "steps.main.outputs.status", StringComparison.Ordinal));
        Assert.Equal((DiagnosticCodes.ExpressionStepNotVisible, "main", "finally.steps[1].with.url"), (d.Code, d.Arguments["step"], d.Path));
        Assert.Equal(DiagnosticCodes.ExpressionUndefined, Single("steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: \"${{ run.status }}\" } }\n").Code);
    }

    [Fact]
    public void CA_001_2_ids_are_unique_across_the_blocks_and_the_final_action()
    {
        var result = Validate("""
            steps:
              - id: c
                choose:
                  - when: ${{ true }}
                    steps: [{ id: a, uses: http.request@1.0.0, with: { url: x } }]
                  - otherwise: [{ id: a, uses: http.request@1.0.0, with: { url: x } }]
            finally:
              on: failure
              steps:
                - { id: c, uses: http.request@1.0.0, with: { url: x } }
            """);

        Assert.Equal(new[] { (DiagnosticCodes.FlowDuplicateId, "a"), (DiagnosticCodes.FlowDuplicateId, "c") }, result.Diagnostics.Select(d => (d.Code, d.Arguments["id"])));
    }

    [Fact]
    public void ADR_005_object_values_named_like_nodes_are_data_not_nodes()
    {
        Valid("steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: x, body: { id: a, uses: x.y@1.0.0, flow: f@1 } } }\n");
    }

    [Fact]
    public void RF_028_state_variables_are_typed_from_their_declaration()
    {
        const string State = "state:\n  variables:\n    last_id: { type: int, default: 0 }\n";

        Valid(State + "steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: \"x?since=${{ state.last_id + 1 }}\" } }\n");
        Assert.Equal((DiagnosticCodes.FlowTypeMismatch, "int"),
            (Single(State + "steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: \"${{ state.last_id }}\" } }\n").Code,
             Single(State + "steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: \"${{ state.last_id }}\" } }\n").Arguments["actual"]));
        Assert.Equal(DiagnosticCodes.ExpressionUndefined,
            Single(State + "steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: \"${{ state.other }}\" } }\n").Code);
        var d = Single("state:\n  variables:\n    n: { type: int, default: many }\nsteps:\n  - { id: a, uses: http.request@1.0.0, with: { url: x } }\n");
        Assert.Equal((DiagnosticCodes.FlowTypeMismatch, "state.variables.n.default"), (d.Code, d.Path));
    }

    [Fact]
    public void RF_028_global_variables_are_read_as_state_and_cannot_take_the_name_of_a_flow_variable()
    {
        Valid("state:\n  globals:\n    counter: { type: int }\nsteps:\n  - { id: a, uses: http.request@1.0.0, with: { url: \"${{ string(state.counter) }}\" } }\n");
        var taken = Single("state:\n  variables:\n    counter: { type: int }\n  globals:\n    counter: { type: int }\nsteps:\n  - { id: a, uses: http.request@1.0.0, with: { url: x } }\n");
        Assert.Equal((DiagnosticCodes.FlowStateNameTaken, "state.globals.counter"), (taken.Code, taken.Path));
    }

    [Fact]
    public void RF_002_a_subflow_is_checked_against_the_published_flow()
    {
        Valid("""
            steps:
              - id: notify
                flow: notify_owner@3
                with: { owner: ana, message: "run ${{ run.id }}", priority: 2 }
                timeout: 10m
            outputs:
              delivered: ${{ steps.notify.outputs.delivered }}
              status: ${{ steps.notify.status }}
            """);

        Assert.Equal((DiagnosticCodes.FlowUnknownFlow, "steps[0].flow", "ghost"),
            Diagnostic(Single("steps:\n  - { id: s, flow: ghost@1 }\n"), "flow"));
        Assert.Equal((DiagnosticCodes.FlowUnknownFlowVersion, "steps[0].flow", "3"),
            Diagnostic(Single("steps:\n  - { id: s, flow: notify_owner@2, with: { owner: x } }\n"), "published"));
        Assert.Equal((DiagnosticCodes.FlowMissingParam, "steps[0]", "owner"),
            Diagnostic(Single("steps:\n  - { id: s, flow: notify_owner@3 }\n"), "param"));
        Assert.Equal((DiagnosticCodes.FlowUnknownParam, "steps[0].with.color", "color"),
            Diagnostic(Single("steps:\n  - { id: s, flow: notify_owner@3, with: { owner: x, color: red } }\n"), "param"));
        Assert.Equal((DiagnosticCodes.FlowTypeMismatch, "steps[0].with.priority", "int"),
            Diagnostic(Single("steps:\n  - { id: s, flow: notify_owner@3, with: { owner: x, priority: high } }\n"), "expected"));
        Assert.Equal((DiagnosticCodes.ExpressionUndefined, "outputs.x", "steps.s.outputs.ghost"),
            Diagnostic(Single("steps:\n  - { id: s, flow: notify_owner@3, with: { owner: x } }\noutputs:\n  x: ${{ steps.s.outputs.ghost }}\n"), "name"));
    }

    [Fact]
    public void RF_002_an_unpublished_subflow_is_reported_once()
    {
        Assert.Equal(DiagnosticCodes.FlowUnknownFlow,
            Single("steps:\n  - { id: s, flow: ghost@1 }\noutputs:\n  x: ${{ steps.s.outputs.anything }}\n").Code);
    }

    [Fact]
    public void CA_001_3_without_a_flow_catalog_a_subflow_call_checks_only_its_expressions()
    {
        var local = new FlowValidator(SemanticTests.Catalog);
        var text = Head + "steps:\n  - { id: s, flow: anything@7, with: { who: \"${{ run.id }}\" } }\noutputs:\n  x: ${{ steps.s.outputs.whatever.deep }}\n";

        Assert.True(local.Validate("f.flow.yaml", Encoding.UTF8.GetBytes(text)).IsValid);
        var d = Assert.Single(local.Validate("f.flow.yaml", Encoding.UTF8.GetBytes(text.Replace("run.id", "params.ghost", StringComparison.Ordinal))).Diagnostics);
        Assert.Equal((DiagnosticCodes.ExpressionUndefined, "steps[0].with.who"), (d.Code, d.Path));
    }

    [Theory]
    [InlineData("initial: 10s, max_interval: 2m", false)]
    [InlineData("initial: 1m, max_interval: 60s", false)]
    [InlineData("initial: 2m, max_interval: 10s", true)]
    [InlineData("initial: 1s, max_interval: 999ms", true)]
    [InlineData("max_interval: 1ms", false)]
    public void RF_003_the_longest_retry_interval_is_not_shorter_than_the_first(string intervals, bool refused)
    {
        var result = Validate($"steps:\n  - {{ id: a, uses: http.request@1.0.0, with: {{ url: x }}, retry: {{ max: 3, backoff: exponential, {intervals}, on: [transient] }} }}\n");

        (string, string)[] expected = refused ? [(DiagnosticCodes.FlowRetryInterval, "steps[0].retry.max_interval")] : [];
        Assert.Equal(expected, result.Diagnostics.Select(d => (d.Code, d.Path)));
    }

    [Fact]
    public void ADR_005_a_dynamic_type_is_not_a_type_a_flow_declares()
    {
        Assert.Equal("dyn", FlowType.Dynamic.ToString());
        Assert.True(FlowType.Dynamic.IsDynamic);
        Assert.Null(FlowType.Parse("dyn"));
        var check = new CelExpressionChecker().Check("config.base + '/x'", new Dictionary<string, FlowType>(StringComparer.Ordinal) { ["config"] = FlowType.Dynamic });
        Assert.Empty(check.Issues);
        var value = new CelExpressionEvaluator().Evaluate("config.base + '/x'",
            new Dictionary<string, TypedValue>(StringComparer.Ordinal) { ["config"] = new(FlowType.Dynamic, System.Text.Json.Nodes.JsonNode.Parse("""{"base":"https://erp.example"}""")) });
        Assert.Equal("\"https://erp.example/x\"", value.Value!.ToJsonString());
    }

    [Fact]
    public void ADR_005_an_expression_the_library_cannot_check_is_refused_without_failing_the_validation()
    {
        // Cel.NET throws on the result of an undeclared function passed to an operator.
        var d = Single("steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: x } }\noutputs:\n  x: ${{ ghost.f(run.started_at) && true }}\n");

        Assert.Equal((DiagnosticCodes.ExpressionInvalid, "outputs.x"), (d.Code, d.Path));
        Assert.Equal(("expression.undefined", "ghost.f"),
            (Single("steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: x } }\noutputs:\n  x: ${{ ghost.f(1) }}\n").Code,
             Single("steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: x } }\noutputs:\n  x: ${{ ghost.f(1) }}\n").Arguments["name"]));
    }

    [Fact]
    public void ADR_005_the_tree_walk_visits_every_node_of_the_blocks_and_the_final_action()
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Corpus", "valid", "reconcile_orders.flow.yaml"));
        var document = (System.Text.Json.Nodes.JsonObject)new FlowStructureValidator().Validate("f.flow.yaml", Encoding.UTF8.GetBytes(text)).Document!;

        Assert.Equal("fetch_orders business_day reconcile skip_day notify_divergences open_ticket alert_team",
            string.Join(" ", FlowTree.Nodes(document).Select(n => (string)n["id"]!)));
        Assert.Equal("uses choose uses stop foreach uses uses", string.Join(" ", FlowTree.Nodes(document).Select(FlowTree.Kind)));
        Assert.Equal(["/choose/0/steps", "/choose/1/otherwise"], FlowTree.Sequences(document["steps"]![1]!.AsObject()).Select(s => s.Pointer));
    }

    private static (string Code, string Path, string Argument) Diagnostic(FlowDiagnostic d, string argument) => (d.Code, d.Path, d.Arguments[argument]);
}
