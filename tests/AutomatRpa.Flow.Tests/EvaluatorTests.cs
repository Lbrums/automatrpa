using System.Text.Json.Nodes;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Tests;

/// <summary>Evaluation of expressions (ADR-005, RF-001): the RF-004 types in and out in the value encoding
/// (DEC-89), exact decimals, named time zones, templates and the limits of CA-001.5.</summary>
public sealed class EvaluatorTests
{
    private static readonly CelExpressionEvaluator Evaluator = new();

    private static readonly Dictionary<string, TypedValue> Context = new(StringComparer.Ordinal)
    {
        ["params.name"] = new(FlowType.StringType, "Ana"),
        ["params.count"] = new(FlowType.IntType, 3),
        ["params.amount"] = new(FlowType.DecimalType, "10.50"),
        ["params.rate"] = new(FlowType.DecimalType, "0.1"),
        ["params.active"] = new(FlowType.BoolType, true),
        ["params.due"] = new(FlowType.DateTimeType, "2026-11-04T09:00:00-03:00[America/Sao_Paulo]"),
        ["params.at"] = new(FlowType.DateTimeType, "2026-11-04T12:00:00Z"),
        ["params.tags"] = new(FlowType.ListOf(FlowType.StringType), new JsonArray("a", "b", "c")),
        ["params.prices"] = new(FlowType.ListOf(FlowType.DecimalType), new JsonArray("1.10", "2.20")),
        ["steps.fetch.outputs.body"] = new(FlowType.ObjectType, JsonNode.Parse("""{"status":"ok","items":[{"id":1},{"id":2}],"ratio":0.5}""")),
    };

    private static string Json(string source, FlowType? expected = null)
    {
        var result = Evaluator.Evaluate(source, Context, expected);
        Assert.True(result.Succeeded, $"{source}: {result.Problem}");
        return result.Value?.ToJsonString() ?? "null";
    }

    [Theory]
    [InlineData("params.name + '!'", "\"Ana!\"")]
    [InlineData("params.count * 2", "6")]
    [InlineData("params.active && params.count > 2", "true")]
    [InlineData("params.tags.size()", "3")]
    [InlineData("params.tags.filter(t, t != 'b')", "[\"a\",\"c\"]")]
    [InlineData("params.tags.map(t, t.upperAscii())", "[\"A\",\"B\",\"C\"]")]
    [InlineData("steps.fetch.outputs.body.status", "\"ok\"")]
    [InlineData("steps.fetch.outputs.body.items.map(i, i.id)", "[1,2]")]
    [InlineData("{'a': params.count, 'b': [params.name]}", "{\"a\":3,\"b\":[\"Ana\"]}")]
    public void RF_001_expressions_produce_values_in_the_value_encoding(string source, string expected)
    {
        Assert.Equal(expected, Json(source));
    }

    [Theory]
    [InlineData("params.amount + params.rate", "\"10.60\"")]
    [InlineData("params.amount * params.rate", "\"1.050\"")]
    [InlineData("params.amount - decimal('0.50')", "\"10.00\"")]
    [InlineData("params.amount / decimal(4)", "\"2.625\"")]
    [InlineData("-params.amount", "\"-10.50\"")]
    [InlineData("decimal('0.1') + decimal('0.2') == decimal('0.3')", "true")]
    [InlineData("params.amount > decimal('10.49')", "true")]
    [InlineData("string(params.amount)", "\"10.50\"")]
    [InlineData("params.prices[0] + params.prices[1]", "\"3.30\"")]
    public void RF_004_decimals_are_exact_and_keep_their_scale(string source, string expected)
    {
        Assert.Equal(expected, Json(source));
    }

    [Theory]
    // DEC-92 item 6: a datetime that comes out unchanged keeps its named zone; a computed one is in UTC.
    [InlineData("params.due", "\"2026-11-04T09:00:00-03:00[America/Sao_Paulo]\"")]
    [InlineData("[params.due, params.at]", "[\"2026-11-04T09:00:00-03:00[America/Sao_Paulo]\",\"2026-11-04T12:00:00Z\"]")]
    [InlineData("true ? params.due : params.at", "\"2026-11-04T09:00:00-03:00[America/Sao_Paulo]\"")]
    [InlineData("params.at", "\"2026-11-04T12:00:00Z\"")]
    [InlineData("params.due.getHours()", "12")]
    [InlineData("params.due.getHours('America/Sao_Paulo')", "9")]
    [InlineData("params.due == params.at", "true")]
    [InlineData("params.due + duration('1h')", "\"2026-11-04T13:00:00Z\"")]
    [InlineData("params.due.getDayOfWeek('America/Sao_Paulo')", "3")]
    public void RNF_007_datetimes_are_instants_with_components_in_utc_or_in_a_named_zone(string source, string expected)
    {
        Assert.Equal(expected, Json(source));
    }

