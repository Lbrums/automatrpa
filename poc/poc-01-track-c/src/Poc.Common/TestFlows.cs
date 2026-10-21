namespace Automatos.Poc.Common;

public sealed record StepDef(string Key, string StepType, bool Idempotent, IReadOnlyList<string> DependsOn);

public sealed record FlowDef(string Name, IReadOnlyList<StepDef> Steps)
{
    public StepDef Step(string key) => Steps.First(s => s.Key == key);
}

// The test flow is defined in C# because the flow format is not decided yet
// (ADR-005). This is NOT a proposal for the flow format.
//
//   a -> parallel(b1, b2) -> loop c[0..n-1] -> d
//
// a, b1 and c[i] are declared idempotent; b2 and d are not (DEC-22).
// The loop has a fixed iteration count and is unrolled when the run starts.
public static class TestFlows
{
    public const int LoopIterations = 3;

    public static readonly IReadOnlyList<string> Names = ["flow-alpha", "flow-beta", "flow-gamma"];

    // Track C load flows: one step per run, running one reference workload
    // (W1 browser, W2 API, W3 data). The 200 "published" flows emulate the
    // RNF-014 catalogue; each maps to one workload, round-robin.
    public static readonly IReadOnlyDictionary<string, string> LoadStepTypes =
        new Dictionary<string, string> { ["w1"] = "browser", ["w2"] = "api", ["w3"] = "data" };

    public static readonly IReadOnlyList<string> LoadNames = ["flow-w1", "flow-w2", "flow-w3"];

    public static readonly IReadOnlyList<string> PublishedNames =
        Enumerable.Range(1, 200).Select(i => $"pub-{i:000}").ToList();

    private static readonly Dictionary<string, FlowDef> Flows = Names.ToDictionary(n => n, Build)
        .Concat(LoadNames.ToDictionary(n => n, n => BuildLoad(n, n["flow-".Length..])))
        .Concat(PublishedNames.Select((n, i) => KeyValuePair.Create(n, BuildLoad(n, $"w{i % 3 + 1}"))))
        .ToDictionary(kv => kv.Key, kv => kv.Value);

    // Workload kind (w1, w2, w3) of a load flow, or null for the Track B flows.
    public static string? LoadKind(string flow) =>
        Flows.TryGetValue(flow, out var f) && f.Steps is [{ StepType: var t }] && LoadStepTypes.FirstOrDefault(kv => kv.Value == t).Key is { } k ? k : null;

    private static FlowDef BuildLoad(string name, string kind) =>
        new(name, [new StepDef("main", LoadStepTypes[kind], true, [])]);

    public static FlowDef Get(string name) =>
        Flows.TryGetValue(name, out var f) ? f : throw new ArgumentException($"unknown flow '{name}'");

    public static bool Exists(string name) => Flows.ContainsKey(name);

    private static FlowDef Build(string name)
    {
        var steps = new List<StepDef>
        {
            new("a", "work", true, []),
            new("b1", "work", true, ["a"]),
            new("b2", "work", false, ["a"]),
        };
        var previous = new List<string> { "b1", "b2" };
        for (var i = 0; i < LoopIterations; i++)
        {
            var key = $"c{i}";
            steps.Add(new StepDef(key, "work", true, previous));
            previous = [key];
        }
        steps.Add(new StepDef("d", "work", false, previous));
        return new FlowDef(name, steps);
    }

    // Deterministic per step so every attempt of a step gets the same input.
    public static int StepSleepMs(string runId, string stepKey, int minMs, int maxMs)
    {
        var h = 17;
        foreach (var ch in runId + "/" + stepKey) h = unchecked(h * 31 + ch);
        return minMs + (int)((uint)h % (uint)Math.Max(1, maxMs - minMs));
    }
}
