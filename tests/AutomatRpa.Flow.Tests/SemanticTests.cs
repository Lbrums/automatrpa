using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Diagnostics;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Tests;

/// <summary>The semantic phase (ADR-005): identifiers, step types, inputs, credentials, literals and expressions,
/// over the step types of Catalog/ (CA-001.2).</summary>
public class SemanticTests
{
    internal static readonly IStepTypeCatalog Catalog = new InMemoryStepTypeCatalog(
        Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Catalog"), "*.json").Select(f => StepTypeManifest.Parse(File.ReadAllText(f))));

    /// <summary>The published flows of the tests: <c>notify_owner@3</c>, the subflow of the corpus.</summary>
    internal static readonly IFlowCatalog Flows = new InMemoryFlowCatalog(
    [
        new FlowSignature("notify_owner", 3,
            new Dictionary<string, FlowParameter>(StringComparer.Ordinal)
            {
                ["owner"] = new(FlowType.StringType, Required: true),
                ["message"] = new(FlowType.StringType, Required: false),
                ["priority"] = new(FlowType.IntType, Required: false),
            },
            ["delivered"]),
    ]);

    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Corpus");

    private static readonly JsonObject Expected =
        (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "expected-full.json")))!["files"]!;

    private const string Head = "schema: automatrpa/flow/v1\nid: sample\n";

    public static TheoryData<string> Files() => [.. Expected.Select(e => e.Key)];

    private static FlowValidationResult Validate(string text) =>
        new FlowValidator(Catalog, Flows).Validate("sample.flow.yaml", Encoding.UTF8.GetBytes(text));

    private static FlowDiagnostic Single(string text) => Assert.Single(Validate(text).Diagnostics);

    private static string Step(string with, string uses = "helpdesk.create_ticket@1.3.0", string extra = "    credentials: { auth: helpdesk-api }\n") =>
        $"  - id: t\n    uses: {uses}\n{extra}    with:\n{with}";

    [Theory]
    [MemberData(nameof(Files))]
    public void CA_001_2_each_semantic_error_gives_file_line_column_path_and_reason(string file)
    {
        var result = new FlowValidator(Catalog, Flows).Validate(Path.GetFileName(file), File.ReadAllBytes(Path.Combine(Root, file)));

        var expected = Expected[file]!.AsArray().Select(d => (
            (string)d!["code"]!, (int)d["line"]!, (int)d["column"]!, (string)d["path"]!,
            string.Join(";", d["arguments"]!.AsObject().OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={(string)a.Value!}")))).ToList();
        var actual = result.Diagnostics.Select(d => (
            d.Code, d.Line, d.Column, d.Path,
            string.Join(";", d.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={a.Value}")))).ToList();
        Assert.Equal(expected, actual);
        Assert.Equal(result.IsValid, result.Document is not null);
    }

    [Fact]
    public void CA_001_2_the_full_expectations_cover_every_corpus_file()
    {
        var files = Directory.GetFiles(Root, "*.flow.yaml", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Root, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
        Assert.Equal(files, Expected.Select(e => e.Key).Order(StringComparer.Ordinal));
        // Since M4 every valid flow of the corpus is accepted, except the business calendars, which arrive in M5 (RF-022).
        Assert.All(
            Expected.Where(e => e.Key.StartsWith("valid/", StringComparison.Ordinal) &&
                e.Key is not "valid/calendar_and_time.flow.yaml" and not "valid/reconcile_orders.flow.yaml"),
            e => Assert.Empty(e.Value!.AsArray()));
        Assert.DoesNotContain(Expected, e => e.Value!.AsArray().Any(d => (string)d!["code"]! == DiagnosticCodes.FlowNotAvailable));
    }

    [Fact]
    public void ADR_005_a_valid_flow_has_its_normalized_text_and_content_hash()
    {
        var result = new FlowValidator(Catalog).Validate("x.flow.yaml", File.ReadAllBytes(Path.Combine(Root, "valid", "sequence_with_expressions.flow.yaml")));

        Assert.True(result.IsValid);
        Assert.Equal(FlowValidator.Hash(result.NormalizedText!), result.ContentHash);
        Assert.Matches("^sha256:[0-9a-f]{64}$", result.ContentHash!);
        Assert.Equal("sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", FlowValidator.Hash(string.Empty));
    }

    [Fact]
    public void ADR_005_a_plain_decimal_keeps_its_exact_text()
    {
        var result = Validate(Head + "params:\n  limit: { type: decimal, default: 1000.10 }\nsteps:\n" + Step("      title: x\n      amount: 0.1\n"));

        Assert.True(result.IsValid, string.Join(", ", result.Diagnostics.Select(d => d.Code)));
    }

    [Theory]
    [InlineData("      title: x\n      amount: 1e3\n", "decimal")]
    [InlineData("      title: x\n      amount: \"1,5\"\n", "decimal")]
    [InlineData("      title: x\n      priority: \"3\"\n", "int")]
    [InlineData("      title: [x]\n", "string")]
    [InlineData("      title: ${{ 1.5 }}\n", "string")]
    [InlineData("      title: x\n      amount: ${{ 2 }}\n", "decimal")]
    public void CA_001_2_a_value_of_the_wrong_type_is_refused(string with, string expected)
    {
        var d = Single(Head + "steps:\n" + Step(with));

        Assert.Equal((DiagnosticCodes.FlowTypeMismatch, expected), (d.Code, d.Arguments["expected"]));
    }

    [Fact]
    public void ADR_005_the_escaped_marker_is_a_literal()
    {
        Assert.True(Validate(Head + "steps:\n" + Step("      title: \"$${{ not an expression }}\"\n")).IsValid);
        Assert.Equal(DiagnosticCodes.FlowTypeMismatch, Single(Head + "steps:\n" + Step("      title: x\n      priority: \"$${{ 1 }}\"\n")).Code);
    }

    [Theory]
    [InlineData("${{ steps.t.outputs.ticket_id }}", DiagnosticCodes.ExpressionStepNotVisible)]
    [InlineData("${{ steps.ghost.outputs.x }}", DiagnosticCodes.ExpressionUndefined)]
    [InlineData("${{ params.ghost }}", DiagnosticCodes.ExpressionUndefined)]
    [InlineData("${{ 1 + }}", DiagnosticCodes.ExpressionSyntax)]
    [InlineData("${{ 1 + 'a' }}", DiagnosticCodes.ExpressionNoOverload)]
    [InlineData("${{ 'a'", DiagnosticCodes.ExpressionUnclosed)]
    [InlineData("${{ }}", DiagnosticCodes.ExpressionSyntax)]
    [InlineData("${{ secrets.erp }}", DiagnosticCodes.ExpressionUndefined)]
    public void CA_001_2_each_expression_problem_has_its_code(string expression, string code)
    {
        var d = Single(Head + "steps:\n" + Step($"      title: \"{expression}\"\n"));

        Assert.Equal((code, "steps[0].with.title"), (d.Code, d.Path));
    }

    [Fact]
    public void CA_001_2_an_operator_problem_names_the_operator_and_the_types()
    {
        var d = Single(Head + "steps:\n" + Step("      title: \"${{ 1 + 'a' }}\"\n"));

        Assert.Equal(("+", "int, string", "7"), (d.Arguments["operator"], d.Arguments["types"], d.Arguments["offset"]));
    }

    [Fact]
    public void ADR_005_a_step_sees_only_the_steps_before_it()
    {
        var text = Head + "steps:\n" +
            "  - { id: first, uses: http.request@1.0.0, with: { url: \"${{ steps.second.outputs.body.url }}\" } }\n" +
            "  - { id: second, uses: http.request@1.0.0, with: { url: \"${{ string(steps.first.outputs.status) }}\" } }\n";

        var d = Single(text);

        Assert.Equal((DiagnosticCodes.ExpressionStepNotVisible, "second", 4), (d.Code, d.Arguments["step"], d.Line));
    }

    [Theory]
    [InlineData("finally:\n  on: always\n  steps:\n    - { id: z, uses: http.request@1.0.0, with: { url: x } }\n")]
    [InlineData("state:\n  variables:\n    n: { type: int }\n")]
    [InlineData("run:\n  on_failure: { retry_run: { max: 1, delay: 1m } }\n")]
    public void RF_003_the_final_action_the_state_and_the_run_retry_are_accepted(string member)
    {
        var result = Validate(Head + member + "steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: x } }\n");

        Assert.True(result.IsValid, string.Join(", ", result.Diagnostics.Select(d => d.Code)));
    }

    [Fact]
    public void RF_003_a_step_retry_is_accepted()
    {
        var result = Validate(Head + "steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: x }, retry: { max: 2, backoff: fixed, initial: 1s, max_interval: 1s } }\n");

        Assert.True(result.IsValid, string.Join(", ", result.Diagnostics.Select(d => d.Code)));
    }

    [Fact]
    public void ADR_005_the_configuration_is_known_only_at_run_time()
    {
        Assert.True(Validate(Head + "steps:\n" + Step("      title: \"${{ config.url }}\"\n      priority: ${{ config.limits.priority }}\n")).IsValid);
    }

    [Fact]
    public void ADR_005_run_timeout_is_available()
    {
        Assert.True(Validate(Head + "run: { timeout: 2h }\nsteps:\n  - { id: a, uses: http.request@1.0.0, with: { url: x } }\n").IsValid);
    }

    [Fact]
    public void CA_001_2_a_list_input_checks_each_item()
    {
        var text = Head + "steps:\n  - id: l\n    uses: data.lookup@1.0.0\n    with:\n      keys: [a, \"${{ 1 }}\", \"${{ 'b' }}\"]\n";

        var d = Single(text);

        Assert.Equal((DiagnosticCodes.FlowTypeMismatch, "steps[0].with.keys[1]", "int"), (d.Code, d.Path, d.Arguments["actual"]));
    }

    [Fact]
    public void CA_001_2_an_object_input_checks_the_expressions_it_holds()
    {
        var text = Head + "steps:\n  - id: h\n    uses: http.request@1.0.0\n    with:\n      url: x\n      body: { a: \"${{ params.ghost }}\", b: { c: 1 } }\n";

        Assert.Equal(("expression.undefined", "steps[0].with.body.a"), (Single(text).Code, Single(text).Path));
    }

    [Fact]
    public void ADR_005_defaults_of_the_manifest_make_an_input_optional()
    {
        Assert.True(Validate(Head + "steps:\n  - { id: f, uses: files.read_csv@1.0.0, with: { file: { path: in/a.csv, name: a.csv, media_type: text/csv } } }\n").IsValid);
    }

    [Fact]
    public void CA_001_2_an_artifact_literal_follows_the_value_encoding()
    {
        var d = Single(Head + "steps:\n  - { id: f, uses: files.read_csv@1.0.0, with: { file: { path: ../escape.csv, name: a, media_type: text/csv } } }\n");

        Assert.Equal((DiagnosticCodes.FlowTypeMismatch, "artifact"), (d.Code, d.Arguments["expected"]));
    }

    [Fact]
    public void ADR_005_the_run_context_is_typed()
    {
        Assert.True(Validate(Head + "steps:\n" + Step("      title: \"${{ run.id + run.flow_id + run.environment + run.trigger_kind }}\"\n      priority: ${{ run.flow_version }}\n")).IsValid);
        Assert.Equal(DiagnosticCodes.FlowTypeMismatch, Single(Head + "steps:\n" + Step("      title: ${{ run.started_at }}\n")).Code);
    }

    [Fact]
    public void CA_001_2_interpolating_a_list_is_refused()
    {
        var d = Single(Head + "params:\n  xs: { type: list<int> }\nsteps:\n" + Step("      title: \"values: ${{ params.xs }}\"\n"));

        Assert.Equal((DiagnosticCodes.FlowNotInterpolable, "list<int>"), (d.Code, d.Arguments["type"]));
    }

    [Fact]
    public void CA_001_2_interpolation_produces_text_only()
    {
        var d = Single(Head + "steps:\n" + Step("      title: x\n      priority: \"n ${{ 1 }}\"\n"));

        Assert.Equal((DiagnosticCodes.FlowTypeMismatch, "string"), (d.Code, d.Arguments["actual"]));
    }

    [Fact]
    public void CA_001_2_ids_must_be_unique_across_the_flow()
    {
        var result = Validate(Head + "steps:\n  - { id: a, uses: http.request@1.0.0, with: { url: x } }\n  - { id: a, uses: http.request@1.0.0, with: { url: y } }\n");

        var d = Assert.Single(result.Diagnostics);
        Assert.Equal((DiagnosticCodes.FlowDuplicateId, "a", "4", 5), (d.Code, d.Arguments["id"], d.Arguments["first_line"], d.Line));
    }

    [Fact]
    public void CA_001_2_an_unknown_step_type_is_reported_once()
    {
        var text = Head + "steps:\n  - { id: a, uses: ftp.upload@1.0.0 }\n" +
            "  - { id: b, uses: http.request@1.0.0, with: { url: \"${{ string(steps.a.outputs.size) }}\" } }\n";

        Assert.Equal(DiagnosticCodes.FlowUnknownStepType, Single(text).Code);
    }

    [Fact]
    public void CA_001_2_a_structural_error_stops_before_the_semantic_phase()
    {
        var result = Validate(Head + "steps:\n  - { id: a, uses: ftp.upload@1.0.0, timeout: soon }\n");

        Assert.Equal([DiagnosticCodes.SchemaPattern], result.Diagnostics.Select(d => d.Code));
        Assert.NotNull(result.ContentHash);
    }
}
