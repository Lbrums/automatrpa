using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Flow.Semantics;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Catalog;

/// <summary>Why a step's outputs do not match its manifest (CA-004.6).</summary>
public enum OutputProblemKind
{
    /// <summary>The outputs are not one JSON object.</summary>
    NotAnObject,

    /// <summary>The manifest declares the output and the step did not return it.</summary>
    Missing,

    /// <summary>The step returned an output its manifest does not declare.</summary>
    Undeclared,

    /// <summary>The value is not of the declared type in the value encoding (values/v1, Q-ST.1).</summary>
    WrongType,
}

/// <summary>One mismatch: the output's name (empty for <see cref="OutputProblemKind.NotAnObject"/>), what is wrong
/// and the declared type. Never the value: it is untrusted and may hold data that must not reach a log (T-09).</summary>
public sealed record OutputProblem(string Output, OutputProblemKind Kind, string Expected);

/// <summary>Checks the outputs a step returned against its manifest, with the same value encoding the flow and
/// the protocol use (DEC-89, step-contract.md sections 2 and 4). The core runs it on every successful result:
/// a mismatch makes the step fail as permanent (CA-004.6).</summary>
public static class StepOutputs
{
    private static readonly JsonDocumentOptions Strict = new() { MaxDepth = 64 };

    /// <summary>Whether <paramref name="value"/> is a value of <paramref name="type"/> in the value encoding
    /// (values/v1), as outputs and persistent state are checked (CA-004.6, RF-028).</summary>
    public static bool Fits(FlowType type, JsonNode? value) => ValueLiterals.Fits(type, value);

    /// <summary>The mismatches between <paramref name="outputsJson"/> and the manifest's outputs; empty when they
    /// match. Every declared output must be present and no other may be. A table output is checked as a table
    /// value (its file and row count); its rows are checked against the columns where the core loads them.</summary>
    public static IReadOnlyList<OutputProblem> Check(StepTypeManifest manifest, string? outputsJson)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        JsonObject outputs;
        try
        {
            if (JsonNode.Parse(string.IsNullOrEmpty(outputsJson) ? "{}" : outputsJson, documentOptions: Strict) is not JsonObject parsed)
            {
                return [new OutputProblem(string.Empty, OutputProblemKind.NotAnObject, "object")];
            }

            outputs = parsed;
        }
        catch (JsonException)
        {
            return [new OutputProblem(string.Empty, OutputProblemKind.NotAnObject, "object")];
        }

        var problems = new List<OutputProblem>();
        foreach (var (name, type) in manifest.Outputs.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            if (!outputs.TryGetPropertyValue(name, out var value))
            {
                problems.Add(new OutputProblem(name, OutputProblemKind.Missing, type.ToString()));
            }
            else if (!ValueLiterals.Fits(type, value))
            {
                problems.Add(new OutputProblem(name, OutputProblemKind.WrongType, type.ToString()));
            }
        }

        foreach (var name in outputs.Select(o => o.Key).Where(n => !manifest.Outputs.ContainsKey(n)).Order(StringComparer.Ordinal))
        {
            problems.Add(new OutputProblem(name, OutputProblemKind.Undeclared, string.Empty));
        }

        return problems;
    }
}
