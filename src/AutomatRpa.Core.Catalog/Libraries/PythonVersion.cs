using System.Globalization;
using System.Text.RegularExpressions;

namespace AutomatRpa.Core.Catalog.Libraries;

/// <summary>A Python package version as PEP 440 defines it, compared in PEP 440 order. The catalog keeps exact
/// versions (RF-024); this order is what decides whether a cataloged version satisfies a dependency's
/// specifier (CA-024.7).</summary>
public sealed partial class PythonVersion : IComparable<PythonVersion>, IEquatable<PythonVersion>
{
    private static readonly string[] Operators = ["===", "~=", "==", "!=", "<=", ">=", "<", ">"];

    private PythonVersion(string text, int epoch, int[] release, (int Kind, long Number)? pre, long? post, long? dev, string local)
    {
        Text = text;
        Epoch = epoch;
        Release = release;
        Pre = pre;
        Post = post;
        Dev = dev;
        Local = local;
    }

    /// <summary>The version as written.</summary>
    public string Text { get; }

    /// <summary>The epoch, 0 when absent.</summary>
    public int Epoch { get; }

    /// <summary>The release numbers, as written.</summary>
    public IReadOnlyList<int> Release { get; }

    /// <summary>The pre-release: 0 alpha, 1 beta, 2 release candidate, and its number.</summary>
    public (int Kind, long Number)? Pre { get; }

    /// <summary>The post-release number.</summary>
    public long? Post { get; }

    /// <summary>The development release number.</summary>
    public long? Dev { get; }

    /// <summary>The local label, normalized, or empty.</summary>
    public string Local { get; }

    /// <summary>A pre-release or a development release.</summary>
    public bool IsPrerelease => Pre is not null || Dev is not null;

    /// <summary>The version without its local label.</summary>
    public string Public => Normalized().Split('+')[0];

