using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Catalog;

/// <summary>A parameter a published flow declares.</summary>
/// <param name="Type">Its type.</param>
/// <param name="Required">Whether a caller must give it (and it has no default).</param>
public sealed record FlowParameter(FlowType Type, bool Required);

/// <summary>What a subflow call needs from a published flow version (ADR-005, "Subfluxo"; DEC-20): its key, its
/// version, its parameters and the names of its outputs. Flow outputs are expressions without a declared type,
/// so the caller sees them as <see cref="FlowType.Dynamic"/>.</summary>
/// <param name="Key">The flow's identifier.</param>
/// <param name="Version">The published version number.</param>
/// <param name="Parameters">Parameters by name.</param>
/// <param name="Outputs">Output names.</param>
public sealed record FlowSignature(string Key, int Version, IReadOnlyDictionary<string, FlowParameter> Parameters, IReadOnlyList<string> Outputs)
{
    /// <summary>The reference a flow writes: <c>key@version</c>.</summary>
    public string Reference => FormattableString.Invariant($"{Key}@{Version}");
}

/// <summary>The published flows a subflow node can call: the flows of the environment (RF-002, DEC-20). The
/// validator only reads it. Without one (local validation by the CLI), the validator does not check that the
/// called flow exists nor its parameters.</summary>
public interface IFlowCatalog
{
    /// <summary>The signature of <paramref name="key"/> at exactly <paramref name="version"/>, or null.</summary>
    FlowSignature? Find(string key, int version);

    /// <summary>The published versions of <paramref name="key"/>, ascending; empty when the key is unknown.</summary>
    IReadOnlyList<int> Versions(string key);
}

/// <summary>A flow catalog held in memory, for tests and local tools.</summary>
public sealed class InMemoryFlowCatalog : IFlowCatalog
{
    private readonly Dictionary<string, FlowSignature> flows;

    /// <summary>Creates the catalog.</summary>
    public InMemoryFlowCatalog(IEnumerable<FlowSignature> flows)
    {
        ArgumentNullException.ThrowIfNull(flows);
        this.flows = flows.ToDictionary(f => f.Reference, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public FlowSignature? Find(string key, int version) => flows.GetValueOrDefault(FormattableString.Invariant($"{key}@{version}"));

    /// <inheritdoc />
    public IReadOnlyList<int> Versions(string key) => flows.Values.Where(f => f.Key == key).Select(f => f.Version).Order().ToList();
}
