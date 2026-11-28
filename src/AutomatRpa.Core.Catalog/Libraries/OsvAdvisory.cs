using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutomatRpa.Core.Catalog.Libraries;

/// <summary>One advisory in the OSV format (https://ossf.github.io/osv-schema/), the format of the configurable
/// vulnerability base the catalog imports (P-03, DEC-53). Only what matching needs is read: the id, a summary, a
/// severity label and the affected packages with their explicit versions and version ranges.</summary>
public sealed class OsvAdvisory
{
    /// <summary>Largest advisory read, in bytes.</summary>
    public const int MaxBytes = 4 * 1024 * 1024;

    private readonly List<(string Ecosystem, string Name, HashSet<string> Versions, List<List<(string Kind, string Version)>> Ranges)> affected = [];

    private OsvAdvisory(string id, string severity, string? summary)
    {
        Id = id;
        Severity = severity;
        Summary = summary;
    }

    /// <summary>The advisory id, such as <c>GHSA-xxxx</c> or <c>PYSEC-2024-1</c>.</summary>
    public string Id { get; }

    /// <summary>The severity label of the base (<c>database_specific.severity</c>), else <c>unknown</c>.</summary>
    public string Severity { get; }

    /// <summary>The summary, at most 500 characters.</summary>
    public string? Summary { get; }

    /// <summary>Parses one advisory.</summary>
    /// <exception cref="ArgumentException">Not an OSV advisory.</exception>
    public static OsvAdvisory Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaxBytes)
        {
            throw new ArgumentException("an advisory is larger than 4 MiB", nameof(json));
        }

        JsonObject document;
        try
        {
            document = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) as JsonObject
                ?? throw new ArgumentException("an advisory is a JSON object", nameof(json));
        }
        catch (JsonException e)
        {
            throw new ArgumentException("an advisory is not JSON", nameof(json), e);
        }

        var id = Text(document["id"]);
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            throw new ArgumentException("an advisory has no id", nameof(json));
        }

        var severity = Text((document["database_specific"] as JsonObject)?["severity"]) ?? "unknown";
        var summary = Text(document["summary"]);
        var advisory = new OsvAdvisory(id, severity.Length > 32 ? severity[..32] : severity, summary is { Length: > 500 } ? summary[..500] : summary);
        foreach (var item in (document["affected"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var package = item["package"] as JsonObject;
            var ecosystem = Text(package?["ecosystem"]) ?? string.Empty;
            var name = Text(package?["name"]) ?? string.Empty;
            var versions = (item["versions"] as JsonArray ?? []).Select(Text).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var ranges = (item["ranges"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(r => Text(r["type"]) is "ECOSYSTEM" or "SEMVER")
                .Select(r => (r["events"] as JsonArray ?? []).OfType<JsonObject>()
                    .SelectMany(e => e.Select(p => (p.Key, Text(p.Value) ?? string.Empty))).ToList())
                .ToList();
            advisory.affected.Add((ecosystem, name, versions, ranges));
        }

        return advisory;
    }

    /// <summary>Whether the advisory affects a cataloged entry: a library by its PyPI name, another kind by its
    /// name in any other ecosystem; the version is listed or falls in a range.</summary>
    public bool Affects(CatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        foreach (var (ecosystem, name, versions, ranges) in affected)
        {
            var sameName = entry.Kind == "library"
                ? ecosystem == "PyPI" && Requirement.Normalize(name) == entry.Name
                : ecosystem != "PyPI" && string.Equals(name, entry.Name, StringComparison.OrdinalIgnoreCase);
            if (!sameName)
            {
                continue;
            }

            if (versions.Contains(entry.Version) || ranges.Any(r => InRange(entry.Version, r)))
            {
                return true;
            }
        }

        return false;
    }

    // OSV events in order: introduced opens a range, fixed (exclusive) or last_affected (inclusive) closes it.
    private static bool InRange(string version, List<(string Kind, string Version)> events)
    {
        var v = PythonVersion.TryParse(version);
        if (v is null)
        {
            return false;
        }

        var inside = false;
        foreach (var (kind, at) in events)
        {
            var bound = at == "0" ? null : PythonVersion.TryParse(at);
            switch (kind)
            {
                case "introduced" when at == "0" || (bound is not null && v.CompareTo(bound) >= 0):
                    inside = true;
                    break;
                case "fixed" when bound is not null && v.CompareTo(bound) >= 0:
                    inside = false;
                    break;
                case "last_affected" when bound is not null && v.CompareTo(bound) > 0:
                    inside = false;
                    break;
            }
        }

        return inside;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
