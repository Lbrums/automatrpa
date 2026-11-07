using System.Text;
using AutomatRpa.Flow.Diagnostics;

namespace AutomatRpa.Flow.Tests;

/// <summary>The flow/v1 schema rules and their diagnostics (ADR-005, ADR-011, CA-001.2, CA-001.4).</summary>
public class SchemaRuleTests
{
    private const string Head = "schema: automatrpa/flow/v1\nid: sample\n";

    private static IReadOnlyList<FlowDiagnostic> Validate(string text) =>
        new FlowStructureValidator().Validate("sample.flow.yaml", Encoding.UTF8.GetBytes(text)).Diagnostics;

    [Theory]
    [InlineData("automatrpa/flow/v2")]
    [InlineData("automatrpa/flow/v10")]
    public void CA_001_4_an_unsupported_schema_version_is_refused_with_an_explicit_message(string version)
    {
        var d = Assert.Single(Validate($"schema: {version}\nid: sample\nsteps: whatever\n"));

        Assert.Equal((DiagnosticCodes.SchemaVersionUnsupported, version, "automatrpa/flow/v1"), (d.Code, d.Arguments["version"], d.Arguments["supported"]));
        Assert.Equal((1, 9, "schema"), (d.Line, d.Column, d.Path));
    }

    [Theory]
    [InlineData("schema: automatrpa/flow/1\n", DiagnosticCodes.SchemaPattern)]
    [InlineData("schema: automatrpa/flow/v\n", DiagnosticCodes.SchemaPattern)]
    [InlineData("schema: 1\n", DiagnosticCodes.SchemaPattern)]
    [InlineData("schema: [v1]\n", DiagnosticCodes.SchemaType)]
    public void CA_001_4_a_malformed_version_is_a_schema_error(string schema, string code)
    {
        var d = Assert.Single(Validate(schema + "id: sample\nsteps:\n  - id: a\n    uses: http.request@1.0.0\n"));

        Assert.Equal((code, "schema"), (d.Code, d.Path));
    }

    [Fact]
    public void CA_001_2_missing_members_are_located_at_their_object()
    {
        var diagnostics = Validate("schema: automatrpa/flow/v1\n");

        Assert.Equal(["id", "steps"], diagnostics.Select(d => d.Arguments["member"]).Order(StringComparer.Ordinal));
        Assert.All(diagnostics, d => Assert.Equal((DiagnosticCodes.SchemaRequired, 1, 1, string.Empty), (d.Code, d.Line, d.Column, d.Path)));
    }

    [Fact]
    public void CA_001_2_a_bad_key_is_located_at_the_key()
    {
        var d = Assert.Single(Validate(Head + "params:\n  Bad_Name: { type: int }\nsteps:\n  - id: a\n    uses: http.request@1.0.0\n"));

        Assert.Equal((DiagnosticCodes.SchemaPropertyName, "Bad_Name", 4, 3, "params.Bad_Name"), (d.Code, d.Arguments["member"], d.Line, d.Column, d.Path));
    }

    [Theory]
    [InlineData("    uses: http@1.0.0\n", DiagnosticCodes.SchemaPattern, "rule", "uses")]
    [InlineData("    uses: http.request@1.0.0\n    retry: { max: -1 }\n", DiagnosticCodes.SchemaMinimum, "limit", "0")]
    [InlineData("    uses: http.request@1.0.0\n    retry: { max: 1, backoff: linear }\n", DiagnosticCodes.SchemaEnum, "allowed", "fixed, exponential")]
    [InlineData("    uses: http.request@1.0.0\n    retry: { max: 1, on: [timeout, timeout] }\n", DiagnosticCodes.SchemaUniqueItems, null, null)]
    [InlineData("    uses: http.request@1.0.0\n    credentials: { auth: Not Valid }\n", DiagnosticCodes.SchemaPattern, "rule", "credentials")]
    public void CA_001_2_each_rule_has_its_code_and_values(string step, string code, string? argument, string? value)
    {
        var d = Assert.Single(Validate(Head + "steps:\n  - id: a\n" + step));

        Assert.Equal(code, d.Code);
        if (argument is not null)
        {
            Assert.Equal(value, d.Arguments[argument]);
        }
    }

    [Fact]
    public void CA_001_2_a_node_of_no_known_kind_lists_the_keys_that_tell_the_kinds_apart()
    {
        var d = Assert.Single(Validate(Head + "steps:\n  - id: a\n    with: {}\n"));

        Assert.Equal(DiagnosticCodes.SchemaNodeKind, d.Code);
        Assert.Equal("uses, choose, parallel, foreach, try, stop, flow", d.Arguments["kinds"]);
    }

    [Fact]
    public void CA_001_2_the_branch_of_a_nested_one_of_is_chosen_by_type()
    {
        var text = Head + """
            steps:
              - id: route
                choose:
                  - when: ${{ true }}
                    steps:
                      - { id: a, uses: http.request@1.0.0 }
                  - otherwise:
                      steps:
                        - { id: b, uses: http.request@1.0.0, timeout: soon }
            """ + "\n";

        var d = Assert.Single(Validate(text));

        Assert.Equal((DiagnosticCodes.SchemaPattern, "duration", "steps[0].choose[1].otherwise.steps[0].timeout"), (d.Code, d.Arguments["rule"], d.Path));
    }

    [Fact]
    public void CA_001_2_diagnostics_are_sorted_by_position()
    {
        var diagnostics = Validate(Head + "steps:\n  - id: b\n    uses: x.y@1.0.0\n    timeout: later\n  - id: A\n    uses: x.y@1.0.0\nextra: 1\n");

        Assert.Equal(["steps[0].timeout", "steps[1].id", "extra"], diagnostics.Select(d => d.Path));
    }
}
