using System.Collections.Concurrent;
using AutomatRpa.Abstractions.Attempts;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Core.Orchestration.Attempts;

/// <summary>What the core decides about the outputs of a successful attempt (CA-004.6).</summary>
/// <param name="FailureCategory">Null when the outputs match; otherwise the RF-003 category the attempt fails
/// with: <c>permanent</c> for outputs that do not match the manifest (the step's fault, a retry cannot fix it),
/// <c>internal</c> when the core cannot read the manifest (the platform's fault).</param>
/// <param name="Cause">The stable cause code of the state change.</param>
/// <param name="Problems">The mismatches, by output name, without values.</param>
/// <param name="Outputs">When the outputs match: each one with its declared type and its value as sent, in name
/// order, ready for the run store.</param>
/// <param name="Variable">When a state write was refused (RF-028): the variable, never its value.</param>
internal sealed record OutputVerdict(string? FailureCategory, string Cause, IReadOnlyList<OutputProblem> Problems, IReadOnlyList<StepOutputValue> Outputs, string? Variable = null)
{
    public static readonly OutputVerdict Matches = new(null, "result", [], []);

    /// <summary>The error details of a failure found in the attempt's files (RF-010), a JSON object, or null.</summary>
    public string? Details { get; init; }

    /// <summary>The outputs are already in the run store, written with their files (RF-010).</summary>
    public bool Stored { get; init; }

    /// <summary>The ids of the artifacts written with the outputs, for their location (DEC-131).</summary>
    public IReadOnlyList<string> ArtifactIds { get; init; } = [];
}

/// <summary>Checks a step's outputs against the manifest of its step type version (CA-004.6, DEC-89), with the
/// flow validator's value encoding (ADR-005: one validator). Manifests are immutable, so each is parsed once.</summary>
internal sealed class StepOutputCheck(IStepTypeFacts stepTypes)
{
    private readonly ConcurrentDictionary<string, StepTypeManifest?> manifests = new(StringComparer.Ordinal);

    /// <summary>The parsed manifest of a step type version, or null when it cannot be read.</summary>
    public StepTypeManifest? Manifest(string? stepTypeVersionId) => stepTypeVersionId is null ? null : manifests.GetOrAdd(stepTypeVersionId, Load);

    /// <summary>Checks the outputs; an output in <paramref name="spilled"/> went over the inline limit and is checked
    /// as an artifact value (Q-AG.1, CA-010.3), its file later as its declared type.</summary>
    public OutputVerdict Check(string? stepTypeVersionId, string outputsJson, IReadOnlyCollection<string>? spilled = null)
    {
        var manifest = Manifest(stepTypeVersionId);
        if (manifest is null)
        {
            return new OutputVerdict("internal", "manifest_unavailable", [], []);
        }

        if (spilled is { Count: > 0 })
        {
            manifest = manifest with
            {
                Outputs = manifest.Outputs.ToDictionary(o => o.Key, o => spilled.Contains(o.Key) ? FlowType.ArtifactType : o.Value, StringComparer.Ordinal),
            };
        }

        var problems = StepOutputs.Check(manifest, outputsJson);
        if (problems.Count > 0)
        {
            return new OutputVerdict("permanent", "outputs_mismatch", problems, []);
        }

        var values = string.IsNullOrEmpty(outputsJson) ? [] : JsonNode.Parse(outputsJson)!.AsObject();
        return OutputVerdict.Matches with
        {
            Outputs = [.. values.OrderBy(o => o.Key, StringComparer.Ordinal)
                .Select(o => new StepOutputValue(o.Key, manifest.Outputs[o.Key].ToString(), o.Value!.ToJsonString()))],
        };
    }

    private StepTypeManifest? Load(string stepTypeVersionId)
    {
        var json = stepTypes.Manifest(stepTypeVersionId);
        if (json is null)
        {
            return null;
        }

        try
        {
            return StepTypeManifest.Parse(json);
        }
        catch (Exception error) when (error is ArgumentException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
