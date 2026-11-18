using System.Globalization;
using System.Text.Json.Nodes;
using AutomatRpa.Flow.Json;
using Corvus.Text.Json;
using JsonValueKind = System.Text.Json.JsonValueKind;

namespace AutomatRpa.Flow.Schemas;

/// <summary>A keyword that failed, with what the platform needs to write its own message (ADR-011, decision
/// 5). No library text is kept.</summary>
/// <param name="Keyword">The keyword of the restricted vocabulary that failed, for example <c>required</c>.</param>
/// <param name="InstancePointer">JSON pointer of the instance. For <c>required</c> it names the missing
/// member; for <c>additionalProperties</c> and <c>propertyNames</c>, the refused member.</param>
/// <param name="KeywordValue">The value of the keyword in the schema (the expected type, the allowed list, the
/// limit...), or for <c>oneOf</c> the keys that tell the branches apart.</param>
/// <param name="Rule">Name of the definition or property that holds the keyword (<c>identifier</c>,
/// <c>duration</c>, <c>uses</c>), for the messages of <c>pattern</c>.</param>
public sealed record SchemaFailure(string Keyword, string InstancePointer, JsonNode? KeywordValue, string Rule);

/// <summary>Structural validation of a JSON document against one published schema (ADR-011). Callers depend
/// on this interface, never on the library behind it.</summary>
public interface IStructuralValidator
{
    /// <summary>The failures of <paramref name="instance"/>; empty when it is valid.</summary>
    IReadOnlyList<SchemaFailure> Validate(JsonNode? instance);
}

/// <summary><see cref="IStructuralValidator"/> over Corvus.Text.Json.Validator (ADR-011, option A). Only the
/// keywords of the restricted vocabulary are reported; wrapper results (<c>$ref</c>, <c>properties</c>,
/// <c>items</c>) are dropped. A failed <c>oneOf</c> only says that no branch matched, so the branch the
/// document means is chosen from the schema itself and the node is validated against that branch alone,
/// compiled as its own document with the <c>$defs</c> of the document that holds it (decision 6).</summary>
public sealed class CorvusStructuralValidator : IStructuralValidator
{
    private const int MaxBranchDepth = 32;

    private static readonly HashSet<string> Leaves =
    [
        "type", "required", "additionalProperties", "propertyNames", "pattern", "enum", "const", "minimum", "maximum", "minItems",
        "maxItems", "minLength", "maxLength", "uniqueItems", "oneOf",
    ];

    private readonly SchemaCatalog catalog;
    private readonly string id;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, JsonObject> derived = new(StringComparer.Ordinal);

    internal CorvusStructuralValidator(SchemaCatalog catalog, string id)
    {
        this.catalog = catalog;
        this.id = id;
    }

    /// <inheritdoc />
    public IReadOnlyList<SchemaFailure> Validate(JsonNode? instance)
    {
        var found = new List<SchemaFailure>();
        Run(id, catalog.Raw(id)!, catalog.Compiled(id), instance, string.Empty, found, 0);

        // Keep the deepest failures and drop repeats.
        return found
            .Where(f => !found.Any(g => g.InstancePointer.StartsWith(f.InstancePointer + "/", StringComparison.Ordinal)))
            .DistinctBy(f => (f.Keyword, f.InstancePointer, f.Rule))
            .ToList();
    }

