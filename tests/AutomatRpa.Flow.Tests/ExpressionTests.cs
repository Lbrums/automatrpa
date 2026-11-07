using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Tests;

/// <summary>The expressions module of ADR-005: the <c>${{ }}</c> marker and the CEL checker with the platform types.</summary>
public class ExpressionTests
{
    private static readonly Dictionary<string, FlowType> Context = new(StringComparer.Ordinal)
    {
        ["params.amount"] = FlowType.DecimalType,
        ["params.count"] = FlowType.IntType,
        ["params.name"] = FlowType.StringType,
        ["params.when"] = FlowType.DateTimeType,
        ["params.rows"] = FlowType.TableType,
        ["params.file"] = FlowType.ArtifactType,
        ["params.tags"] = FlowType.ListOf(FlowType.StringType),
        ["params.body"] = FlowType.ObjectType,
        ["params.flag"] = FlowType.BoolType,
    };

    private static readonly CelExpressionChecker Checker = new();

    private static readonly string[] UnorderedVersions = ["1.10.0", "1.2.0", "1.9.3"];

    [Theory]
    [InlineData("${{ a }}", true, 1, "a", 4)]
    [InlineData("  ${{ a }}  ", true, 1, "a", 6)]
    [InlineData("x ${{ a }}", false, 1, "a", 6)]
    [InlineData("${{ a }}${{ b }}", false, 2, "a", 4)]
    [InlineData("${{ {'k': {'v': 1}} }}", true, 1, "{'k': {'v': 1}}", 4)]
    [InlineData("${{ 'a }} b' }}", true, 1, "'a }} b'", 4)]
    [InlineData("${{ \"q\\\"}}\" }}", true, 1, "\"q\\\"}}\"", 4)]
    public void ADR_005_the_marker_finds_each_expression(string value, bool whole, int count, string first, int offset)
    {
        var template = ExpressionTemplate.Parse(value);

        Assert.Equal((whole, count, -1), (template.IsWholeExpression, template.Expressions.Count, template.UnclosedAt));
        Assert.Equal((first, offset), (template.Expressions[0].Source, template.Expressions[0].Offset));
    }

    [Fact]
    public void ADR_005_the_escaped_marker_and_plain_text()
    {
        var escaped = ExpressionTemplate.Parse("cost: $${{ x }}");
        Assert.Empty(escaped.Expressions);
        Assert.Equal("cost: ${{ x }}", escaped.Literal);
        Assert.False(ExpressionTemplate.Parse("$${{ x }}").IsWholeExpression);

        var unclosed = ExpressionTemplate.Parse("a ${{ b");
        Assert.Equal(2, unclosed.UnclosedAt);
        Assert.Equal("plain }} text {", ExpressionTemplate.Parse("plain }} text {").Literal);
    }

    [Theory]
    [InlineData("params.count + 1", "int")]
    [InlineData("params.amount * decimal('1.10')", "decimal")]
    [InlineData("params.amount > decimal(10)", "bool")]
    [InlineData("-params.amount", "decimal")]
    [InlineData("string(params.amount) + params.name", "string")]
    [InlineData("params.when + duration('1h')", "datetime")]
    [InlineData("params.tags.map(t, t.upperAscii())", "list<string>")]
    [InlineData("params.tags.size() > 0 && params.flag", "bool")]
    [InlineData("{'a': params.count}", "object")]
    [InlineData("params.rows", "table")]
    [InlineData("params.file", "artifact")]
    [InlineData("[params.body]", "list<object>")]
    public void ADR_005_expressions_have_flow_types(string source, string type)
    {
        var check = Checker.Check(source, Context);

        Assert.Empty(check.Issues);
        Assert.Equal((ResultKind.Known, type), (check.Kind, check.Type!.ToString()));
    }

