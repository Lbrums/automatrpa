using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Diagnostics;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Flow.Semantics;

namespace AutomatRpa.Flow;

/// <summary>The result of validating a flow file.</summary>
/// <param name="NormalizedText">The file as UTF-8 text with LF line ends, the content of a flow version
/// (ADR-005); null when the file could not be decoded.</param>
/// <param name="ContentHash"><c>sha256:</c> and the hex of <see cref="NormalizedText"/>: the identity of the content
/// (CA-025.6, CA-027.4); null with the text.</param>
/// <param name="Document">The typed document; null unless the flow is valid.</param>
/// <param name="Diagnostics">Errors, sorted by position; empty when the flow is valid.</param>
public sealed record FlowValidationResult(string? NormalizedText, string? ContentHash, JsonObject? Document, IReadOnlyList<FlowDiagnostic> Diagnostics)
{
    /// <summary>Whether the flow is valid.</summary>
    public bool IsValid => Diagnostics.Count == 0;
}

/// <summary>The single flow validator of ADR-005 (option I): the structural phase, then, on a structurally valid
/// file, the semantic phase. The core at publication, the CLI and the SDK (through the CLI) and the IDE (through
/// the API) all call this class, so they give the same result for the same file and catalog (CA-001.3, CA-025.2).</summary>
public sealed class FlowValidator
{
    private readonly FlowStructureValidator structure;
    private readonly FlowSemanticValidator semantics;

    /// <summary>Creates the validator over the embedded schemas and the CEL checker.</summary>
    public FlowValidator(IStepTypeCatalog catalog, int maxBytes = FlowStructureValidator.DefaultMaxBytes)
        : this(catalog, new CelExpressionChecker(), maxBytes)
    {
    }

    /// <summary>Creates the validator over the embedded schemas and the CEL checker, with the published flows that
    /// subflow calls are checked against.</summary>
    public FlowValidator(IStepTypeCatalog catalog, IFlowCatalog flows, int maxBytes = FlowStructureValidator.DefaultMaxBytes)
        : this(catalog, new CelExpressionChecker(), maxBytes, flows)
    {
        ArgumentNullException.ThrowIfNull(flows);
    }

    /// <summary>Creates the validator.</summary>
    /// <param name="catalog">The step types of the environment.</param>
    /// <param name="expressions">The expression checker.</param>
    /// <param name="maxBytes">The largest file accepted.</param>
    /// <param name="flows">The published flows of the environment, for subflow calls; null (local validation)
    /// skips the check of the called flow and of its parameters.</param>
    public FlowValidator(IStepTypeCatalog catalog, IExpressionChecker expressions, int maxBytes = FlowStructureValidator.DefaultMaxBytes, IFlowCatalog? flows = null)
    {
        structure = new FlowStructureValidator(maxBytes);
        semantics = new FlowSemanticValidator(catalog, expressions, flows);
    }

    /// <summary>Validates the flow file <paramref name="content"/>; <paramref name="file"/> only names it in the
    /// diagnostics.</summary>
    public FlowValidationResult Validate(string file, ReadOnlySpan<byte> content)
    {
        var structural = structure.Validate(file, content);
        var hash = structural.NormalizedText is { } text ? Hash(text) : null;
        if (!structural.IsValid)
        {
            return new FlowValidationResult(structural.NormalizedText, hash, null, structural.Diagnostics);
        }

        var document = (System.Text.Json.Nodes.JsonObject)structural.Document!;
        var diagnostics = semantics.Validate(file, document, structural.Source!);
        return new FlowValidationResult(structural.NormalizedText, hash, diagnostics.Count == 0 ? document : null, diagnostics);
    }

    /// <summary>The content identity of a normalized flow text: <c>sha256:</c> and 64 lowercase hex digits.</summary>
    public static string Hash(string normalizedText)
    {
        ArgumentNullException.ThrowIfNull(normalizedText);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedText)));
    }
}
