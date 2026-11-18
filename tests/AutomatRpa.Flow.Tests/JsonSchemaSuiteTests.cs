using System.Text.Json.Nodes;
using AutomatRpa.Flow.Schemas;

namespace AutomatRpa.Flow.Tests;

/// <summary>ADR-011, decision 4: the official JSON-Schema-Test-Suite, draft 2020-12, for the keywords of the
/// restricted vocabulary, run through the platform's validator interface. Any failure blocks an update of the
/// validation library.</summary>
public class JsonSchemaSuiteTests
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "JsonSchemaTestSuite");

    /// <summary>The ADR-011 vocabulary (the same list as SchemaVocabularyTests) and the annotations.</summary>
    private static readonly HashSet<string> Vocabulary =
    [
        "type", "properties", "required", "additionalProperties", "$ref", "$defs", "pattern", "enum", "items", "propertyNames", "oneOf",
        "minimum", "minItems", "maxLength", "const", "maximum", "maxItems", "minLength", "uniqueItems",
        "$schema", "$id", "$comment", "title", "description", "default", "examples",
    ];

    public static TheoryData<string> Files() =>
        [.. Directory.GetFiles(Root, "*.json").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    /// <summary>Whether every keyword of <paramref name="schema"/> is in the vocabulary; names under
    /// <c>properties</c> and <c>$defs</c> are names, not keywords.</summary>
    private static bool InVocabulary(JsonNode? schema)
    {
        if (schema is not JsonObject o)
        {
            return schema is not JsonArray a || a.All(InVocabulary);
        }

        foreach (var (key, value) in o)
        {
            if (!Vocabulary.Contains(key))
            {
                return false;
            }

            var ok = key switch
            {
                "properties" or "$defs" => value is JsonObject named && named.All(n => InVocabulary(n.Value)),
                "items" or "additionalProperties" or "propertyNames" => InVocabulary(value),
                "oneOf" => value is JsonArray branches && branches.All(InVocabulary),
                _ => true,
            };
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void ADR_011_the_validator_passes_the_official_suite_for_the_vocabulary(string file)
    {
        var cases = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, file)))!.AsArray();
        var run = 0;
        var failures = new List<string>();
        for (var i = 0; i < cases.Count; i++)
        {
            var schema = cases[i]!["schema"];
            if (schema is not JsonObject || !InVocabulary(schema) || schema.ToJsonString().Contains("localhost:1234", StringComparison.Ordinal))
            {
                continue;
            }

            var document = (JsonObject)schema.DeepClone();
            document["$id"] ??= $"urn:automatrpa:test:suite:{Path.GetFileNameWithoutExtension(file)}:{i}";
            var catalog = SchemaCatalog.FromTexts([document.ToJsonString()]);
            var validator = catalog.Validator((string)document["$id"]!);
            foreach (var test in cases[i]!["tests"]!.AsArray())
            {
                run++;
                var valid = validator.Validate(test!["data"]?.DeepClone()).Count == 0;
                if (valid != (bool)test["valid"]!)
                {
                    failures.Add($"{cases[i]!["description"]} / {test["description"]}");
                }
            }
        }

        Assert.True(failures.Count == 0, $"{file}: {string.Join("; ", failures)}");
        Assert.True(run > 0 || file is "defs.json", $"{file}: no case uses only the vocabulary");
    }

    [Fact]
    public void ADR_011_the_vendored_suite_is_the_recorded_commit()
    {
        Assert.Contains("ed0ebd31d0a83fd79e99a32aa0c884b966ada057", File.ReadAllText(Path.Combine(Root, "README.md")), StringComparison.Ordinal);
        Assert.Equal(19, Files().Count);
    }
}
