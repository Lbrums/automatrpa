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

    private static readonly Dictionary<string, FlowDef> Flows = Names.ToDictionary(n => n, Build);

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
