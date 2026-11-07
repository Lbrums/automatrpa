using System.Text.Json.Nodes;
using AutomatRpa.Flow.Catalog;

namespace AutomatRpa.Flow.Tests;

/// <summary>The check of a step's outputs against its manifest (CA-004.6, DEC-89, values/v1), every type of RF-004.</summary>
public sealed class StepOutputsTests
{
    private static readonly StepTypeManifest Manifest = StepTypeManifest.Parse("""
        {"manifest_version":1,"name":"test.outputs","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "outputs":{
           "s":{"type":"string"},"i":{"type":"int"},"d":{"type":"decimal"},"b":{"type":"bool"},
           "t":{"type":"datetime"},"o":{"type":"object"},"a":{"type":"artifact"},
           "rows":{"type":"table","columns":[{"name":"id","type":"int"}]},"ids":{"type":"list<int>"}}}
        """);

    private const string Valid = """
        {"s":"x","i":9223372036854775807,"d":"-0.50","b":false,"t":"2026-11-05T12:00:00.123Z","o":{"k":[1]},
         "a":{"path":"out/report.pdf","name":"report","media_type":"application/pdf"},
         "rows":{"path":"rows.jsonl","row_count":2},"ids":[1,2]}
        """;

    private static IReadOnlyList<OutputProblem> Check(string json) => StepOutputs.Check(Manifest, json);

    private static string With(string name, string value)
    {
        var outputs = JsonNode.Parse(Valid)!.AsObject();
        outputs[name] = JsonNode.Parse(value);
        return outputs.ToJsonString();
    }

    [Fact]
    public void CA_004_6_outputs_of_every_declared_type_are_accepted()
    {
        Assert.Empty(Check(Valid));
    }

    [Theory]
    [InlineData("s", "1")]
    [InlineData("i", "9223372036854775808")]
    [InlineData("i", "1.5")]
    [InlineData("d", "1.5")]
    [InlineData("d", "\"01.5\"")]
    [InlineData("b", "\"true\"")]
    [InlineData("t", "\"2026-11-05T12:00:00\"")]
    [InlineData("t", "\"2026-11-05T12:00:00Z\\n\"")]
    [InlineData("o", "[1]")]
    [InlineData("a", "{\"path\":\"../outside\"}")]
    [InlineData("a", "{\"path\":\".hidden\"}")]
    [InlineData("rows", "{\"row_count\":2}")]
    [InlineData("ids", "[1,\"2\"]")]
    [InlineData("ids", "null")]
    public void CA_004_6_a_value_that_is_not_its_declared_type_is_a_mismatch(string output, string value)
    {
        var problem = Assert.Single(Check(With(output, value)));

        Assert.Equal((output, OutputProblemKind.WrongType), (problem.Output, problem.Kind));
        Assert.Equal(Manifest.Outputs[output].ToString(), problem.Expected);
    }

    [Fact]
    public void CA_004_6_a_missing_output_and_an_undeclared_one_are_mismatches_in_name_order()
    {
        var json = JsonNode.Parse(Valid)!.AsObject();
        json.Remove("s");
        json.Remove("b");
        json["zz"] = 1;
        json["extra"] = "x";

        Assert.Equal(
            [("b", OutputProblemKind.Missing), ("s", OutputProblemKind.Missing), ("extra", OutputProblemKind.Undeclared), ("zz", OutputProblemKind.Undeclared)],
            Check(json.ToJsonString()).Select(p => (p.Output, p.Kind)));
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("\"text\"")]
    [InlineData("{ not json")]
    [InlineData("{\"a\":1} trailing")]
    public void CA_004_6_outputs_that_are_not_one_json_object_are_a_mismatch(string json)
    {
        Assert.Equal(OutputProblemKind.NotAnObject, Assert.Single(Check(json)).Kind);
    }

    [Fact]
    public void CA_004_6_a_step_without_outputs_may_return_nothing_or_an_empty_object()
    {
        var none = StepTypeManifest.Parse("""
            {"manifest_version":1,"name":"test.none","version":"1.0.0","contract_version":1,
             "runtime":{"language":"executable","version":"1"},"entry_point":{"path":"bin/step"}}
            """);

        Assert.Empty(StepOutputs.Check(none, ""));
        Assert.Empty(StepOutputs.Check(none, "{}"));
        Assert.Equal(OutputProblemKind.Undeclared, Assert.Single(StepOutputs.Check(none, "{\"x\":1}")).Kind);
    }

    [Fact]
    public void CA_004_6_deeply_nested_outputs_are_refused_without_a_crash()
    {
        var deep = "{\"o\":" + new string('[', 200) + new string(']', 200) + "}";

        Assert.Equal(OutputProblemKind.NotAnObject, Assert.Single(Check(deep)).Kind);
    }
}
