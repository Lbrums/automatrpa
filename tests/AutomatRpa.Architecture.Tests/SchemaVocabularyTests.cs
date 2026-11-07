using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutomatRpa.Architecture.Tests;

/// <summary>ADR-011, item 2 (DEC-78): every published schema under schemas/ is draft 2020-12 and uses only the
/// restricted keyword vocabulary, so any validator (or the platform's own, option D) reads it the same way.
/// Also checks that every $ref resolves and that every pattern compiles in .NET's ECMAScript mode, the
/// stand-in for the ECMA-262/.NET common subset.</summary>
public class SchemaVocabularyTests
{
    private const string Draft = "https://json-schema.org/draft/2020-12/schema";

    /// <summary>The vocabulary of ADR-011 (the flow/v1 keywords plus const, maximum, maxItems, minLength and
    /// uniqueItems). `format` is out on purpose.</summary>
    private static readonly HashSet<string> Validation =
    [
        "type", "properties", "required", "additionalProperties", "$ref", "$defs", "pattern", "enum", "items",
        "propertyNames", "oneOf", "minimum", "minItems", "maxLength", "const", "maximum", "maxItems", "minLength",
        "uniqueItems",
    ];

    /// <summary>Identifiers and annotations: they never change what validates.</summary>
    private static readonly HashSet<string> Annotations = ["$schema", "$id", "$comment", "title", "description", "default", "examples"];

    private static IEnumerable<string> SchemaFiles() =>
        Directory.EnumerateFiles(Path.Combine(RepositoryLayout.Root, "schemas"), "*.schema.json", SearchOption.AllDirectories);

    private static Dictionary<string, JsonElement> LoadAll()
    {
        var byId = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var file in SchemaFiles())
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement.Clone();
            byId[root.GetProperty("$id").GetString()!] = root;
        }

        return byId;
    }

    /// <summary>Visits every subschema, with its JSON pointer; keys of properties and $defs are names, not keywords.</summary>
    private static IEnumerable<(string Pointer, JsonElement Schema)> Subschemas(JsonElement schema, string pointer)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        yield return (pointer, schema);
        foreach (var keyword in schema.EnumerateObject())
        {
            var at = $"{pointer}/{keyword.Name}";
            switch (keyword.Name)
            {
                case "properties" or "$defs":
                    foreach (var named in keyword.Value.EnumerateObject())
                    {
                        foreach (var s in Subschemas(named.Value, $"{at}/{named.Name}"))
                        {
                            yield return s;
                        }
                    }

                    break;
                case "oneOf":
                    var i = 0;
                    foreach (var branch in keyword.Value.EnumerateArray())
                    {
                        foreach (var s in Subschemas(branch, $"{at}/{i++}"))
                        {
                            yield return s;
                        }
                    }

                    break;
                case "items" or "additionalProperties" or "propertyNames":
                    foreach (var s in Subschemas(keyword.Value, at))
                    {
                        yield return s;
                    }

                    break;
            }
        }
    }

    [Fact]
    public void ADR_011_published_schemas_exist_and_declare_draft_2020_12()
    {
        var files = SchemaFiles().ToList();
        Assert.NotEmpty(files);
        foreach (var (id, root) in LoadAll())
        {
            Assert.Equal(Draft, root.GetProperty("$schema").GetString());
            Assert.StartsWith("urn:automatrpa:schema:", id, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ADR_011_schemas_use_only_the_restricted_vocabulary()
    {
        var offenders = new List<string>();
        foreach (var (id, root) in LoadAll())
        {
            foreach (var (pointer, schema) in Subschemas(root, "#"))
            {
                offenders.AddRange(schema.EnumerateObject()
                    .Where(k => !Validation.Contains(k.Name) && !Annotations.Contains(k.Name))
                    .Select(k => $"{id}{pointer}/{k.Name}"));
            }
        }

        Assert.True(offenders.Count == 0, $"keywords outside the ADR-011 vocabulary: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void ADR_011_every_reference_resolves()
    {
        var all = LoadAll();
        var broken = new List<string>();
        foreach (var (id, root) in all)
        {
            foreach (var (pointer, schema) in Subschemas(root, "#"))
            {
                if (!schema.TryGetProperty("$ref", out var reference))
                {
                    continue;
                }

                var parts = reference.GetString()!.Split('#', 2);
                var target = parts[0].Length == 0 ? root : all.GetValueOrDefault(parts[0]);
                if (target.ValueKind == JsonValueKind.Undefined || !Resolve(target, parts.Length > 1 ? parts[1] : string.Empty))
                {
                    broken.Add($"{id}{pointer}: {reference.GetString()}");
                }
            }
        }

        Assert.True(broken.Count == 0, $"unresolved $ref: {string.Join(", ", broken)}");
    }

    private static bool Resolve(JsonElement root, string fragment)
    {
        var node = root;
        foreach (var segment in fragment.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(segment.Replace("~1", "/").Replace("~0", "~"), out node))
            {
                return false;
            }
        }

        return true;
    }

    [Fact]
    public void ADR_011_patterns_compile_in_the_ecmascript_subset()
    {
        var invalid = new List<string>();
        foreach (var (id, root) in LoadAll())
        {
            foreach (var (pointer, schema) in Subschemas(root, "#"))
            {
                if (schema.TryGetProperty("pattern", out var pattern))
                {
                    try
                    {
                        _ = new Regex(pattern.GetString()!, RegexOptions.ECMAScript, TimeSpan.FromSeconds(1));
                    }
                    catch (ArgumentException e)
                    {
                        invalid.Add($"{id}{pointer}: {e.Message}");
                    }
                }
            }
        }

        Assert.True(invalid.Count == 0, $"patterns outside the common subset: {string.Join("; ", invalid)}");
    }
}
