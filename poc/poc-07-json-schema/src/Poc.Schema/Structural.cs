using System.Text.Json.Nodes;
using Corvus.Text.Json;
using CorvusSchema = Corvus.Text.Json.Validator.JsonSchema;

namespace Poc.Schema;

/// <summary>A keyword that failed: what the platform needs to write its own message (ADR-011 decision 5).
/// No library text is kept.</summary>
public sealed record Failure(string Keyword, string InstancePointer, string SchemaPointer, JsonNode? SchemaNode, JsonNode? Instance);

/// <summary>The module interface the product would depend on (ADR-011: library behind an interface).</summary>
public interface IStructuralValidator
{
    IReadOnlyList<Failure> Validate(JsonNode instance);
}

/// <summary>Structural validation with Corvus.Text.Json.Validator. A failed <c>oneOf</c> only says "matched
/// no schema" (PoC-02 F-14), so the branch the instance means is chosen (the branch whose required members
/// are all present) and the node is validated against that branch alone, compiled as its own document with
/// the root's <c>$defs</c> (ADR-011 decision 6).</summary>
public sealed class CorvusStructuralValidator : IStructuralValidator
{
    /// <summary>Keywords whose failure is a leaf (an error to report). Wrapper results ("expected to match
    /// the subschema") of <c>$ref</c>, <c>properties</c>, <c>items</c> are dropped.</summary>
    public static readonly HashSet<string> LeafKeywords = ["type", "required", "additionalProperties", "pattern", "enum", "const",
        "minimum", "maximum", "minItems", "maxItems", "minLength", "maxLength", "uniqueItems", "propertyNames", "oneOf"];

    readonly JsonObject _raw;
    readonly CorvusSchema _root;
    readonly string _id;
    readonly Dictionary<string, (CorvusSchema schema, JsonObject raw)> _branches = new(StringComparer.Ordinal);

    public CorvusStructuralValidator(string schemaText)
    {
        _raw = (JsonObject)JsonNode.Parse(schemaText)!;
        _id = (string?)_raw["$id"] ?? "urn:automatrpa:schema";
        _root = CorvusSchema.FromText(schemaText, _id);
    }

    public IReadOnlyList<Failure> Validate(JsonNode instance)
    {
        var found = new List<Failure>();
        Run(_root, _raw, instance, "", found, depth: 0);
        // Keep the deepest failures: drop one whose pointer is a strict prefix of another's.
        return found.Where(f => !found.Any(g => g.InstancePointer.StartsWith(f.InstancePointer + "/", StringComparison.Ordinal)))
            .DistinctBy(f => (f.Keyword, f.InstancePointer, f.SchemaPointer)).ToList();
    }

    void Run(CorvusSchema schema, JsonObject raw, JsonNode? instance, string prefix, List<Failure> found, int depth)
    {
        var text = instance?.ToJsonString() ?? "null";
        using var c = JsonSchemaResultsCollector.Create(JsonSchemaResultsLevel.Detailed, 64);
        if (schema.Validate(text, c)) return;
        foreach (var r in c.EnumerateResults())
        {
            if (r.IsMatch) continue;
            var schemaPtr = r.GetSchemaEvaluationLocationText();
            var docPtr = r.GetDocumentEvaluationLocationText();
            var keyword = schemaPtr.Length == 0 ? "" : Pointers.Unescape(schemaPtr[(schemaPtr.LastIndexOf('/') + 1)..]);
            // additionalProperties reports on the property it refused: point at that property.
            if (keyword != "oneOf" && !LeafKeywords.Contains(keyword))
            {
                if (schemaPtr.Contains("/additionalProperties", StringComparison.Ordinal) && IsFalseSchema(raw, schemaPtr))
                    keyword = "additionalProperties";
                else continue;
            }
            // A failure inside a propertyNames subschema is reported once, as propertyNames.
            if (keyword != "propertyNames" && schemaPtr.Contains("/propertyNames/", StringComparison.Ordinal)) continue;
            var node = Pointers.Find(instance, docPtr);
            var schemaNode = Pointers.Find(raw, schemaPtr);
            if (keyword == "oneOf" && depth < 16 && node is not null && schemaNode is JsonArray branches)
            {
                var chosen = Choose(node, branches);
                if (chosen >= 0)
                {
                    var key = schemaPtr + "/" + chosen;
                    var (bs, braw) = Branch(raw, key, (JsonObject)branches[chosen]!);
                    Run(bs, braw, node, prefix + docPtr, found, depth + 1);
                    continue;
                }
            }
            found.Add(new Failure(keyword, prefix + docPtr, schemaPtr, schemaNode, node));
        }
    }

    static bool IsFalseSchema(JsonObject raw, string schemaPtr)
    {
        var n = Pointers.Find(raw, schemaPtr);
        return n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.False;
    }

    /// <summary>The branch the instance means: the only one whose <c>type</c> fits; else the only one whose
    /// distinguishing <c>required</c> members (those not required by every branch) are present. -1 when the
    /// instance does not say (then the <c>oneOf</c> failure itself is reported).</summary>
    int Choose(JsonNode instance, JsonArray branches)
    {
        var resolved = branches.Select(b => Resolve(b as JsonObject)).ToList();
        var byType = Enumerable.Range(0, resolved.Count).Where(i => TypeFits(resolved[i]?["type"], instance)).ToList();
        if (byType.Count == 1) return byType[0];
        if (instance is not JsonObject obj) return -1;
        var req = resolved.Select(r => (r?["required"] as JsonArray)?.Select(x => (string)x!).ToHashSet() ?? []).ToList();
        var common = req.Aggregate((x, y) => x.Intersect(y).ToHashSet());
        var fits = byType.Where(i => req[i].Except(common).Any() && req[i].Except(common).All(obj.ContainsKey)).ToList();
        return fits.Count == 1 ? fits[0] : -1;
    }

    /// <summary>Follows local <c>$ref</c>s ("#/...") to the schema they name.</summary>
    JsonObject? Resolve(JsonObject? s)
    {
        for (var i = 0; i < 8 && s?["$ref"] is JsonValue r && ((string)r!).StartsWith("#/", StringComparison.Ordinal); i++)
            s = Pointers.Find(_raw, ((string)r!)[1..]) as JsonObject;
        return s;
    }

    static bool TypeFits(JsonNode? type, JsonNode instance)
    {
        if (type is null) return true;
        var kind = instance switch { JsonObject => "object", JsonArray => "array", JsonValue v => v.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.String => "string", System.Text.Json.JsonValueKind.Number => "number",
            System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => "boolean", _ => "null" }, _ => "null" };
        bool Is(string t) => t == kind || (t == "integer" && kind == "number" && instance is JsonValue jv && jv.TryGetValue<long>(out _));
        return type switch { JsonValue v => Is((string)v!), JsonArray a => a.Any(x => Is((string)x!)), _ => true };
    }

    (CorvusSchema, JsonObject) Branch(JsonObject parentRaw, string key, JsonObject branch)
    {
        var cacheKey = parentRaw.GetHashCode() + ":" + key;
        if (_branches.TryGetValue(cacheKey, out var b)) return b;
        var doc = (JsonObject)branch.DeepClone();
        doc["$schema"] = _raw["$schema"]!.DeepClone();
        doc["$defs"] = _raw["$defs"]!.DeepClone();
        var id = $"{_id}-branch-{_branches.Count}";
        doc["$id"] = id;
        var compiled = CorvusSchema.FromText(doc.ToJsonString(), id);
        _branches[cacheKey] = (compiled, doc);
        return (compiled, doc);
    }
}
