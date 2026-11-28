using System.Text.RegularExpressions;

namespace AutomatRpa.Core.Catalog.Libraries;

/// <summary>One <c>Requires-Dist</c> line of a wheel (PEP 508): a name, optional extras, a version specifier set
/// and an optional environment marker. Direct URL references are refused: a dependency comes only from the
/// catalog (RF-024).</summary>
/// <param name="Name">The normalized name (PEP 503).</param>
/// <param name="Specifiers">The specifier set, such as <c>&gt;=1.2,&lt;2</c>, or empty.</param>
/// <param name="Marker">The environment marker, or empty.</param>
public sealed partial record Requirement(string Name, string Specifiers, string Marker)
{
    [GeneratedRegex(@"^\s*(?<name>[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?)\s*(?:\[(?<extras>[^\]]*)\])?\s*(?<spec>\(?\s*(?:(?:===|~=|==|!=|<=|>=|<|>)\s*[A-Za-z0-9.*+!_-]+\s*,?\s*)*\)?)\s*$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Pattern();

    [GeneratedRegex(@"[-_.]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Separators();

    /// <summary>The PEP 503 normalized form of a project name.</summary>
    public static string Normalize(string name) => Separators().Replace(name, "-").ToLowerInvariant();

    /// <summary>Parses a requirement line.</summary>
    /// <exception cref="FormatException">Not PEP 508, or a direct URL reference.</exception>
    public static Requirement Parse(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var cut = line.IndexOf(';', StringComparison.Ordinal);
        var head = cut < 0 ? line : line[..cut];
        var marker = cut < 0 ? string.Empty : line[(cut + 1)..].Trim();
        if (head.Contains('@', StringComparison.Ordinal))
        {
            throw new FormatException($"'{line.Trim()}' points to a URL: catalog dependencies come only from the catalog");
        }

        var match = Pattern().Match(head);
        if (!match.Success)
        {
            throw new FormatException($"'{line.Trim()}' is not a PEP 508 requirement");
        }

        var spec = match.Groups["spec"].Value.Trim().TrimStart('(').TrimEnd(')');
        spec = string.Join(',', spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(s => Regex.Replace(s, @"\s+", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(1))));
        if (marker.Length > 0)
        {
            // Parsed once here so that a broken marker fails the approval, not a later evaluation.
            _ = MarkerExpression.Parse(marker);
        }

        return new Requirement(Normalize(match.Groups["name"].Value), spec, marker);
    }

    /// <summary>Whether this requirement applies in an environment (its marker is true there).</summary>
    public bool AppliesTo(IReadOnlyDictionary<string, string> environment) =>
        Marker.Length == 0 || MarkerExpression.Parse(Marker).Evaluate(environment);

    /// <summary>The marker environment of a Windows x64 CPython interpreter of the given version, the only target
    /// of the agents (DEC-45). <c>extra</c> is empty: the catalog installs no optional extras.</summary>
    public static IReadOnlyDictionary<string, string> WindowsEnvironment(string pythonVersion)
    {
        ArgumentNullException.ThrowIfNull(pythonVersion);
        var parts = pythonVersion.Split('.');
        var full = parts.Length >= 3 ? pythonVersion : string.Join('.', parts.Concat(Enumerable.Repeat("0", 3 - parts.Length)));
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["os_name"] = "nt",
            ["sys_platform"] = "win32",
            ["platform_system"] = "Windows",
            ["platform_machine"] = "AMD64",
            ["platform_python_implementation"] = "CPython",
            ["implementation_name"] = "cpython",
            ["platform_release"] = string.Empty,
            ["platform_version"] = string.Empty,
            ["python_version"] = string.Join('.', parts.Take(2)),
            ["python_full_version"] = full,
            ["implementation_version"] = full,
            ["extra"] = string.Empty,
        };
    }
}

/// <summary>A PEP 508 environment marker, parsed into a tree.</summary>
public abstract class MarkerExpression
{
    private static readonly HashSet<string> Variables =
    [
        "os_name", "sys_platform", "platform_system", "platform_machine", "platform_python_implementation", "implementation_name",
        "platform_release", "platform_version", "python_version", "python_full_version", "implementation_version", "extra",
        "os.name", "sys.platform", "platform.version", "platform.machine", "platform.python_implementation", "python_implementation",
    ];

    /// <summary>Evaluates the marker in an environment.</summary>
    public abstract bool Evaluate(IReadOnlyDictionary<string, string> environment);

    /// <summary>Parses a marker.</summary>
    /// <exception cref="FormatException">Not a PEP 508 marker.</exception>
    public static MarkerExpression Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 4096)
        {
            throw new FormatException("the marker is too long");
        }

        var tokens = Tokenize(text);
        var position = 0;
        var expression = Or(tokens, ref position, 0);
        return position == tokens.Count ? expression : throw new FormatException($"unexpected '{tokens[position]}' in the marker '{text}'");
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c is '(' or ')')
            {
                tokens.Add(c.ToString());
                i++;
            }
            else if (c is '\'' or '"')
            {
                var end = text.IndexOf(c, i + 1);
                if (end < 0)
                {
                    throw new FormatException("a string in the marker is not closed");
                }

                tokens.Add(text[i..(end + 1)]);
                i = end + 1;
            }
            else if ("<>=!~".Contains(c, StringComparison.Ordinal))
            {
                var start = i;
                while (i < text.Length && "<>=!~".Contains(text[i], StringComparison.Ordinal))
                {
                    i++;
                }

                tokens.Add(text[start..i]);
            }
            else if (char.IsAsciiLetterOrDigit(c) || c is '_' or '.')
            {
                var start = i;
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '_' or '.'))
                {
                    i++;
                }

