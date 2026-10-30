using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Poc.Flow;

/// <summary>Where each JSON value came from, keyed by JSON pointer.</summary>
public sealed class SourceMap
{
    readonly Dictionary<string, (SourceMark Mark, string Path)> map = new();
    public void Add(string pointer, SourceMark mark, string path) => map[pointer] = (mark, path);

    /// <summary>Location of the pointer, or of its nearest ancestor that has one.</summary>
    public (SourceMark Mark, string Path) Find(string pointer)
    {
        for (var p = pointer; ; p = p[..Math.Max(0, p.LastIndexOf('/'))])
        {
            if (map.TryGetValue(p, out var hit)) return hit;
            if (p.Length == 0) return (new SourceMark(1, 1), "");
        }
    }
}

/// <summary>
/// Converts the untyped YAML tree to JSON, typing each scalar by what the schema expects at that
/// point. "no", "0123" or "1e3" never change type by accident (ADR-005, restricted YAML subset).
/// Places where the schema accepts any value (step inputs, parameter defaults) keep text;
/// the semantic validator converts them with the declared type.
/// </summary>
public sealed class SchemaCoercer(JsonObject rootSchema)
{
    /// <summary>For each node where the schema offered alternatives (oneOf), the branch that was chosen.</summary>
    public List<(string Pointer, JsonObject Branch)> Choices { get; } = new();

    static readonly Regex IntPattern = new(@"^-?[0-9]+$", RegexOptions.Compiled);
    static readonly Regex NumberPattern = new(@"^-?[0-9]+(\.[0-9]+)?$", RegexOptions.Compiled);

    public JsonNode? Coerce(YNode node, SourceMap map) => Coerce(node, rootSchema, "", "", map);

    JsonObject Resolve(JsonObject schema)
    {
        while (schema["$ref"] is JsonValue r)
        {
            var name = r.GetValue<string>().Replace("#/$defs/", "");
            schema = (JsonObject)rootSchema["$defs"]![name]!;
        }
        return schema;
    }

    /// <summary>Picks the oneOf branch that fits the node's shape (required keys present for mappings).</summary>
    JsonObject Choose(YNode node, JsonObject schema)
    {
        schema = Resolve(schema);
        if (schema["oneOf"] is not JsonArray options) return schema;
        JsonObject? fallback = null;
        foreach (var o in options)
        {
            var branch = Choose(node, (JsonObject)o!);
            var types = Types(branch);
            var shapeFits = node switch
            {
                YMapping => types.Contains("object"),
                YSequence => types.Contains("array"),
                _ => !types.Contains("object") && !types.Contains("array"),
            };
            if (!shapeFits) continue;
            fallback ??= branch;
            if (node is YMapping m && branch["required"] is JsonArray req
                && req.All(k => m.Entries.Any(e => e.Key.Value == k!.GetValue<string>())))
                return branch;
        }
        return fallback ?? schema;
    }

    static HashSet<string> Types(JsonObject schema) => schema["type"] switch
    {
        JsonValue v => new() { v.GetValue<string>() },
        JsonArray a => a.Select(x => x!.GetValue<string>()).ToHashSet(),
        _ => schema["enum"] is not null || schema["pattern"] is not null ? new() { "string" } : new(),
    };

    JsonNode? Coerce(YNode node, JsonObject schema, string pointer, string path, SourceMap map)
    {
        var hadChoice = Resolve(schema)["oneOf"] is not null;
        schema = Choose(node, schema);
        if (hadChoice && schema["oneOf"] is null) Choices.Add((pointer, schema));
        map.Add(pointer, node.Mark, path);
        switch (node)
        {
            case YMapping m:
            {
                var obj = new JsonObject();
                foreach (var (key, value) in m.Entries)
                {
                    var childSchema = schema["properties"]?[key.Value] as JsonObject
                        ?? schema["additionalProperties"] as JsonObject
                        ?? new JsonObject();
                    var childPath = path.Length == 0 ? key.Value : $"{path}.{key.Value}";
                    obj[key.Value] = Coerce(value, childSchema, $"{pointer}/{Escape(key.Value)}", childPath, map);
                }
                return obj;
            }
            case YSequence s:
            {
                var arr = new JsonArray();
                var itemSchema = schema["items"] as JsonObject ?? new JsonObject();
                for (var i = 0; i < s.Items.Count; i++)
                    arr.Add(Coerce(s.Items[i], itemSchema, $"{pointer}/{i}", $"{path}[{i}]", map));
                return arr;
            }
            case YScalar sc:
                return CoerceScalar(sc, Types(schema));
            default:
                throw new InvalidOperationException();
        }
    }

    static JsonNode? CoerceScalar(YScalar s, HashSet<string> types)
    {
        if (s.Quoted || types.Count == 0) return JsonValue.Create(s.Value);
        if (s.IsNull) return null;
        if (types.Contains("boolean") && s.Value is "true" or "false") return JsonValue.Create(s.Value == "true");
        if (types.Contains("integer") && IntPattern.IsMatch(s.Value) && long.TryParse(s.Value, out var l)) return JsonValue.Create(l);
        if (types.Contains("number") && NumberPattern.IsMatch(s.Value))
            return JsonValue.Create(decimal.Parse(s.Value, CultureInfo.InvariantCulture));
        return JsonValue.Create(s.Value);
    }

    static string Escape(string key) => key.Replace("~", "~0").Replace("/", "~1");
}
