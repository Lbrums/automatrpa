using System.Globalization;
using System.Text.Json.Nodes;

namespace Poc.Flow;

/// <summary>The data types of RF-004: string, int, decimal, bool, datetime, list, object, table, artifact.</summary>
public sealed record TypeRef(string Kind, TypeRef? Items = null, IReadOnlyDictionary<string, TypeRef>? Fields = null)
{
    public static readonly TypeRef String = new("string");
    public static readonly TypeRef Int = new("int");
    public static readonly TypeRef Decimal = new("decimal");
    public static readonly TypeRef Bool = new("bool");
    public static readonly TypeRef DateTime = new("datetime");
    public static readonly TypeRef AnyObject = new("object");
    /// <summary>Type known only at run time (CEL dyn).</summary>
    public static readonly TypeRef Dyn = new("dyn");

    static readonly HashSet<string> Scalars = ["string", "int", "decimal", "bool", "datetime", "object", "table", "artifact"];

    public static TypeRef ListOf(TypeRef t) => new("list", t);
    public static TypeRef ObjectOf(IReadOnlyDictionary<string, TypeRef> f) => new("object", null, f);

    /// <summary>Parses "int", "list&lt;decimal&gt;", or the manifest form {"type": "list", "items": {...}}.</summary>
    public static TypeRef Parse(JsonNode? node)
    {
        switch (node)
        {
            case JsonValue v:
            {
                var s = v.GetValue<string>();
                if (s.StartsWith("list<", StringComparison.Ordinal) && s.EndsWith('>')) return ListOf(Parse(JsonValue.Create(s[5..^1])));
                if (!Scalars.Contains(s)) throw new FormatException($"unknown type '{s}'");
                return new TypeRef(s);
            }
            case JsonObject o:
            {
                var kind = o["type"]!.GetValue<string>();
                if (kind == "list") return ListOf(Parse(o["items"]));
                if (kind == "object" && o["fields"] is JsonObject f)
                    return ObjectOf(f.ToDictionary(e => e.Key, e => Parse(e.Value)));
                return Parse(JsonValue.Create(kind));
            }
            default:
                throw new FormatException("missing type");
        }
    }

    public override string ToString() => Kind switch
    {
        "list" => $"list<{Items}>",
        "object" when Fields is not null => "object{" + string.Join(", ", Fields.Select(f => $"{f.Key}: {f.Value}")) + "}",
        _ => Kind,
    };

    /// <summary>
    /// Whether a value of type <paramref name="actual"/> can be passed where this type is expected.
    /// dyn is accepted and checked at run time; there is no implicit int to decimal conversion.
    /// </summary>
    public bool Accepts(TypeRef actual)
    {
        if (Kind == "dyn" || actual.Kind == "dyn") return true;
        if (Kind != actual.Kind) return false;
        return Kind switch
        {
            "list" => Items!.Accepts(actual.Items!),
            "object" when Fields is null => true,
            "object" when actual.Fields is null => true,
            "object" => Fields!.All(f => actual.Fields!.TryGetValue(f.Key, out var a) && f.Value.Accepts(a)),
            _ => true,
        };
    }

    /// <summary>Checks a literal (text leaves, as loaded) against this type. Returns null when it fits.</summary>
    public string? CheckLiteral(JsonNode? node)
    {
        switch (Kind)
        {
            case "dyn":
                return null;
            case "list":
                if (node is not JsonArray a) return $"expected a list of {Items}";
                return a.Select(Items!.CheckLiteral).FirstOrDefault(e => e is not null);
            case "object":
                if (node is not JsonObject o) return "expected an object";
                if (Fields is null) return null;
                foreach (var e in o)
                {
                    if (!Fields.TryGetValue(e.Key, out var ft)) return $"unknown field '{e.Key}'";
                    if (ft.CheckLiteral(e.Value) is { } err) return $"{e.Key}: {err}";
                }
                return null;
            case "table":
            case "artifact":
                return $"a {Kind} cannot be written as a literal; use an expression";
        }
        if (node is not JsonValue v) return $"expected {Kind}";
        var text = v.TryGetValue<string>(out var s) ? s : v.ToJsonString();
        return Kind switch
        {
            "string" => null,
            "int" => long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) ? null : $"'{text}' is not an int",
            "decimal" => decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _) ? null : $"'{text}' is not a decimal",
            "bool" => text is "true" or "false" ? null : $"'{text}' is not a bool (use true or false)",
            "datetime" => DateTimeOffset.TryParseExact(text, ["yyyy-MM-ddTHH:mm:ssK", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                          && (text.EndsWith('Z') || text.Length > 6 && text[^6] is '+' or '-')
                ? null : $"'{text}' is not a datetime with offset (ISO 8601, e.g. 2026-10-30T09:00:00-03:00)",
            _ => $"unsupported type {Kind}",
        };
    }
}