    [Theory]
    [InlineData("params.count / 0", EvaluationProblem.Error)]
    [InlineData("steps.fetch.outputs.body.missing", EvaluationProblem.Error)]
    [InlineData("decimal('1e3')", EvaluationProblem.Error)]
    [InlineData("params.tags[7]", EvaluationProblem.Error)]
    [InlineData("steps.fetch.outputs.body.ratio", EvaluationProblem.UnsupportedResult)]
    [InlineData("duration('1h')", EvaluationProblem.UnsupportedResult)]
    [InlineData("{1: 'a'}", EvaluationProblem.UnsupportedResult)]
    [InlineData("unknown.name", EvaluationProblem.Invalid)]
    [InlineData("params.count +", EvaluationProblem.Invalid)]
    public void CA_001_5_a_run_time_problem_is_reported_by_its_kind(string source, EvaluationProblem problem)
    {
        var result = Evaluator.Evaluate(source, Context);

        Assert.Equal((problem, source), (result.Problem, result.Expression));
    }

    [Fact]
    public void CA_001_5_an_expression_over_the_cost_limit_stops_without_affecting_the_next_one()
    {
        var limited = new CelExpressionEvaluator(costLimit: 200);
        const string Costly = "params.tags.map(a, params.tags.map(b, params.tags.map(c, params.tags.map(d, params.tags.map(e, a + b + c + d + e)))))";

        Assert.Equal(EvaluationProblem.CostLimit, limited.Evaluate(Costly, Context).Problem);
        Assert.True(limited.Evaluate("params.count + 1", Context).Succeeded);
        Assert.True(Evaluator.Evaluate(Costly, Context).Succeeded);
    }

    [Fact]
    public void CA_001_5_a_result_over_the_size_limit_is_refused()
    {
        var small = new CelExpressionEvaluator(maxResultBytes: 10);

        Assert.Equal(EvaluationProblem.ResultTooLarge, small.Evaluate("params.name + params.name + params.name + params.name", Context).Problem);
    }

    [Theory]
    [InlineData("params.count", "decimal")]
    [InlineData("params.name", "int")]
    [InlineData("params.tags", "list<int>")]
    public void RF_004_a_result_of_another_type_than_expected_is_refused(string source, string expected)
    {
        Assert.Equal(EvaluationProblem.WrongType, Evaluator.Evaluate(source, Context, FlowType.Parse(expected)).Problem);
    }

    [Theory]
    [InlineData("\"${{ params.count }}\"", "int", "3")]
    [InlineData("\"Hello ${{ params.name }}, ${{ params.count }} items for ${{ params.amount }}\"", "string", "\"Hello Ana, 3 items for 10.50\"")]
    [InlineData("\"literal $${{ not.an.expression }}\"", "string", "\"literal ${{ not.an.expression }}\"")]
    [InlineData("\"plain\"", "string", "\"plain\"")]
    [InlineData("42", "int", "42")]
    [InlineData("{\"to\": \"${{ params.name }}\", \"n\": \"${{ params.count }}\"}", "object", "{\"to\":\"Ana\",\"n\":3}")]
    [InlineData("[\"${{ params.amount }}\", \"2.00\"]", "list<decimal>", "[\"10.50\",\"2.00\"]")]
    public void ADR_005_values_are_resolved_as_the_flow_writes_them(string value, string type, string expected)
    {
        var result = Evaluator.Resolve(JsonNode.Parse(value), Context, FlowType.Parse(type));

        Assert.True(result.Succeeded, $"{value}: {result.Problem}");
        Assert.Equal(expected, result.Value!.ToJsonString());
    }

    [Theory]
    [InlineData("\"items: ${{ params.tags }}\"", EvaluationProblem.WrongType)]
    [InlineData("\"${{ params.count / 0 }} items\"", EvaluationProblem.Error)]
    [InlineData("{\"a\": \"${{ params.count / 0 }}\"}", EvaluationProblem.Error)]
    [InlineData("[\"${{ params.count / 0 }}\"]", EvaluationProblem.Error)]
    [InlineData("\"10.5x\"", EvaluationProblem.WrongType)]
    public void ADR_005_a_value_that_cannot_be_resolved_reports_why(string value, EvaluationProblem problem)
    {
        var expected = value.StartsWith('{') ? FlowType.ObjectType : value.StartsWith('[') ? FlowType.ListOf(FlowType.IntType) : value.Contains("10.5x", StringComparison.Ordinal) ? FlowType.DecimalType : FlowType.StringType;

        Assert.Equal(problem, Evaluator.Resolve(JsonNode.Parse(value), Context, expected).Problem);
    }
}
