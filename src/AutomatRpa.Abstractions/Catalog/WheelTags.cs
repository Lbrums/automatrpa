namespace AutomatRpa.Abstractions.Catalog;

/// <summary>The compatibility tags of a wheel's file name (PEP 427, PEP 425) and whether a CPython interpreter of
/// the agents, on Windows x64, can import it. The catalog keeps one wheel per version (DEC-128), so a wheel built
/// for another interpreter (another CPython version, the free-threaded build, PyPy) would install and then fail at
/// import inside the step (Windows validation, finding V-7).</summary>
public static class WheelTags
{
    /// <summary>Whether the wheel named <paramref name="fileName"/> installs on CPython
    /// <paramref name="pythonVersion"/> (<c>major.minor</c>) on Windows x64: a platform of <c>any</c> or
    /// <c>win_amd64</c>, and one of the tag pairs <c>py3</c>/<c>py3y</c> (y up to the minor) with <c>none</c>, the
    /// exact <c>cp3y</c> with <c>none</c> or <c>cp3y</c>, or <c>cp3y</c> (y up to the minor) with <c>abi3</c>.</summary>
    /// <returns>False for a name that is not a wheel's or a version that is not <c>3.y</c>.</returns>
    public static bool Fits(string fileName, string pythonVersion)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(pythonVersion);
        if (Parse(fileName) is not { } tags || Minor(pythonVersion) is not { } minor)
        {
            return false;
        }

        if (!tags.Platforms.Any(p => p is "any" or "win_amd64"))
        {
            return false;
        }

        var exact = $"cp3{minor}";
        foreach (var python in tags.Pythons)
        {
            var pure = python == "py3" || (python.StartsWith("py3", StringComparison.Ordinal) && Below(python[3..], minor));
            var cpython = python.StartsWith("cp3", StringComparison.Ordinal) && Below(python[3..], minor);
            foreach (var abi in tags.Abis)
            {
                if ((abi == "none" && (pure || python == exact)) || (abi == exact && python == exact) || (abi == "abi3" && cpython))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>How well a fitting wheel suits: an interpreter-specific build first, then the stable ABI with the
    /// newest base, then a pure wheel.</summary>
    public static int Preference(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        if (Parse(fileName) is not { } tags)
        {
            return int.MinValue;
        }

        if (tags.Abis.Any(a => a.StartsWith("cp3", StringComparison.Ordinal)))
        {
            return 1000;
        }

        if (tags.Abis.Contains("abi3"))
        {
            return 500 + tags.Pythons.Where(p => p.StartsWith("cp3", StringComparison.Ordinal)).Select(p => int.TryParse(p[3..], out var y) ? y : 0).DefaultIfEmpty(0).Max();
        }

        return 0;
    }

    /// <summary>The python, ABI and platform tag sets of a wheel file name, or null when it is not one.</summary>
    public static (IReadOnlyList<string> Pythons, IReadOnlyList<string> Abis, IReadOnlyList<string> Platforms)? Parse(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        if (!fileName.EndsWith(".whl", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = fileName[..^4].Split('-');
        if (parts.Length is not (5 or 6))
        {
            return null;
        }

        return (parts[^3].Split('.'), parts[^2].Split('.'), parts[^1].Split('.'));
    }

    private static int? Minor(string version)
    {
        var parts = version.Split('.');
        return parts.Length >= 2 && parts[0] == "3" && int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minor) ? minor : null;
    }

    private static bool Below(string digits, int minor) =>
        digits.Length > 0 && digits.All(char.IsAsciiDigit) && int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) <= minor;
}
