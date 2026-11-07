using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutomatRpa.Flow.Yaml;

namespace AutomatRpa.Flow.Json;

/// <summary>Where a JSON value came from: the position of its value, the position of its key when it is a
/// mapping member, and its path as the user writes it (<c>steps[0].retry.max</c>).</summary>
/// <param name="Value">Position of the value.</param>
/// <param name="Key">Position of the key, or the value's position for sequence items and the root.</param>
/// <param name="Path">Dotted path.</param>
public sealed record SourceLocation(SourcePosition Value, SourcePosition Key, string Path);

/// <summary>A restricted YAML document seen as JSON for the structural validator, with a map from each JSON
/// pointer to its <see cref="SourceLocation"/>.
/// <para>Typing (ADR-005): quoted and block scalars are always text. Plain scalars are typed with the YAML 1.2
/// core schema, so <c>no</c> and <c>yes</c> are text and never booleans. Where the schema expects text,
/// <see cref="RetypeAsText"/> turns a plain scalar back into its exact source text (<c>0123</c> stays
/// <c>0123</c>); where the schema expects a number, a text stays a type error.</para></summary>
public sealed partial class YamlJsonDocument
{
    private readonly Dictionary<string, SourceLocation> locations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> plainText = new(StringComparer.Ordinal);

    private YamlJsonDocument(JsonNode? root) => Root = root;

    /// <summary>The document.</summary>
    public JsonNode? Root { get; private set; }

    /// <summary>Converts <paramref name="root"/>.</summary>
    public static YamlJsonDocument From(YamlNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var document = new YamlJsonDocument(null);
        document.Root = document.Convert(root, string.Empty, string.Empty, root.Position);
        return document;
    }

    /// <summary>The location of <paramref name="jsonPointer"/>, or of its nearest ancestor that has one.</summary>
    public SourceLocation Locate(string jsonPointer)
    {
        ArgumentNullException.ThrowIfNull(jsonPointer);
        for (var p = jsonPointer; ; p = p[..p.LastIndexOf('/')])
        {
            if (locations.TryGetValue(p, out var location))
            {
                return location;
            }

            if (p.Length == 0)
            {
                return new SourceLocation(new SourcePosition(1, 1), new SourcePosition(1, 1), string.Empty);
            }
        }
    }

    /// <summary>Whether the value at <paramref name="jsonPointer"/> was a plain scalar in the file.</summary>
    public bool IsPlain(string jsonPointer) => plainText.ContainsKey(jsonPointer);

    /// <summary>The source text of the plain scalar at <paramref name="jsonPointer"/>, or null when the value was
    /// quoted or is not a scalar. Used where a manifest expects text: <c>amount: 1000.00</c> keeps its two zeros.</summary>
    public string? PlainText(string jsonPointer) => plainText.GetValueOrDefault(jsonPointer);

    /// <summary>Replaces the plain scalar at <paramref name="jsonPointer"/> with its source text.</summary>
    /// <returns>False when the value was quoted, is already text or is not there: the type error stands.</returns>
    public bool RetypeAsText(string jsonPointer)
    {
        if (!plainText.TryGetValue(jsonPointer, out var text) || JsonPointer.Find(Root, jsonPointer) is JsonValue { } v && v.GetValueKind() == JsonValueKind.String)
        {
            return false;
        }

        var (parent, token) = JsonPointer.Parent(Root, jsonPointer);
        switch (parent)
        {
            case JsonObject o:
                o[token] = JsonValue.Create(text);
                return true;
            case JsonArray a when int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < a.Count:
                a[i] = JsonValue.Create(text);
                return true;
            default:
                return false;
        }
    }

    private JsonNode? Convert(YamlNode node, string pointer, string path, SourcePosition key)
    {
        locations[pointer] = new SourceLocation(node.Position, key, path);
        switch (node)
        {
            case YamlMapping mapping:
                var o = new JsonObject();
                foreach (var member in mapping.Members)
                {
                    var childPath = path.Length == 0 ? member.Key : $"{path}.{member.Key}";
                    o[member.Key] = Convert(member.Value, $"{pointer}/{JsonPointer.Escape(member.Key)}", childPath, member.KeyPosition);
                }

                return o;
            case YamlSequence sequence:
                var a = new JsonArray();
                for (var i = 0; i < sequence.Items.Count; i++)
                {
                    var item = sequence.Items[i];
                    a.Add(Convert(item, string.Create(CultureInfo.InvariantCulture, $"{pointer}/{i}"),
                        string.Create(CultureInfo.InvariantCulture, $"{path}[{i}]"), item.Position));
                }

                return a;
            case YamlScalar { Plain: false } quoted:
                return JsonValue.Create(quoted.Value);
            case YamlScalar plain:
                plainText[pointer] = plain.Value;
                return Core(plain.Value);
            default:
                throw new ArgumentOutOfRangeException(nameof(node), node.GetType().Name, null);
        }
    }

    /// <summary>The YAML 1.2 core schema for a plain scalar. Values that JSON cannot hold (<c>.inf</c>, an
    /// integer beyond 64 bits) stay text.</summary>
    private static JsonValue? Core(string text)
    {
        switch (text)
        {
            case "" or "~" or "null" or "Null" or "NULL":
                return null;
            case "true" or "True" or "TRUE":
                return JsonValue.Create(true);
            case "false" or "False" or "FALSE":
                return JsonValue.Create(false);
        }

        if (Decimal().IsMatch(text))
        {
            return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? JsonValue.Create(n) : JsonValue.Create(text);
        }

        if (Octal().IsMatch(text) && TryParseBase(text[2..], 8, out var octal))
        {
            return JsonValue.Create(octal);
        }

        if (Hex().IsMatch(text) && long.TryParse(text[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) && hex >= 0)
        {
            return JsonValue.Create(hex);
        }

        if (Float().IsMatch(text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
        {
            return JsonValue.Create(d);
        }

        return JsonValue.Create(text);
    }

    private static bool TryParseBase(string digits, int radix, out long value)
    {
        value = 0;
        foreach (var c in digits)
        {
            if (value > (long.MaxValue - (c - '0')) / radix)
            {
                return false;
            }

            value = (value * radix) + (c - '0');
        }

        return true;
    }

    // Core-schema forms (YAML 1.2.2, section 10.3.2). These are the platform's own rules, not schema
    // patterns, so .NET Regex is fine here; \z anchors avoid the final-newline difference (ADR-011).
    [GeneratedRegex(@"\A[-+]?[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Decimal();

    [GeneratedRegex(@"\A0o[0-7]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Octal();

    [GeneratedRegex(@"\A0x[0-9a-fA-F]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Hex();

    [GeneratedRegex(@"\A[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Float();
}
