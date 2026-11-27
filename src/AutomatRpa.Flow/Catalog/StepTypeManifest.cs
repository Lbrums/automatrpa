using System.Text.Json.Nodes;
using AutomatRpa.Flow.Schemas;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Catalog;

/// <summary>An input a step type declares.</summary>
/// <param name="Type">Its type.</param>
/// <param name="Required">Whether a flow must give it (and it has no default).</param>
/// <param name="Default">The default, in the value encoding, or null.</param>
public sealed record StepInput(FlowType Type, bool Required, JsonNode? Default);

/// <summary>A credential a step type declares.</summary>
/// <param name="Kinds">The secret types it accepts.</param>
/// <param name="Required">Whether a flow must bind it. The manifest schema gives no default; as for inputs, a
/// credential is optional unless it says <c>required: true</c>.</param>
public sealed record StepCredential(IReadOnlyList<string> Kinds, bool Required);

/// <summary>What the flow validator needs from a step-type manifest (<c>urn:automatrpa:schema:step-type:v1</c>,
/// DEC-89): its name, version, inputs, outputs and credentials.</summary>
public sealed record StepTypeManifest(
    string Name,
    string Version,
    IReadOnlyDictionary<string, StepInput> Inputs,
    IReadOnlyDictionary<string, FlowType> Outputs,
    IReadOnlyDictionary<string, StepCredential> Credentials)
{
    /// <summary>The columns of each table output, in order: name and scalar type (CA-004.6). The core checks the
    /// rows of the table against them when it loads the file.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<(string Name, FlowType Type)>> OutputColumns { get; init; } =
        new Dictionary<string, IReadOnlyList<(string Name, FlowType Type)>>(StringComparer.Ordinal);

    /// <summary>The reference the flow writes: <c>name@version</c>.</summary>
    public string Reference => $"{Name}@{Version}";

    /// <summary>Reads a manifest after checking it against the published schema.</summary>
    /// <exception cref="ArgumentException">The manifest does not follow the schema.</exception>
    public static StepTypeManifest Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var node = JsonNode.Parse(json);
        if (SchemaCatalog.Default.Validator(SchemaCatalog.StepTypeV1).Validate(node).Count > 0 || node is not JsonObject o)
        {
            throw new ArgumentException("the manifest does not follow urn:automatrpa:schema:step-type:v1", nameof(json));
        }

        var inputs = Members(o["inputs"]).ToDictionary(
            m => m.Key,
            m => new StepInput(FlowType.Parse((string?)m.Value["type"])!, (bool?)m.Value["required"] ?? false, m.Value["default"]?.DeepClone()),
            StringComparer.Ordinal);
        var outputs = Members(o["outputs"]).ToDictionary(m => m.Key, m => FlowType.Parse((string?)m.Value["type"])!, StringComparer.Ordinal);
        var credentials = Members(o["credentials"]).ToDictionary(
            m => m.Key,
            m => new StepCredential(m.Value["kinds"]!.AsArray().Select(k => (string)k!).ToList(), (bool?)m.Value["required"] ?? false),
            StringComparer.Ordinal);
        var columns = Members(o["outputs"]).Where(m => m.Value["columns"] is JsonArray).ToDictionary(
            m => m.Key,
            m => (IReadOnlyList<(string Name, FlowType Type)>)[.. m.Value["columns"]!.AsArray().Select(c => ((string)c!["name"]!, FlowType.Parse((string?)c["type"])!))],
            StringComparer.Ordinal);
        return new StepTypeManifest((string)o["name"]!, (string)o["version"]!, inputs, outputs, credentials) { OutputColumns = columns };
    }

    private static IEnumerable<KeyValuePair<string, JsonObject>> Members(JsonNode? node) =>
        node is JsonObject o ? o.Select(m => new KeyValuePair<string, JsonObject>(m.Key, (JsonObject)m.Value!)) : [];
}

/// <summary>The step types a flow can use: the catalog of the environment (RF-004, RF-024). The validator
/// only reads it.</summary>
public interface IStepTypeCatalog
{
    /// <summary>The manifest of <paramref name="name"/> at exactly <paramref name="version"/>, or null.</summary>
    StepTypeManifest? Find(string name, string version);

    /// <summary>The published versions of <paramref name="name"/>; empty when the name is unknown.</summary>
    IReadOnlyList<string> Versions(string name);
}

/// <summary>A catalog held in memory, for the CLI's local validation and for tests.</summary>
public sealed class InMemoryStepTypeCatalog : IStepTypeCatalog
{
    private readonly Dictionary<string, StepTypeManifest> manifests;

    /// <summary>Creates the catalog.</summary>
    public InMemoryStepTypeCatalog(IEnumerable<StepTypeManifest> manifests)
    {
        ArgumentNullException.ThrowIfNull(manifests);
        this.manifests = manifests.ToDictionary(m => m.Reference, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public StepTypeManifest? Find(string name, string version) => manifests.GetValueOrDefault($"{name}@{version}");

    /// <inheritdoc />
    public IReadOnlyList<string> Versions(string name) =>
        manifests.Values.Where(m => m.Name == name).Select(m => m.Version).OrderBy(Version.Parse).ToList();
}
