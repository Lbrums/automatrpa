using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Corvus.Text.Json.RuntimeEvaluator;
using CorvusSchema = Corvus.Text.Json.Validator.JsonSchema;

namespace AutomatRpa.Flow.Schemas;

/// <summary>The published schemas (<c>schemas/**/*.schema.json</c>), embedded in this assembly and addressed by
/// their <c>$id</c>. The validator reads exactly the files that are published (ADR-011), resolves references
/// between them by <c>$id</c> only, and never reads the file system or the network.</summary>
public sealed class SchemaCatalog
{
    /// <summary>The <c>$id</c> of the flow schema, format v1.</summary>
    public const string FlowV1 = "urn:automatrpa:schema:flow:v1";

    /// <summary>The <c>$id</c> of the step-type manifest schema (DEC-89).</summary>
    public const string StepTypeV1 = "urn:automatrpa:schema:step-type:v1";

    /// <summary>The <c>$id</c> of the agent-step message schema (DEC-89).</summary>
    public const string StepProtocolV1 = "urn:automatrpa:schema:step-protocol:v1";

    /// <summary>The <c>$id</c> of the typed value schema (DEC-89).</summary>
    public const string ValuesV1 = "urn:automatrpa:schema:values:v1";

    /// <summary>The <c>$id</c> of the recurrence rule of a schedule (RF-007, RF-022).</summary>
    public const string RecurrenceV1 = "urn:automatrpa:schema:recurrence:v1";

    private static readonly Lazy<SchemaCatalog> Embedded = new(LoadEmbedded);

    private readonly Dictionary<string, (byte[] Bytes, JsonObject Raw)> documents;
    private readonly ConcurrentDictionary<string, CorvusSchema> compiled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CorvusStructuralValidator> validators = new(StringComparer.Ordinal);

    private SchemaCatalog(Dictionary<string, (byte[], JsonObject)> documents)
    {
        this.documents = documents;
        // No additional files, no file system or HTTP resolution, draft 2020-12, `format` as an annotation
        // (it is outside the ADR-011 vocabulary anyway), references only to the catalog, no code generation,
        // and a timeout on every pattern match.
        Options = new CorvusSchema.Options(
            [], false, JsonSchemaDialect.Draft202012, false, Resolve, JsonSchemaCodeGeneration.Disabled, TimeSpan.FromSeconds(1));
    }

    /// <summary>The schemas embedded in this release.</summary>
    public static SchemaCatalog Default => Embedded.Value;

    /// <summary>The <c>$id</c> of every schema in the catalog.</summary>
    public IReadOnlyCollection<string> Ids => documents.Keys;

    internal CorvusSchema.Options Options { get; }

    /// <summary>A catalog over the given schema texts, for tests and tools.</summary>
    public static SchemaCatalog FromTexts(IEnumerable<string> schemas)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        var documents = new Dictionary<string, (byte[], JsonObject)>(StringComparer.Ordinal);
        foreach (var text in schemas)
        {
            var raw = JsonNode.Parse(text) as JsonObject ?? throw new ArgumentException("a schema must be a JSON object", nameof(schemas));
            var id = (string?)raw["$id"] ?? throw new ArgumentException("every schema needs an $id", nameof(schemas));
            documents.Add(id, (System.Text.Encoding.UTF8.GetBytes(text), raw));
        }

        return new SchemaCatalog(documents);
    }

    /// <summary>The validator of the schema <paramref name="id"/>.</summary>
    public IStructuralValidator Validator(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!documents.ContainsKey(id))
        {
            throw new KeyNotFoundException($"no schema with $id '{id}' in the catalog");
        }

        return validators.GetOrAdd(id, key => new CorvusStructuralValidator(this, key));
    }

    /// <summary>The text of the schema <paramref name="id"/>.</summary>
    public string Text(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return documents.TryGetValue(id, out var d) ? System.Text.Encoding.UTF8.GetString(d.Bytes) : throw new KeyNotFoundException($"no schema with $id '{id}' in the catalog");
    }

    /// <summary>The raw schema document <paramref name="id"/>, or null.</summary>
    internal JsonObject? Raw(string id) => documents.TryGetValue(id, out var d) ? d.Raw : null;

    /// <summary>The compiled schema <paramref name="id"/>. Each catalog compiles once per <c>$id</c> and keeps
    /// its own copy (the library's cache is refreshed), so two catalogs never share a compiled schema.</summary>
    internal CorvusSchema Compiled(string id) => compiled.GetOrAdd(id, key =>
        CorvusSchema.FromText(System.Text.Encoding.UTF8.GetString(documents[key].Bytes), key, Options, true));

    /// <summary>Compiles a document made by the validator (a <c>oneOf</c> branch), under its own <c>$id</c>.</summary>
    internal CorvusSchema CompileDerived(string id, JsonObject document) => compiled.GetOrAdd(id, key =>
        CorvusSchema.FromText(document.ToJsonString(), key, Options, true));

    private static SchemaCatalog LoadEmbedded()
    {
        var assembly = typeof(SchemaCatalog).Assembly;
        var texts = new List<string>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".schema.json", StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            texts.Add(reader.ReadToEnd());
        }

        return FromTexts(texts);
    }

    private bool Resolve(string uri, out ReadOnlyMemory<byte> document)
    {
        var hash = uri.IndexOf('#', StringComparison.Ordinal);
        if (documents.TryGetValue(hash < 0 ? uri : uri[..hash], out var found))
        {
            document = found.Bytes;
            return true;
        }

        document = default;
        return false;
    }
}
