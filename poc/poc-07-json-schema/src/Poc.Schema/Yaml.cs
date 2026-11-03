using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Poc.Schema;

/// <summary>Where a JSON value came from in the YAML file: line and column of its value, and the dotted path
/// shown to the user (<c>steps[0].retry.max</c>).</summary>
public sealed record SourcePoint(int Line, int Column, string Path);

/// <summary>A YAML document read as JSON for the structural validator, with a source map from JSON pointer to
/// position. Plain scalars are typed with the YAML 1.2 core schema; <see cref="Retype"/> lets the validator
/// turn a plain scalar back into text where the schema expects a string (schema-guided typing, ADR-005).
/// The restricted-YAML rules of ADR-005 (no anchors, tags, merge keys...) are out of scope here: PoC-02
/// covered them and they run before the schema.</summary>
public sealed class YamlJson
{
    public JsonNode Root { get; private set; } = null!;
    public Dictionary<string, SourcePoint> Map { get; } = new(StringComparer.Ordinal);
    /// <summary>Plain (unquoted) scalars by pointer, with their source text.</summary>
    readonly Dictionary<string, string> _plain = new(StringComparer.Ordinal);

    static readonly Regex Int = new(@"^([-+]?[0-9]+|0o[0-7]+|0x[0-9a-fA-F]+)$", RegexOptions.CultureInvariant);
    static readonly Regex Float = new(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$", RegexOptions.CultureInvariant);

    public static YamlJson Load(string text)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        var y = new YamlJson();
        y.Root = stream.Documents.Count == 0 ? new JsonObject() : y.Convert(stream.Documents[0].RootNode, "", "")!;
        return y;
    }

    JsonNode? Convert(YamlNode node, string pointer, string path)
    {
        Map[pointer] = new SourcePoint((int)node.Start.Line, (int)node.Start.Column, path);
        switch (node)
        {
            case YamlMappingNode m:
            {
                var o = new JsonObject();
                foreach (var (k, v) in m.Children)
                {
                    var key = ((YamlScalarNode)k).Value ?? "";
                    var p = pointer + "/" + key.Replace("~", "~0").Replace("/", "~1");
                    o[key] = Convert(v, p, path.Length == 0 ? key : path + "." + key);
                }
                return o;
            }
            case YamlSequenceNode s:
            {
                var a = new JsonArray();
                var i = 0;
                foreach (var c in s.Children) { a.Add(Convert(c, pointer + "/" + i, path + "[" + i + "]")); i++; }
                return a;
            }
            case YamlScalarNode sc:
            {
                var v = sc.Value ?? "";
                if (sc.Style is not ScalarStyle.Plain) return JsonValue.Create(v);
                _plain[pointer] = v;
                return Plain(v);
            }
            default: return null;
        }
    }

    /// <summary>YAML 1.2 core schema: <c>no</c>, <c>yes</c>, <c>on</c> are text (the "Norway problem" of 1.1).</summary>
    static JsonNode? Plain(string v)
    {
        if (v is "" or "~" or "null" or "Null" or "NULL") return null;
        if (v is "true" or "True" or "TRUE") return JsonValue.Create(true);
        if (v is "false" or "False" or "FALSE") return JsonValue.Create(false);
        if (Int.IsMatch(v))
        {
            if (v.StartsWith("0x")) return JsonValue.Create(long.Parse(v[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            if (v.StartsWith("0o")) return JsonValue.Create(System.Convert.ToInt64(v[2..], 8));
            if (long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
        }
        if (Float.IsMatch(v)) return JsonValue.Create(double.Parse(v, CultureInfo.InvariantCulture));
        return JsonValue.Create(v);
    }

    /// <summary>Turns the plain scalar at <paramref name="pointer"/> into its source text. False when the
    /// value was quoted or is already a string, so the type error stands.</summary>
    public bool Retype(string pointer)
    {
        if (!_plain.TryGetValue(pointer, out var text)) return false;
        var node = Pointers.Find(Root, pointer, out var parent, out var key);
        if (node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String) return false;
        if (parent is JsonObject o) o[key!] = JsonValue.Create(text);
        else if (parent is JsonArray a) a[int.Parse(key!, CultureInfo.InvariantCulture)] = JsonValue.Create(text);
        else return false;
        return true;
    }

    /// <summary>Nearest mapped position: the pointer itself, else its closest ancestor.</summary>
    public SourcePoint Find(string pointer)
    {
        for (var p = pointer; ; p = p[..p.LastIndexOf('/')])
        {
            if (Map.TryGetValue(p, out var sp)) return sp;
            if (p.Length == 0) return new SourcePoint(1, 1, "");
        }
    }
}

public static class Pointers
{
    public static string Unescape(string token) => token.Replace("~1", "/").Replace("~0", "~");

    /// <summary>Resolves an RFC 6901 pointer; also returns the parent and the last token.</summary>
    public static JsonNode? Find(JsonNode? root, string pointer, out JsonNode? parent, out string? key)
    {
        parent = null; key = null;
        var node = root;
        if (pointer.Length == 0) return node;
        foreach (var raw in pointer[1..].Split('/'))
        {
            var t = Unescape(raw);
            parent = node; key = t;
            node = node switch
            {
                JsonObject o => o.TryGetPropertyValue(t, out var c) ? c : null,
                JsonArray a when int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < a.Count => a[i],
                _ => null,
            };
            if (node is null && parent is not JsonObject) return null;
        }
        return node;
    }

    public static JsonNode? Find(JsonNode? root, string pointer) => Find(root, pointer, out _, out _);
}
