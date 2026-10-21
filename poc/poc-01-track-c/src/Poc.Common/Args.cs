namespace Automatos.Poc.Common;

// Minimal "--name value" / "--flag" parser for the PoC executables.
public sealed class Args
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Positional { get; }

    public Args(string[] argv)
    {
        var positional = new List<string>();
        for (var i = 0; i < argv.Length; i++)
        {
            var a = argv[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var name = a[2..];
                var eq = name.IndexOf('=');
                if (eq >= 0) _values[name[..eq]] = name[(eq + 1)..];
                else if (i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal)) _values[name] = argv[++i];
                else _values[name] = "true";
            }
            else positional.Add(a);
        }
        Positional = positional;
    }

    public string? Get(string name) => _values.TryGetValue(name, out var v) ? v : null;
    public string Get(string name, string def) => Get(name) ?? def;
    public string Required(string name) => Get(name) ?? throw new ArgumentException($"missing --{name}");
    public int Int(string name, int def) => Get(name) is { } v ? int.Parse(v) : def;
    public long Long(string name, long def) => Get(name) is { } v ? long.Parse(v) : def;
    public bool Flag(string name) => Get(name) is { } v && v != "false";
}
