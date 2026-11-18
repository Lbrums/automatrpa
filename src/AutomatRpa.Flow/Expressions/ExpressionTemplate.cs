namespace AutomatRpa.Flow.Expressions;

/// <summary>One expression found in a value: its source between the markers and where it starts.</summary>
/// <param name="Source">The text between <c>${{</c> and <c>}}</c>, without the surrounding spaces.</param>
/// <param name="Offset">0-based position of the source in the value.</param>
public sealed record TemplateExpression(string Source, int Offset);

/// <summary>A text value seen through the marker of ADR-005.</summary>
/// <param name="Expressions">The expressions, in order.</param>
/// <param name="IsWholeExpression">True when the value is exactly one <c>${{ }}</c>: it then has the type of the
/// expression. Otherwise it is text, with each expression interpolated.</param>
/// <param name="Literal">The text with <c>$${{</c> turned into <c>${{</c>; the value itself when there is no
/// expression.</param>
/// <param name="UnclosedAt">0-based position of a <c>${{</c> without its <c>}}</c>, or -1.</param>
public sealed record ExpressionTemplate(IReadOnlyList<TemplateExpression> Expressions, bool IsWholeExpression, string Literal, int UnclosedAt)
{
    private const string Open = "${{";
    private const string Escaped = "$${{";

    /// <summary>Reads <paramref name="value"/>. An expression ends at the first <c>}}</c> outside a string
    /// literal and outside the braces it opened itself, so a map literal such as <c>{'a': {'b': 1}}</c> works.</summary>
    public static ExpressionTemplate Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var expressions = new List<TemplateExpression>();
        var literal = new System.Text.StringBuilder(value.Length);
        var onlyMarker = true;
        var i = 0;
        while (i < value.Length)
        {
            if (string.CompareOrdinal(value, i, Escaped, 0, Escaped.Length) == 0)
            {
                literal.Append(Open);
                onlyMarker = false;
                i += Escaped.Length;
                continue;
            }

            if (string.CompareOrdinal(value, i, Open, 0, Open.Length) != 0)
            {
                literal.Append(value[i]);
                onlyMarker &= char.IsWhiteSpace(value[i]);
                i++;
                continue;
            }

            var end = FindClose(value, i + Open.Length);
            if (end < 0)
            {
                return new ExpressionTemplate(expressions, false, literal.ToString(), i);
            }

            var raw = value[(i + Open.Length)..end];
            var lead = raw.Length - raw.TrimStart().Length;
            expressions.Add(new TemplateExpression(raw.Trim(), i + Open.Length + lead));
            i = end + 2;
        }

        return new ExpressionTemplate(expressions, expressions.Count == 1 && onlyMarker, literal.ToString(), -1);
    }

    private static int FindClose(string value, int from)
    {
        var depth = 0;
        char? quote = null;
        for (var i = from; i < value.Length; i++)
        {
            var c = value[i];
            if (quote is { } q)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == q)
                {
                    quote = null;
                }

                continue;
            }

            switch (c)
            {
                case '\'' or '"':
                    quote = c;
                    break;
                case '{':
                    depth++;
                    break;
                case '}' when depth > 0:
                    depth--;
                    break;
                case '}' when i + 1 < value.Length && value[i + 1] == '}':
                    return i;
            }
        }

        return -1;
    }
}