    private void Run(
        string documentId, JsonObject document, Corvus.Text.Json.Validator.JsonSchema schema, JsonNode? instance, string prefix,
        List<SchemaFailure> found, int depth)
    {
        using var results = JsonSchemaResultsCollector.Create(JsonSchemaResultsLevel.Detailed, 64);
        if (schema.Validate(instance?.ToJsonString() ?? "null", results))
        {
            return;
        }

        var before = found.Count;
        var deepest = string.Empty;
        foreach (var result in results.EnumerateResults())
        {
            if (result.IsMatch)
            {
                continue;
            }

            var located = result.GetDocumentEvaluationLocationText();
            if (located.Length > deepest.Length)
            {
                deepest = located;
            }

            var evaluation = JsonPointer.Tokens(result.GetEvaluationLocationText());
            var roles = KeywordRoles(evaluation);
            if (evaluation.Count == 0 || !roles[^1] || !Leaves.Contains(evaluation[^1]))
            {
                continue;
            }

            // A failure inside a propertyNames subschema is reported once, by the propertyNames keyword itself.
            if (evaluation.Take(evaluation.Count - 1).Where((t, i) => roles[i] && t == "propertyNames").Any())
            {
                continue;
            }

            var keyword = evaluation[^1];
            var instancePointer = result.GetDocumentEvaluationLocationText();
            var at = Walk(documentId, document, evaluation, roles);
            if (at is null)
            {
                continue;
            }

            var (ownerId, owner, ownerPointer, rule) = at.Value;
            var value = owner[keyword];
            if (keyword == "propertyNames")
            {
                // The library points at the object; the platform names each refused member (ADR-011, decision 5).
                foreach (var member in RefusedNames(ownerId, ownerPointer, value, JsonPointer.Find(instance, instancePointer)))
                {
                    found.Add(new SchemaFailure("propertyNames", $"{prefix}{instancePointer}/{JsonPointer.Escape(member)}", null, rule));
                }

                continue;
            }

            if (keyword == "additionalProperties" && !(value is JsonValue refused && refused.GetValueKind() == JsonValueKind.False))
            {
                // A schema-valued additionalProperties reports its own inner failures; this is the wrapper.
                continue;
            }

            if (keyword == "oneOf" && value is JsonArray branches)
            {
                var node = JsonPointer.Find(instance, instancePointer);
                var chosen = depth < MaxBranchDepth ? Choose(ownerId, owner, branches, node) : -1;
                if (chosen >= 0)
                {
                    var branchId = string.Create(CultureInfo.InvariantCulture, $"{ownerId}:branch:{Hash(ownerPointer)}:{chosen}");
                    var branchDocument = derived.GetOrAdd(branchId, _ => BranchDocument(ownerId, (JsonObject)branches[chosen]!));
                    var mark = found.Count;
                    Run(branchId, branchDocument, catalog.CompileDerived(branchId, branchDocument), node, prefix + instancePointer, found, depth + 1);
                    if (found.Count > mark)
                    {
                        continue;
                    }

                    // The chosen branch matches, so the oneOf failed because another branch matches too.
                }

                found.Add(new SchemaFailure("oneOf", prefix + instancePointer, Kinds(ownerId, branches), rule));
                continue;
            }

            found.Add(new SchemaFailure(keyword, prefix + instancePointer, value?.DeepClone(), rule));
        }

        if (found.Count == before)
        {
            // The document is invalid but no vocabulary keyword says why (a `false` subschema, for example):
            // never report it as valid.
            found.Add(new SchemaFailure("false", prefix + deepest, null, string.Empty));
        }
    }

    /// <summary>Follows an evaluation path from the root of <paramref name="documentId"/>, through local and
    /// catalog <c>$ref</c>s, to the schema object that holds its last keyword. Also returns the pointer of that
    /// object in its document and the last definition or property name passed.</summary>
    private (string Id, JsonObject Owner, string Pointer, string Rule)? Walk(
        string documentId, JsonObject document, IReadOnlyList<string> path, bool[] roles)
    {
        var currentId = documentId;
        JsonObject root = document;
        JsonNode? node = document;
        var pointer = string.Empty;
        var rule = string.Empty;
        for (var i = 0; i < path.Count - 1; i++)
        {
            var token = path[i];
            if (token == "$ref" && roles[i] && node is JsonObject withRef && withRef["$ref"] is JsonValue refValue &&
                refValue.GetValueKind() == JsonValueKind.String && (string?)refValue is { } reference)
            {
                (currentId, root, node, pointer) = Reference(currentId, root, reference);
                if (node is null)
                {
                    return null;
                }

                rule = Last(pointer, rule);
                continue;
            }

            if (!roles[i] && path[i - 1] is "properties" or "$defs")
            {
                rule = token;
            }

            node = node switch
            {
                JsonObject o => o[token],
                JsonArray a when int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < a.Count => a[index],
                _ => null,
            };
            pointer = $"{pointer}/{JsonPointer.Escape(token)}";
            if (node is null)
            {
                return null;
            }
        }

        return node is JsonObject owner ? (currentId, owner, pointer, rule) : null;
    }

    private (string Id, JsonObject Root, JsonNode? Node, string Pointer) Reference(string currentId, JsonObject currentRoot, string reference)
    {
        var hash = reference.IndexOf('#', StringComparison.Ordinal);
        var target = hash < 0 ? reference : reference[..hash];
        var fragment = hash < 0 ? string.Empty : reference[(hash + 1)..];
        var (id, root) = target.Length == 0 ? (currentId, currentRoot) : (target, RawOf(target));
        return root is null ? (id, currentRoot, null, string.Empty) : (id, root, JsonPointer.Find(root, fragment), fragment);
    }

    /// <summary>For each token of an evaluation path, whether it is a keyword (true) or a name or index inside
    /// <c>properties</c>, <c>$defs</c> or <c>oneOf</c> (false): a property may be called <c>type</c> or
    /// <c>required</c>.</summary>
    private static bool[] KeywordRoles(IReadOnlyList<string> path)
    {
        var roles = new bool[path.Count];
        for (var i = 0; i < path.Count; i++)
        {
            roles[i] = i == 0 || !(roles[i - 1] && path[i - 1] is "properties" or "$defs" or "oneOf");
        }

        return roles;
    }

