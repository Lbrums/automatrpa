using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Flow.Diagnostics;

namespace AutomatRpa.Flow.Tests;

/// <summary>The restricted YAML subset and the schema-guided typing of ADR-005.</summary>
public class RestrictedYamlTests
{
    private const string Head = "schema: automatrpa/flow/v1\nid: sample\n";
    private const string Step = "steps:\n  - id: a\n    uses: http.request@1.0.0\n";

    private static FlowStructureResult Validate(string text, int maxBytes = FlowStructureValidator.DefaultMaxBytes) =>
        new FlowStructureValidator(maxBytes).Validate("sample.flow.yaml", Encoding.UTF8.GetBytes(text));

    private static FlowDiagnostic Single(string text) => Assert.Single(Validate(text).Diagnostics);

    [Fact]
    public void ADR_005_a_valid_flow_is_typed_and_normalized()
    {
        var result = Validate("﻿" + Head.Replace("\n", "\r\n", StringComparison.Ordinal) + Step + "    retry: { max: 0x3 }\n");

        Assert.True(result.IsValid);
        Assert.Equal(3L, (long)result.Document!["steps"]![0]!["retry"]!["max"]!);
        Assert.DoesNotContain('\r', result.NormalizedText!);
        Assert.StartsWith("schema:", result.NormalizedText!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("description: 2024\n", "description", "2024")]
    [InlineData("description: no\n", "description", "no")]
    [InlineData("description: 1e3\n", "description", "1e3")]
    [InlineData("outputs: { code: 0123 }\n", "outputs", "0123")]
    [InlineData("outputs: { flag: true }\n", "outputs", "true")]
    public void ADR_005_a_plain_scalar_keeps_its_text_where_the_schema_expects_text(string member, string key, string text)
    {
        var result = Validate(Head + member + Step);

        Assert.True(result.IsValid, string.Join(", ", result.Diagnostics.Select(d => d.Code)));
        var value = key == "outputs" ? result.Document![key]!.AsObject().Single().Value : result.Document![key];
        Assert.Equal(text, (string)value!);
    }

    [Theory]
    [InlineData("    retry: { max: no }\n", "integer")]
    [InlineData("    retry: { max: \"3\" }\n", "integer")]
    [InlineData("    retry: { max: .inf }\n", "integer")]
    [InlineData("    retry: { max: 99999999999999999999 }\n", "integer")]
    [InlineData("    retry: { max: 2.5 }\n", "integer")]
    public void ADR_005_a_text_never_becomes_a_number_or_a_boolean(string retry, string expected)
    {
        var d = Single(Head + Step + retry);

        Assert.Equal(DiagnosticCodes.SchemaType, d.Code);
        Assert.Equal(expected, d.Arguments["expected"]);
        Assert.Equal("steps[0].retry.max", d.Path);
    }

    [Fact]
    public void ADR_005_the_norway_problem_does_not_exist()
    {
        var result = Validate(Head + "params:\n  verbose: { type: bool, required: no }\n" + Step);

        var d = Assert.Single(result.Diagnostics);
        Assert.Equal((DiagnosticCodes.SchemaType, "boolean", 4, 36), (d.Code, d.Arguments["expected"], d.Line, d.Column));
    }

    [Theory]
    [InlineData("steps:\n  - &a { id: a, uses: http.request@1.0.0 }\n", DiagnosticCodes.YamlAnchor, 2, 5)]
    [InlineData("steps:\n  - !!map { id: a, uses: http.request@1.0.0 }\n", DiagnosticCodes.YamlTag, 2, 5)]
    [InlineData("steps:\n  - id: a\n    uses: http.request@1.0.0\n    ? [x]\n    : 1\n", DiagnosticCodes.YamlComplexKey, 4, 7)]
    [InlineData("steps:\n  - id: a\n    uses: http.request@1.0.0\n   bad: 1\n", DiagnosticCodes.YamlSyntax, 4, 4)]
    public void ADR_005_forbidden_yaml_features_are_refused_with_their_position(string body, string code, int line, int column)
    {
        var d = Validate(Head + body).Diagnostics[0];

        Assert.Equal((code, line + 2, column), (d.Code, d.Line, d.Column));
    }

    [Fact]
    public void ADR_005_a_quoted_merge_key_is_an_ordinary_unknown_member()
    {
        var d = Single(Head + Step + "    \"<<\": 1\n");

        Assert.Equal((DiagnosticCodes.SchemaAdditionalProperty, "<<"), (d.Code, d.Arguments["member"]));
    }

    [Fact]
    public void ADR_005_an_empty_file_is_refused()
    {
        Assert.Equal(DiagnosticCodes.YamlEmpty, Single(string.Empty).Code);
        Assert.Equal(DiagnosticCodes.YamlEmpty, Single("# only a comment\n").Code);
    }

    [Fact]
    public void ADR_005_a_file_over_the_limit_is_refused_before_it_is_read()
    {
        var d = Assert.Single(Validate(Head + Step + new string('#', 200) + "\n", maxBytes: 100).Diagnostics);

        Assert.Equal((DiagnosticCodes.YamlTooLarge, "100"), (d.Code, d.Arguments["limit"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FlowStructureValidator(0));
    }

    [Fact]
    public void ADR_005_a_file_that_is_not_utf8_is_refused_at_the_bad_byte()
    {
        var bytes = Encoding.UTF8.GetBytes(Head + "description: caf").Concat(new byte[] { 0xE9, (byte)'\n' }).ToArray();

        var result = new FlowStructureValidator().Validate("latin1.flow.yaml", bytes);

        var d = Assert.Single(result.Diagnostics);
        Assert.Equal((DiagnosticCodes.YamlEncoding, 3, 17), (d.Code, d.Line, d.Column));
        Assert.Null(result.NormalizedText);
    }

    [Fact]
    public void ADR_005_nesting_beyond_the_limit_is_refused()
    {
        var deep = string.Concat(Enumerable.Repeat("[", 70)) + string.Concat(Enumerable.Repeat("]", 70));

        var d = Single(Head + Step + "    with: { x: " + deep + " }\n");

        Assert.Equal((DiagnosticCodes.YamlTooDeep, "64"), (d.Code, d.Arguments["limit"]));
    }

    [Fact]
    public void ADR_005_every_duplicate_key_is_reported()
    {
        var result = Validate(Head + "id: again\n" + Step + "    uses: http.request@1.0.0\n");

        Assert.Equal(["id", "steps[0].uses"], result.Diagnostics.Select(d => d.Path));
        Assert.Equal("2", result.Diagnostics[0].Arguments["first_line"]);
    }

    [Fact]
    public void ADR_005_null_values_follow_the_core_schema()
    {
        foreach (var empty in new[] { "", " ~", " null" })
        {
            // Where the schema expects text, the plain scalar is its text; where it expects an object, null is a type error.
            var result = Validate(Head + "description:" + empty + "\n" + Step);
            Assert.True(result.IsValid);
            Assert.Equal(empty.Trim(), (string)result.Document!["description"]!);

            var d = Single(Head + Step + "    with:" + empty + "\n");
            Assert.Equal((DiagnosticCodes.SchemaType, "object", "steps[0].with"), (d.Code, d.Arguments["expected"], d.Path));
        }
    }

    [Fact]
    public void ADR_005_the_document_keeps_quoted_values_as_text()
    {
        var result = Validate(Head + "description: \"true\"\n" + Step + "    with: { count: 3, name: '3', on: yes }\n");

        Assert.True(result.IsValid);
        var with = result.Document!["steps"]![0]!["with"]!.AsObject();
        Assert.Equal(3, (long)with["count"]!);
        Assert.Equal("3", (string)with["name"]!);
        Assert.Equal("yes", (string)with["on"]!);
        Assert.Equal("true", (string)result.Document["description"]!);
        Assert.IsType<JsonObject>(result.Document);
    }
}