    [Theory]
    [InlineData("params.body.anything", ResultKind.Dynamic, "dyn")]
    [InlineData("[params.body.x]", ResultKind.Known, "list<dyn>")]
    [InlineData("1.5", ResultKind.Unsupported, "double")]
    [InlineData("duration('1h')", ResultKind.Unsupported, "duration")]
    [InlineData("null", ResultKind.Unsupported, "null")]
    [InlineData("{1: 'a'}", ResultKind.Unsupported, "map")]
    [InlineData("[1.5]", ResultKind.Unsupported, "list<double>")]
    [InlineData("b'x'", ResultKind.Unsupported, "bytes")]
    [InlineData("1u", ResultKind.Unsupported, "uint")]
    public void ADR_005_results_outside_the_flow_types_are_named(string source, ResultKind kind, string description)
    {
        var check = Checker.Check(source, Context);

        Assert.Empty(check.Issues);
        Assert.Equal((kind, description), (check.Kind, check.Description));
    }

    [Theory]
    [InlineData("params.count + params.amount", ExpressionProblem.NoOverload, "+", "int, decimal")]
    [InlineData("params.missing", ExpressionProblem.Undefined, "params.missing", "")]
    [InlineData("now()", ExpressionProblem.Undefined, "now", "")]
    [InlineData("params.count +", ExpressionProblem.Syntax, "", "")]
    [InlineData("   ", ExpressionProblem.Syntax, "", "")]
    public void ADR_005_problems_are_reduced_to_codes_and_names(string source, ExpressionProblem problem, string name, string types)
    {
        var issue = Checker.Check(source, Context).Issues[0];

        Assert.Equal((problem, name, types), (issue.Problem, issue.Name, issue.Types));
    }

    [Fact]
    public void ADR_005_there_is_no_clock_and_no_secret()
    {
        Assert.Equal(ExpressionProblem.Undefined, Checker.Check("now()", Context).Issues[0].Problem);
        Assert.Equal(ExpressionProblem.Undefined, Checker.Check("secrets.erp", Context).Issues[0].Problem);
        Assert.Equal(ExpressionProblem.Undefined, Checker.Check("credentials.auth", Context).Issues[0].Problem);
    }

    [Fact]
    public void ADR_005_an_expression_over_the_limit_is_refused_before_it_is_parsed()
    {
        var check = new CelExpressionChecker(maxLength: 10).Check("1 + 1 + 1 + 1", Context);

        Assert.Equal((ExpressionProblem.TooLong, "10"), (check.Issues[0].Problem, check.Issues[0].Name));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CelExpressionChecker(0));
    }

    [Theory]
    [InlineData("string", "string")]
    [InlineData("list<decimal>", "list<decimal>")]
    [InlineData("list<list<int>>", null)]
    [InlineData("list<x>", null)]
    [InlineData("float", null)]
    [InlineData(null, null)]
    public void DEC_89_type_names_parse(string? name, string? parsed)
    {
        Assert.Equal(parsed, FlowType.Parse(name)?.ToString());
    }

    [Fact]
    public void DEC_89_types_describe_themselves()
    {
        Assert.Equal("list<dyn>", FlowType.AnyList.ToString());
        Assert.True(FlowType.DecimalType.IsScalar);
        Assert.False(FlowType.ObjectType.IsScalar);
        Assert.Throws<ArgumentException>(() => FlowType.ListOf(FlowType.ListOf(FlowType.IntType)));
    }

    [Fact]
    public void DEC_89_a_manifest_is_read_after_the_schema_check()
    {
        var manifest = SemanticTests.Catalog.Find("http.request", "1.1.0")!;

        Assert.Equal("http.request@1.1.0", manifest.Reference);
        Assert.True(manifest.Inputs["url"].Required);
        Assert.Equal(30, (int)manifest.Inputs["timeout_seconds"].Default!);
        Assert.Equal(["token", "username_password"], manifest.Credentials["auth"].Kinds);
        Assert.Equal(["1.0.0", "1.1.0"], SemanticTests.Catalog.Versions("http.request"));
        Assert.Empty(SemanticTests.Catalog.Versions("nothing.here"));
        Assert.Throws<ArgumentException>(() => StepTypeManifest.Parse("""{ "name": "x" }"""));
    }

    [Fact]
    public void DEC_89_versions_are_ordered_as_numbers()
    {
        var catalog = new InMemoryStepTypeCatalog(UnorderedVersions.Select(v => new StepTypeManifest(
            "a.b", v, new Dictionary<string, StepInput>(), new Dictionary<string, FlowType>(), new Dictionary<string, StepCredential>())));

        Assert.Equal(["1.2.0", "1.9.3", "1.10.0"], catalog.Versions("a.b"));
    }
}