                tokens.Add(text[start..i]);
            }
            else
            {
                throw new FormatException($"unexpected '{c}' in the marker");
            }
        }

        return tokens;
    }

    private static MarkerExpression Or(List<string> tokens, ref int position, int depth)
    {
        var left = And(tokens, ref position, depth);
        while (position < tokens.Count && tokens[position] == "or")
        {
            position++;
            left = new Binary(left, And(tokens, ref position, depth), or: true);
        }

        return left;
    }

    private static MarkerExpression And(List<string> tokens, ref int position, int depth)
    {
        var left = Atom(tokens, ref position, depth);
        while (position < tokens.Count && tokens[position] == "and")
        {
            position++;
            left = new Binary(left, Atom(tokens, ref position, depth), or: false);
        }

        return left;
    }

    private static MarkerExpression Atom(List<string> tokens, ref int position, int depth)
    {
        if (depth > 32)
        {
            throw new FormatException("the marker nests too deep");
        }

        if (position < tokens.Count && tokens[position] == "(")
        {
            position++;
            var inner = Or(tokens, ref position, depth + 1);
            if (position >= tokens.Count || tokens[position] != ")")
            {
                throw new FormatException("a parenthesis in the marker is not closed");
            }

            position++;
            return inner;
        }

        var left = Value(tokens, ref position);
        string op;
        if (position < tokens.Count && tokens[position] == "not" && position + 1 < tokens.Count && tokens[position + 1] == "in")
        {
            op = "not in";
            position += 2;
        }
        else if (position < tokens.Count && (tokens[position] is "in" or "==" or "!=" or "<=" or ">=" or "<" or ">" or "~=" or "==="))
        {
            op = tokens[position++];
        }
        else
        {
            throw new FormatException("a comparison in the marker has no operator");
        }

        return new Comparison(left, op, Value(tokens, ref position));
    }

    private static (bool Variable, string Text) Value(List<string> tokens, ref int position)
    {
        if (position >= tokens.Count)
        {
            throw new FormatException("the marker ends too early");
        }

        var token = tokens[position++];
        if (token[0] is '\'' or '"')
        {
            return (false, token[1..^1]);
        }

        return Variables.Contains(token) ? (true, token.Replace('.', '_')) : throw new FormatException($"'{token}' is not a marker variable");
    }

    private sealed class Binary(MarkerExpression left, MarkerExpression right, bool or) : MarkerExpression
    {
        public override bool Evaluate(IReadOnlyDictionary<string, string> environment) =>
            or ? left.Evaluate(environment) || right.Evaluate(environment) : left.Evaluate(environment) && right.Evaluate(environment);
    }

    private sealed class Comparison((bool Variable, string Text) left, string op, (bool Variable, string Text) right) : MarkerExpression
    {
        public override bool Evaluate(IReadOnlyDictionary<string, string> environment)
        {
            var a = Resolve(left, environment);
            var b = Resolve(right, environment);
            switch (op)
            {
                case "in":
                    return b.Contains(a, StringComparison.Ordinal);
                case "not in":
                    return !b.Contains(a, StringComparison.Ordinal);
                case "===":
                    return a == b;
            }

            // Versions compare by PEP 440 when both sides are versions; otherwise only equality is meaningful.
            if (PythonVersion.TryParse(a) is { } version && PythonVersion.TryParse(b) is not null)
            {
                try
                {
                    return version.Satisfies(op + b);
                }
                catch (FormatException)
                {
                    return false;
                }
            }

            return op switch
            {
                "==" => a == b,
                "!=" => a != b,
                _ => false,
            };
        }

        private static string Resolve((bool Variable, string Text) value, IReadOnlyDictionary<string, string> environment) =>
            !value.Variable ? value.Text
            : environment.TryGetValue(value.Text, out var known) ? known
            : value.Text == "python_implementation" && environment.TryGetValue("platform_python_implementation", out var implementation) ? implementation
            : string.Empty;
    }
}
