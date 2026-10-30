using System.Text.Json.Nodes;

namespace Poc.Flow;

public sealed record InputSpec(TypeRef Type, bool Required);
public sealed record StepTypeManifest(string Name, string Version, IReadOnlyDictionary<string, InputSpec> Inputs,
    IReadOnlyDictionary<string, TypeRef> Outputs, IReadOnlyDictionary<string, bool> Credentials);
public sealed record FlowSignature(string Id, int Version, IReadOnlyDictionary<string, InputSpec> Params, IReadOnlyDictionary<string, TypeRef> Outputs);

/// <summary>Installation limits that the validator enforces (RF-001, RF-002, CA-001.5).</summary>
public sealed record Limits(int MaxIterations = 10_000, int MaxParallel = 32, int MaxExpressionLength = 2_000, long ExpressionCost = 100_000);

/// <summary>
/// What the validator knows about the installation: published step types and flow versions, and,
/// at publication only, the target environment (vault names, configuration keys, calendars).
/// </summary>
public sealed class Catalog
{
    public Dictionary<string, StepTypeManifest> StepTypes { get; } = new();
    public Dictionary<string, FlowSignature> Flows { get; } = new();
    public Limits Limits { get; set; } = new();

    /// <summary>Null when validating locally (SDK, CLI without --environment).</summary>
    public EnvironmentInfo? Environment { get; set; }

    public static Catalog LoadDirectory(string dir)
    {
        var c = new Catalog();
        foreach (var f in Directory.GetFiles(Path.Combine(dir, "step-types"), "*.json").Order())
        {
            var o = (JsonObject)JsonNode.Parse(File.ReadAllText(f))!;
            var m = new StepTypeManifest(o["name"]!.GetValue<string>(), o["version"]!.GetValue<string>(),
                Inputs(o["inputs"]), Outputs(o["outputs"]),
                (o["credentials"] as JsonObject ?? new()).ToDictionary(e => e.Key, e => e.Value?["required"]?.GetValue<bool>() ?? false));
            c.StepTypes[$"{m.Name}@{m.Version}"] = m;
        }
        foreach (var f in Directory.GetFiles(Path.Combine(dir, "flows"), "*.json").Order())
        {
            var o = (JsonObject)JsonNode.Parse(File.ReadAllText(f))!;
            var s = new FlowSignature(o["id"]!.GetValue<string>(), o["version"]!.GetValue<int>(), Inputs(o["params"]), Outputs(o["outputs"]));
            c.Flows[$"{s.Id}@{s.Version}"] = s;
        }
        var limits = Path.Combine(dir, "limits.json");
        if (File.Exists(limits))
        {
            var o = JsonNode.Parse(File.ReadAllText(limits))!;
            c.Limits = new Limits(o["max_iterations"]!.GetValue<int>(), o["max_parallel"]!.GetValue<int>(),
                o["max_expression_length"]!.GetValue<int>(), o["expression_cost"]!.GetValue<long>());
        }
        return c;
    }

    static Dictionary<string, InputSpec> Inputs(JsonNode? n) => (n as JsonObject ?? new()).ToDictionary(
        e => e.Key, e => new InputSpec(TypeRef.Parse(e.Value), e.Value!["required"]?.GetValue<bool>() ?? false));

    static Dictionary<string, TypeRef> Outputs(JsonNode? n) => (n as JsonObject ?? new()).ToDictionary(
        e => e.Key, e => TypeRef.Parse(e.Value));
}

public sealed class EnvironmentInfo
{
    public HashSet<string> Credentials { get; } = new();
    public Dictionary<string, TypeRef> Config { get; } = new();
    public HashSet<string> Calendars { get; } = new();

    public static EnvironmentInfo Load(string file)
    {
        var o = JsonNode.Parse(File.ReadAllText(file))!;
        var e = new EnvironmentInfo();
        foreach (var c in o["credentials"]!.AsArray()) e.Credentials.Add(c!.GetValue<string>());
        foreach (var c in o["config"]!.AsObject()) e.Config[c.Key] = TypeRef.Parse(c.Value);
        foreach (var c in o["calendars"]!.AsArray()) e.Calendars.Add(c!.GetValue<string>());
        return e;
    }
}
