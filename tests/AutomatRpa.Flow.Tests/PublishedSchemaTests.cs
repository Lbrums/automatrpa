using System.Text.Json.Nodes;
using AutomatRpa.Flow.Schemas;

namespace AutomatRpa.Flow.Tests;

/// <summary>The published schemas, read from this assembly as embedded, against their examples (CA-001.6,
/// DEC-89; step contract, section 5: the M1 validation module runs the examples in CI).</summary>
public class PublishedSchemaTests
{
    private static readonly string Repository = FindRepository();

    private static string FindRepository()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "AutomatRpa.slnx")))
            {
                return d.FullName;
            }
        }

        throw new DirectoryNotFoundException("repository root not found");
    }

    private static IEnumerable<JsonNode?> Documents(string file) => file.EndsWith(".jsonl", StringComparison.Ordinal)
        ? File.ReadLines(file).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l))
        : [JsonNode.Parse(File.ReadAllText(file))];

    public static TheoryData<string, string> Examples() => new()
    {
        { SchemaCatalog.StepTypeV1, "step-type" },
        { SchemaCatalog.StepProtocolV1, "step-protocol" },
        { SchemaCatalog.RecurrenceV1, "recurrence" },
    };

    [Fact]
    public void CA_001_6_every_published_schema_is_embedded_unchanged()
    {
        var published = Directory.GetFiles(Path.Combine(Repository, "schemas"), "*.schema.json", SearchOption.AllDirectories)
            .Select(f => (string)JsonNode.Parse(File.ReadAllText(f))!["$id"]!)
            .Order(StringComparer.Ordinal);

        Assert.Equal(published, SchemaCatalog.Default.Ids.Order(StringComparer.Ordinal));
        Assert.Contains(SchemaCatalog.FlowV1, SchemaCatalog.Default.Ids);
        Assert.Contains(SchemaCatalog.ValuesV1, SchemaCatalog.Default.Ids);
    }

    [Theory]
    [MemberData(nameof(Examples))]
    public void DEC_89_valid_examples_pass_and_invalid_examples_fail(string id, string folder)
    {
        var validator = SchemaCatalog.Default.Validator(id);
        var root = Path.Combine(Repository, "schemas", "examples", folder);
        var valid = Directory.GetFiles(Path.Combine(root, "valid")).SelectMany(Documents).ToList();
        var invalid = Directory.GetFiles(Path.Combine(root, "invalid")).SelectMany(Documents).ToList();

        Assert.NotEmpty(valid);
        Assert.NotEmpty(invalid);
        Assert.All(valid, d => Assert.Empty(validator.Validate(d)));
        Assert.All(invalid, d => Assert.NotEmpty(validator.Validate(d)));
    }

    [Theory]
    [InlineData("identifier")]
    [InlineData("typeName")]
    public void CA_001_6_the_flow_schema_uses_the_same_rules_as_the_value_schema(string definition)
    {
        // The flow schema is self-contained so that any editor reads it; its shared rules must not drift.
        var flow = JsonNode.Parse(File.ReadAllText(Path.Combine(Repository, "schemas", "flow", "v1.schema.json")))!["$defs"]![definition]!;
        var values = JsonNode.Parse(File.ReadAllText(Path.Combine(Repository, "schemas", "values", "v1.schema.json")))!["$defs"]![definition]!;

        Assert.Equal((string?)values["pattern"], (string?)flow["pattern"]);
        Assert.Equal((int?)values["maxLength"], (int?)flow["maxLength"]);
    }

    /// <summary>A valid sample for each pattern of the flow schema, by the definition or property that holds it.</summary>
    private static readonly Dictionary<string, string> PatternSamples = new(StringComparer.Ordinal)
    {
        ["schema"] = "automatrpa/flow/v1",
        ["identifier"] = "fetch_orders",
        ["duration"] = "500ms",
        ["typeName"] = "list<decimal>",
        ["uses"] = "http.request@1.0.0",
        ["credentials"] = "erp-api",
        ["flow"] = "reconcile@3",
    };

    /// <summary>Every pattern of a schema, with the property or definition that holds it.</summary>
    private static IEnumerable<(string Owner, string Pattern)> Patterns(JsonNode? node, string owner, bool names = false)
    {
        switch (node)
        {
            case JsonObject o when names:
                foreach (var (name, value) in o)
                {
                    foreach (var found in Patterns(value, name))
                    {
                        yield return found;
                    }
                }

                break;
            case JsonObject o:
                foreach (var (key, value) in o)
                {
                    if (key == "pattern")
                    {
                        yield return (owner, (string)value!);
                    }

                    foreach (var found in Patterns(value, owner, key is "properties" or "$defs"))
                    {
                        yield return found;
                    }
                }

                break;
            case JsonArray a:
                foreach (var found in a.SelectMany(item => Patterns(item, owner)))
                {
                    yield return found;
                }

                break;
        }
    }

    [Fact]
    public void ADR_011_patterns_refuse_a_final_newline_in_the_validator_unlike_dotnet()
    {
        var flow = JsonNode.Parse(File.ReadAllText(Path.Combine(Repository, "schemas", "flow", "v1.schema.json")))!;
        var patterns = Patterns(flow, "schema").Distinct().ToList();
        Assert.NotEmpty(patterns);
        foreach (var (owner, pattern) in patterns)
        {
            Assert.True(PatternSamples.TryGetValue(owner, out var sample), $"no sample for the pattern of '{owner}'");
            var id = $"urn:automatrpa:test:pattern:{owner}";
            var validator = SchemaCatalog.FromTexts([new JsonObject { ["$schema"] = "https://json-schema.org/draft/2020-12/schema", ["$id"] = id, ["pattern"] = pattern }.ToJsonString()]).Validator(id);

            Assert.Empty(validator.Validate(JsonValue.Create(sample)));
            Assert.NotEmpty(validator.Validate(JsonValue.Create(sample + "\n")));

            // The divergence of ADR-011 (PoC-07 F-3): .NET's `$` accepts the final newline, so .NET never checks a schema pattern.
            var dotnet = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.ECMAScript, TimeSpan.FromSeconds(1));
            Assert.Matches(dotnet, sample);
            Assert.Equal(pattern.EndsWith('$'), dotnet.IsMatch(sample + "\n"));
        }
    }

    [Fact]
    public void ADR_011_the_catalog_reports_an_unknown_schema()
    {
        Assert.Throws<KeyNotFoundException>(() => SchemaCatalog.Default.Validator("urn:automatrpa:schema:missing:v1"));
        Assert.Throws<ArgumentException>(() => SchemaCatalog.FromTexts(["{}"]));
        Assert.Throws<ArgumentException>(() => SchemaCatalog.FromTexts(["[]"]));
    }
}