    // The pattern of PEP 440, appendix B, with its spelling variants.
    [GeneratedRegex(@"^\s*v?(?:(?<epoch>[0-9]+)!)?(?<release>[0-9]+(?:\.[0-9]+)*)(?:[-_.]?(?<pre_l>alpha|a|beta|b|preview|pre|c|rc)[-_.]?(?<pre_n>[0-9]+)?)?(?:(?:-(?<post_n1>[0-9]+))|(?:[-_.]?(?<post_l>post|rev|r)[-_.]?(?<post_n2>[0-9]+)?))?(?:[-_.]?(?<dev>dev)[-_.]?(?<dev_n>[0-9]+)?)?(?:\+(?<local>[a-z0-9]+(?:[-_.][a-z0-9]+)*))?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Pattern();

    /// <summary>Parses a version; null when it is not a PEP 440 version.</summary>
    public static PythonVersion? TryParse(string? text)
    {
        if (text is null || text.Length > 128)
        {
            return null;
        }

        var match = Pattern().Match(text);
        if (!match.Success)
        {
            return null;
        }

        try
        {
            var epoch = match.Groups["epoch"].Success ? int.Parse(match.Groups["epoch"].Value, CultureInfo.InvariantCulture) : 0;
            var release = match.Groups["release"].Value.Split('.').Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            (int, long)? pre = null;
            if (match.Groups["pre_l"].Success)
            {
                var kind = match.Groups["pre_l"].Value.ToLowerInvariant() switch
                {
                    "a" or "alpha" => 0,
                    "b" or "beta" => 1,
                    _ => 2,
                };
                pre = (kind, match.Groups["pre_n"].Success ? long.Parse(match.Groups["pre_n"].Value, CultureInfo.InvariantCulture) : 0);
            }

            long? post = match.Groups["post_n1"].Success ? long.Parse(match.Groups["post_n1"].Value, CultureInfo.InvariantCulture)
                : match.Groups["post_l"].Success ? (match.Groups["post_n2"].Success ? long.Parse(match.Groups["post_n2"].Value, CultureInfo.InvariantCulture) : 0)
                : null;
            long? dev = match.Groups["dev"].Success
                ? (match.Groups["dev_n"].Success ? long.Parse(match.Groups["dev_n"].Value, CultureInfo.InvariantCulture) : 0)
                : null;
            var local = match.Groups["local"].Success ? string.Join('.', match.Groups["local"].Value.ToLowerInvariant().Split('-', '_', '.')) : string.Empty;
            return new PythonVersion(text.Trim(), epoch, release, pre, post, dev, local);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>The normalized spelling of PEP 440.</summary>
    public string Normalized()
    {
        var text = (Epoch != 0 ? Epoch.ToString(CultureInfo.InvariantCulture) + "!" : string.Empty) + string.Join('.', Release);
        if (Pre is { } pre)
        {
            text += (pre.Kind switch { 0 => "a", 1 => "b", _ => "rc" }) + pre.Number.ToString(CultureInfo.InvariantCulture);
        }

        if (Post is { } post)
        {
            text += ".post" + post.ToString(CultureInfo.InvariantCulture);
        }

        if (Dev is { } dev)
        {
            text += ".dev" + dev.ToString(CultureInfo.InvariantCulture);
        }

        return Local.Length > 0 ? text + "+" + Local : text;
    }

    /// <inheritdoc />
    public int CompareTo(PythonVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var order = Epoch.CompareTo(other.Epoch);
        if (order != 0)
        {
            return order;
        }

        for (var i = 0; i < Math.Max(Release.Count, other.Release.Count); i++)
        {
            order = (i < Release.Count ? Release[i] : 0).CompareTo(i < other.Release.Count ? other.Release[i] : 0);
            if (order != 0)
            {
                return order;
            }
        }

        order = PreKey(this).CompareTo(PreKey(other));
        if (order != 0)
        {
            return order;
        }

        order = (Post ?? -1).CompareTo(other.Post ?? -1);
        if (order != 0)
        {
            return order;
        }

        order = (Dev ?? long.MaxValue).CompareTo(other.Dev ?? long.MaxValue);
        return order != 0 ? order : CompareLocal(Local, other.Local);
    }

    // A development release of the release itself sorts before its pre-releases; no pre-release sorts after them.
    private static (int, long) PreKey(PythonVersion version) => version.Pre switch
    {
        { } pre => (pre.Kind, pre.Number),
        null when version.Post is null && version.Dev is not null => (-1, 0),
        _ => (3, 0),
    };

    private static int CompareLocal(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0)
        {
            return left.Length.CompareTo(right.Length);
        }

        var a = left.Split('.');
        var b = right.Split('.');
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var an = long.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out var x);
            var bn = long.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out var y);
            var order = (an, bn) switch
            {
                (true, true) => x.CompareTo(y),
                (true, false) => 1,
                (false, true) => -1,
                _ => string.CompareOrdinal(a[i], b[i]),
            };
            if (order != 0)
            {
                return order;
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    /// <inheritdoc />
    public bool Equals(PythonVersion? other) => other is not null && CompareTo(other) == 0;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is PythonVersion other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Normalized().GetHashCode(StringComparison.Ordinal);

    /// <inheritdoc />
    public override string ToString() => Text;

    /// <summary>Equal in PEP 440 order.</summary>
    public static bool operator ==(PythonVersion? left, PythonVersion? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Not equal in PEP 440 order.</summary>
    public static bool operator !=(PythonVersion? left, PythonVersion? right) => !(left == right);

    /// <summary>Earlier in PEP 440 order.</summary>
    public static bool operator <(PythonVersion? left, PythonVersion? right) => left is null ? right is not null : left.CompareTo(right) < 0;

    /// <summary>Earlier or equal in PEP 440 order.</summary>
    public static bool operator <=(PythonVersion? left, PythonVersion? right) => left is null || left.CompareTo(right) <= 0;

    /// <summary>Later in PEP 440 order.</summary>
    public static bool operator >(PythonVersion? left, PythonVersion? right) => left is not null && left.CompareTo(right) > 0;

    /// <summary>Later or equal in PEP 440 order.</summary>
    public static bool operator >=(PythonVersion? left, PythonVersion? right) => left is null ? right is null : left.CompareTo(right) >= 0;

    /// <summary>Whether this version satisfies a specifier set such as <c>&gt;=1.2,&lt;2</c>; an empty set
    /// accepts every version. Pre-releases are accepted: the catalog holds what an administrator chose.</summary>
    /// <exception cref="FormatException">The specifier set is not PEP 440.</exception>
    public bool Satisfies(string specifiers)
    {
        ArgumentNullException.ThrowIfNull(specifiers);
        foreach (var raw in specifiers.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!SatisfiesOne(raw))
            {
                return false;
            }
        }

        return true;
    }

    private bool SatisfiesOne(string specifier)
    {
        var op = Operators.FirstOrDefault(o => specifier.StartsWith(o, StringComparison.Ordinal))
            ?? throw new FormatException($"'{specifier}' is not a version specifier");
        var operand = specifier[op.Length..].Trim();
        if (op == "===")
        {
            return string.Equals(Text, operand, StringComparison.OrdinalIgnoreCase);
        }

        if (op is "==" or "!=" && operand.EndsWith(".*", StringComparison.Ordinal))
        {
            var prefix = TryParse(operand[..^2]) ?? throw new FormatException($"'{specifier}' is not a version specifier");
            var matches = Epoch == prefix.Epoch && PrefixMatches(prefix);
            return op == "==" ? matches : !matches;
        }

        var other = TryParse(operand) ?? throw new FormatException($"'{specifier}' is not a version specifier");
        var self = other.Local.Length == 0 && Local.Length > 0 ? TryParse(Public)! : this;
        switch (op)
        {
            case "==":
                return self.CompareTo(other) == 0;
            case "!=":
                return self.CompareTo(other) != 0;
            case "<=":
                return self.CompareTo(other) <= 0;
            case ">=":
                return self.CompareTo(other) >= 0;
            case "<":
                // <V excludes the pre-releases of V itself unless V is one.
                return self.CompareTo(other) < 0 && (other.IsPrerelease || !self.IsPrerelease || !SameRelease(self, other));
            case ">":
                // >V excludes the post-releases of V unless V is one.
                return self.CompareTo(other) > 0 && (other.Post is not null || self.Post is null || !SameRelease(self, other));
            default:
                // ~=V: >=V and the same release prefix without its last number.
                if (other.Release.Count < 2)
                {
                    throw new FormatException($"'{specifier}' needs at least two release numbers");
                }

                var prefixVersion = TryParse(string.Join('.', other.Release.Take(other.Release.Count - 1)))!;
                return self.CompareTo(other) >= 0 && self.Epoch == other.Epoch && PrefixMatches(prefixVersion);
        }
    }

    private bool PrefixMatches(PythonVersion prefix)
    {
        for (var i = 0; i < prefix.Release.Count; i++)
        {
            if ((i < Release.Count ? Release[i] : 0) != prefix.Release[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameRelease(PythonVersion a, PythonVersion b) =>
        a.Epoch == b.Epoch && Enumerable.Range(0, Math.Max(a.Release.Count, b.Release.Count))
            .All(i => (i < a.Release.Count ? a.Release[i] : 0) == (i < b.Release.Count ? b.Release[i] : 0));
}
