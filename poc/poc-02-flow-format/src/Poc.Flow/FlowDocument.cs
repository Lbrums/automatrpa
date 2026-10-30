using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;

namespace Poc.Flow;

/// <summary>A flow file after loading, typing and structural validation.</summary>
public sealed record FlowDocument(string File, JsonObject Root, SourceMap Map);

/// <summary>Loads a flow file: restricted YAML, schema-guided typing, JSON Schema (structure).</summary>
public static class FlowLoader
{
    public const int SupportedMajor = 1;
    static readonly Lazy<(JsonObject Raw, JsonSchema Schema)> Schema = new(() =>
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("flow-v1.schema.json")!;
        var text = new StreamReader(s).ReadToEnd();
        return ((JsonObject)JsonNode.Parse(text)!, JsonSchema.FromText(text));
    });

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonObject, JsonSchema> BranchSchemas = new();

    public static string SchemaText()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("flow-v1.schema.json")!;
        return new StreamReader(s).ReadToEnd();
    }

    public static FlowDocument? Load(byte[] bytes, string file, List<Diagnostic> diags, LoaderLimits? limits = null)
    {
        var tree = RestrictedYamlLoader.Load(bytes, file, diags, limits);
        if (tree is null) return null;
        if (tree is not YMapping top)
        {
            diags.Add(new Diagnostic("S002", "a flow file must be a mapping", file, tree.Mark, ""));
            return null;
        }

        // CA-001.4: check the declared format version before anything else.
        var schemaEntry = top.Entries.FirstOrDefault(e => e.Key.Value == "schema");
        if (schemaEntry.Value is YScalar sv)
        {
            var m = Regex.Match(sv.Value, @"^automatrpa/flow/v([0-9]+)$");
            if (!m.Success || int.Parse(m.Groups[1].Value) != SupportedMajor)
            {
                diags.Add(new Diagnostic("S001",
                    $"unsupported flow format '{sv.Value}'; this version supports automatrpa/flow/v{SupportedMajor}",
                    file, sv.Mark, "schema"));
                return null;
            }
        }

        var map = new SourceMap();
        var coercer = new SchemaCoercer(Schema.Value.Raw);
        var json = (JsonObject)coercer.Coerce(tree, map)!;
        var before = diags.Count;
        ValidateStructure(json, coercer.Choices, file, map, diags);
        return diags.Count == before ? new FlowDocument(file, json, map) : null;
    }

    static void ValidateStructure(JsonObject json, List<(string Pointer, JsonObject Branch)> choices,
        string file, SourceMap map, List<Diagnostic> diags)
    {
        var options = new EvaluationOptions { OutputFormat = OutputFormat.List };
        var root = Schema.Value.Schema.Evaluate(JsonSerializer.SerializeToElement(json), options);
        if (root.IsValid) return;

        // A failed oneOf reports every branch. Errors inside alternatives are taken instead from
        // the branch the coercer chose for that node, evaluated on its own.
        var found = new List<(string Pointer, string Message)>();
        var chosen = choices.Select(c => c.Pointer).ToHashSet();
        Collect(root, "", found, chosen);
        foreach (var (pointer, branch) in choices)
        {
            var instance = Json.Pointer.JsonPointer.Parse(pointer).Evaluate(JsonSerializer.SerializeToElement(json));
            if (instance is null) continue;
            var result = BranchSchemas.GetValue(branch, b =>
            {
                var sub = (JsonObject)b.DeepClone();
                sub["$defs"] = Schema.Value.Raw["$defs"]!.DeepClone();
                return JsonSchema.FromText(sub.ToJsonString());
            }).Evaluate(instance.Value, options);
            if (!result.IsValid) Collect(result, pointer, found, chosen);
        }
        var pointers = found.Select(e => e.Pointer).ToHashSet();
        foreach (var (pointer, message) in found
                     .Where(e => !pointers.Any(p => p != e.Pointer && p.StartsWith(e.Pointer + "/", StringComparison.Ordinal)))
                     .Distinct())
        {
            var (mark, path) = map.Find(pointer);
            diags.Add(new Diagnostic("S002", Explain(pointer, message), file, mark, path));
        }
        if (found.Count == 0) diags.Add(new Diagnostic("S002", "document does not match the flow schema", file, 1, 1, ""));
    }

    /// <summary>JSON Schema messages are generic; say what is expected for the common cases.</summary>
    static string Explain(string pointer, string message)
    {
        var leaf = pointer[(pointer.LastIndexOf('/') + 1)..];
        if (message.Contains("false schema", StringComparison.Ordinal)) return $"unknown key '{leaf}'";
        if (!message.Contains("regular expression", StringComparison.Ordinal)) return message;
        return leaf switch
        {
            "timeout" or "initial" or "max_interval" or "delay" => "expected a duration such as 500ms, 30s, 5m, 2h or 1d",
            "uses" => "expected <step type>@<major>.<minor>.<patch>, for example http.request@1.0.0",
            "flow" => "expected <flow id>@<version>, for example notify_owner@3",
            "schema" => "expected automatrpa/flow/v<N>",
            _ => "expected an identifier: lowercase letters, digits and _, starting with a letter",
        };
    }

    static void Collect(EvaluationResults result, string prefix, List<(string, string)> found, HashSet<string> chosen)
    {
        foreach (var d in result.Details ?? [])
        {
            if (d.Errors is not { Count: > 0 } || d.EvaluationPath.ToString().Contains("/oneOf")) continue;
            var pointer = prefix + d.InstanceLocation;
            foreach (var e in d.Errors.Where(e => !(e.Key == "oneOf" && chosen.Contains(pointer))))
                found.Add((pointer, e.Value));
        }
    }
}
