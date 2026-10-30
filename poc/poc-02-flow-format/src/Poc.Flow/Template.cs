namespace Poc.Flow;

/// <summary>
/// The ${{ }} marking of ADR-005. A value that is one whole ${{ expr }} keeps the expression's
/// type; text with ${{ }} inside is interpolation and yields text; $${{ writes a literal ${{.
/// </summary>
public sealed record Template(bool Whole, IReadOnlyList<(string Expression, int Offset)> Parts, string? Error)
{
    public static Template Parse(string s)
    {
        var parts = new List<(string, int)>();
        var i = 0;
        while (true)
        {
            var start = s.IndexOf("${{", i, StringComparison.Ordinal);
            if (start < 0) break;
            if (start > 0 && s[start - 1] == '$') { i = start + 3; continue; }
            var end = FindClose(s, start + 3);
            if (end < 0) return new Template(false, parts, $"'${{{{' at offset {start} has no matching '}}}}'");
            parts.Add((s[(start + 3)..end], start + 3));
            i = end + 2;
        }
        var trimmed = s.Trim();
        var whole = parts.Count == 1 && trimmed.StartsWith("${{", StringComparison.Ordinal) && trimmed.EndsWith("}}", StringComparison.Ordinal)
                    && trimmed.Length == parts[0].Item1.Length + 5;
        return new Template(whole, parts, null);
    }

    /// <summary>The text of a value without expressions, with $${{ unescaped.</summary>
    public static string Literal(string s) => s.Replace("$${{", "${{", StringComparison.Ordinal);

    /// <summary>First "}}" outside string literals and balanced braces of the expression itself.</summary>
    static int FindClose(string s, int from)
    {
        var depth = 0;
        for (var i = from; i < s.Length; i++)
        {
            var c = s[i];
            if (c is '\'' or '"')
            {
                for (i++; i < s.Length && s[i] != c; i++)
                    if (s[i] == '\\') i++;
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}')
            {
                if (depth == 0 && i + 1 < s.Length && s[i + 1] == '}') return i;
                depth--;
            }
        }
        return -1;
    }
}
