using System.Globalization;
using System.Text.Json.Nodes;

namespace AutomatRpa.Flow.Json;

/// <summary>RFC 6901 JSON pointers over <see cref="JsonNode"/>.</summary>
public static class JsonPointer
{
    /// <summary>Escapes one token.</summary>
    public static string Escape(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    }

    /// <summary>Unescapes one token.</summary>
    public static string Unescape(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
    }

    /// <summary>The tokens of <paramref name="jsonPointer"/>, unescaped; none for the root.</summary>
    public static IReadOnlyList<string> Tokens(string jsonPointer)
    {
        ArgumentNullException.ThrowIfNull(jsonPointer);
        return jsonPointer.Length == 0 ? [] : jsonPointer[1..].Split('/').Select(Unescape).ToList();
    }

    /// <summary>The node at <paramref name="jsonPointer"/>, or null when there is none (or it is JSON null).</summary>
    public static JsonNode? Find(JsonNode? root, string jsonPointer)
    {
        var node = root;
        foreach (var token in Tokens(jsonPointer))
        {
            node = Child(node, token);
            if (node is null)
            {
                return null;
            }
        }

        return node;
    }

    /// <summary>The parent of the node at <paramref name="jsonPointer"/> and the last token.</summary>
    public static (JsonNode? Parent, string Token) Parent(JsonNode? root, string jsonPointer)
    {
        var tokens = Tokens(jsonPointer);
        if (tokens.Count == 0)
        {
            return (null, string.Empty);
        }

        var parent = root;
        for (var i = 0; i < tokens.Count - 1 && parent is not null; i++)
        {
            parent = Child(parent, tokens[i]);
        }

        return (parent, tokens[^1]);
    }

    private static JsonNode? Child(JsonNode? node, string token) => node switch
    {
        JsonObject o => o.TryGetPropertyValue(token, out var child) ? child : null,
        JsonArray a when int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < a.Count => a[i],
        _ => null,
    };
}
