using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using AutomatRpa.Flow.Schemas;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Semantics;

/// <summary>Checks a fixed value against its type with the published value encoding
/// (<c>urn:automatrpa:schema:values:v1</c>, DEC-89), so the flow, the manifests and the step protocol share one
/// definition of what a decimal, a datetime or an artifact looks like.</summary>
internal static class ValueLiterals
{
    private static readonly Lazy<SchemaCatalog> Catalog = new(Build);
    private static readonly ConcurrentDictionary<string, IStructuralValidator> Validators = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="value"/> is a valid <paramref name="type"/> in the value encoding.</summary>
    public static bool Fits(FlowType type, JsonNode? value)
    {
        var id = Id(type);
        return Validators.GetOrAdd(id, key => Catalog.Value.Validator(key)).Validate(value).Count == 0;
    }

    private static string Id(FlowType type) => $"urn:automatrpa:flow:value:{type.Kind}:{type.Item?.Kind ?? "-"}";

    private static SchemaCatalog Build()
    {
        var texts = new List<string> { SchemaCatalog.Default.Text(SchemaCatalog.ValuesV1) };
        foreach (var name in FlowType.Names)
        {
            var item = FlowType.Parse(name)!;
            texts.Add(Wrapper(item, new JsonObject { ["$ref"] = $"{SchemaCatalog.ValuesV1}#/$defs/{name}" }));
            texts.Add(Wrapper(FlowType.ListOf(item), new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["$ref"] = $"{SchemaCatalog.ValuesV1}#/$defs/{name}" },
            }));
        }

        return SchemaCatalog.FromTexts(texts);
    }

    private static string Wrapper(FlowType type, JsonObject body)
    {
        body["$schema"] = "https://json-schema.org/draft/2020-12/schema";
        body["$id"] = Id(type);
        return body.ToJsonString();
    }
}
