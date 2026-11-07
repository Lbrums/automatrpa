using System.Text;
using System.Text.Json;

namespace AutomatRpa.Core.Vault;

/// <summary>The fields of each secret type, as the step contract delivers them (<c>schemas/step-protocol/v1</c>,
/// <c>$defs/credential</c>; Q-ST.6). The vault keeps the value without <c>kind</c>; the agent adds it to the
/// <c>start</c> message.</summary>
internal static class CredentialShape
{
    private static readonly Dictionary<string, (string[] Required, string[] Optional)> Fields = new(StringComparer.Ordinal)
    {
        ["username_password"] = (["username", "password"], []),
        ["token"] = (["token"], []),
        ["certificate"] = (["certificate_pem", "private_key_pem"], ["chain_pem"]),
        ["ssh_key"] = (["private_key"], ["passphrase", "username"]),
        ["oauth_client"] = (["client_id", "client_secret", "token_url"], ["scope"]),
        ["generic"] = (["value"], []),
    };

    /// <summary>The secret types (<c>secrets.type</c>).</summary>
    public static IEnumerable<string> Kinds => Fields.Keys;

    /// <summary>Checks that <paramref name="value"/> is one JSON object holding exactly the fields of
    /// <paramref name="kind"/>, each a string. It reads with <see cref="Utf8JsonReader"/> and never makes a
    /// string of a value, so no copy of the secret is left on the managed heap.</summary>
    /// <returns>Null when the value fits; otherwise the problem, which never holds a value.</returns>
    public static string? Problem(string kind, ReadOnlySpan<byte> value)
    {
        if (!Fields.TryGetValue(kind, out var fields))
        {
            return $"unknown secret type '{kind}'";
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var reader = new Utf8JsonReader(value, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return "the value is not a JSON object";
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                // Field names are not secret.
                var name = reader.GetString()!;
                if (!fields.Required.Contains(name) && !fields.Optional.Contains(name))
                {
                    return $"'{name}' is not a field of the secret type {kind}";
                }

                if (!seen.Add(name))
                {
                    return $"the field '{name}' appears twice";
                }

                if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                {
                    return $"the field '{name}' is not a string";
                }
            }

            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            {
                return "the value is not a single JSON object";
            }
        }
        catch (JsonException)
        {
            return "the value is not valid JSON";
        }
        catch (DecoderFallbackException)
        {
            return "the value is not valid UTF-8";
        }

        var missing = fields.Required.Where(f => !seen.Contains(f)).ToList();
        return missing.Count == 0 ? null : $"missing field(s): {string.Join(", ", missing)}";
    }
}