    /// <summary>The members of <paramref name="instance"/> that the <c>propertyNames</c> subschema refuses.</summary>
    private IEnumerable<string> RefusedNames(string ownerId, string ownerPointer, JsonNode? names, JsonNode? instance)
    {
        if (instance is not JsonObject members || names is not JsonObject subschema)
        {
            yield break;
        }

        var namesId = string.Create(CultureInfo.InvariantCulture, $"{ownerId}:names:{Hash(ownerPointer)}");
        var namesDocument = derived.GetOrAdd(namesId, _ => BranchDocument(ownerId, subschema));
        var compiledNames = catalog.CompileDerived(namesId, namesDocument);
        foreach (var (name, _) in members)
        {
            using var results = JsonSchemaResultsCollector.Create(JsonSchemaResultsLevel.Basic, 4);
            if (!compiledNames.Validate(JsonValue.Create(name).ToJsonString(), results))
            {
                yield return name;
            }
        }
    }

    private JsonObject? RawOf(string documentId) => catalog.Raw(documentId) ?? derived.GetValueOrDefault(documentId);

    private static string Last(string pointer, string fallback)
    {
        var tokens = JsonPointer.Tokens(pointer);
        return tokens.Count >= 2 && tokens[^2] is "$defs" or "properties" ? tokens[^1] : fallback;
    }

    /// <summary>The branch <paramref name="instance"/> means: the only one whose <c>type</c> accepts it; else the
    /// only one, among those, whose distinguishing <c>required</c> members are all present. -1 when the
    /// instance does not say.</summary>
    private int Choose(string ownerId, JsonObject owner, JsonArray branches, JsonNode? instance)
    {
        var resolved = branches.Select(b => Resolved(ownerId, owner, b as JsonObject).Node).ToList();
        var byType = Enumerable.Range(0, resolved.Count).Where(i => TypeFits(resolved[i]?["type"], instance)).ToList();
        if (byType.Count == 1)
        {
            return byType[0];
        }

        if (instance is not JsonObject members)
        {
            return -1;
        }

        var distinguishing = Distinguishing(resolved);
        var fits = byType.Where(i => distinguishing[i].Count > 0 && distinguishing[i].All(members.ContainsKey)).ToList();
        return fits.Count == 1 ? fits[0] : -1;
    }

    private JsonArray Kinds(string ownerId, JsonArray branches)
    {
        var resolved = branches.Select(b => Resolved(ownerId, null, b as JsonObject).Node).ToList();
        return [.. Distinguishing(resolved).Where(d => d.Count > 0).Select(d => (JsonNode?)JsonValue.Create(d[0]))];
    }

    private static List<List<string>> Distinguishing(List<JsonObject?> branches)
    {
        var required = branches.Select(b => (b?["required"] as JsonArray)?.Select(x => (string)x!).ToList() ?? []).ToList();
        var common = required.Aggregate((IEnumerable<string>)required[0], (acc, next) => acc.Intersect(next)).ToHashSet(StringComparer.Ordinal);
        return required.Select(r => r.Where(m => !common.Contains(m)).ToList()).ToList();
    }

    /// <summary>Follows <c>$ref</c>s from a branch to the schema object it names, and the document that holds it.</summary>
    private (string Id, JsonObject Root, JsonObject? Node) Resolved(string ownerId, JsonObject? owner, JsonObject? branch)
    {
        var currentId = ownerId;
        var root = RawOf(ownerId) ?? owner ?? new JsonObject();
        for (var i = 0; i < 8 && branch?["$ref"] is JsonValue reference; i++)
        {
            JsonNode? node;
            (currentId, root, node, _) = Reference(currentId, root, (string)reference!);
            branch = node as JsonObject;
        }

        return (currentId, root, branch);
    }

    private static bool TypeFits(JsonNode? type, JsonNode? instance)
    {
        if (type is null)
        {
            return true;
        }

        var kind = instance switch
        {
            null => "null",
            JsonObject => "object",
            JsonArray => "array",
            JsonValue v => v.GetValueKind() switch
            {
                JsonValueKind.String => "string",
                JsonValueKind.Number => "number",
                JsonValueKind.True or JsonValueKind.False => "boolean",
                _ => "null",
            },
            _ => "null",
        };
        bool Is(string t) => t == kind || (t == "integer" && kind == "number" && instance is JsonValue jv && jv.TryGetValue<long>(out _));
        return type switch
        {
            JsonValue v => Is((string)v!),
            JsonArray a => a.Any(x => Is((string)x!)),
            _ => true,
        };
    }

    /// <summary>A branch as its own document: Corvus does not resolve a fragment of a document it has already
    /// loaded (PoC-07), so the branch, with its <c>$ref</c>s followed, carries the <c>$defs</c> of the document
    /// that holds it. Following the references first keeps the evaluation paths relative to the branch itself.</summary>
    private JsonObject BranchDocument(string ownerId, JsonObject branch)
    {
        var (_, root, target) = Resolved(ownerId, null, branch);
        var document = (JsonObject)(target ?? branch).DeepClone();
        document["$schema"] = root["$schema"]?.DeepClone();
        if (root["$defs"] is { } defs)
        {
            document["$defs"] = defs.DeepClone();
        }

        return document;
    }

    private static string Hash(string pointer) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(pointer)))[..16];
}
