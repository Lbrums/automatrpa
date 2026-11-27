namespace AutomatRpa.Flow.Types;

/// <summary>A type of RF-004, with the names of the flow format (ADR-005, DEC-89): a scalar, <c>object</c>,
/// <c>table</c>, <c>artifact</c>, or <c>list&lt;T&gt;</c> of one of them.</summary>
/// <param name="Kind">The type name, or <c>list</c>.</param>
/// <param name="Item">The item type of a list.</param>
public sealed record FlowType(string Kind, FlowType? Item = null)
{
    /// <summary>The names a non-list type can have.</summary>
    public static readonly IReadOnlyList<string> Names = ["string", "int", "decimal", "bool", "datetime", "object", "table", "artifact"];

    /// <summary>Text.</summary>
    public static readonly FlowType StringType = new("string");

    /// <summary>64-bit integer.</summary>
    public static readonly FlowType IntType = new("int");

    /// <summary>Exact decimal, carried as text.</summary>
    public static readonly FlowType DecimalType = new("decimal");

    /// <summary>Boolean.</summary>
    public static readonly FlowType BoolType = new("bool");

    /// <summary>Instant with offset (RFC 3339), carried as text.</summary>
    public static readonly FlowType DateTimeType = new("datetime");

    /// <summary>JSON object.</summary>
    public static readonly FlowType ObjectType = new("object");

    /// <summary>Table, carried as a file.</summary>
    public static readonly FlowType TableType = new("table");

    /// <summary>Artifact, carried as a file.</summary>
    public static readonly FlowType ArtifactType = new("artifact");

    /// <summary>A list whose items are only known at run time (an expression result such as <c>list&lt;dyn&gt;</c>).</summary>
    public static readonly FlowType AnyList = new("list");

    /// <summary>A value whose type is only known at run time (CEL <c>dyn</c>): the environment configuration and
    /// the outputs of a subflow (ADR-005). It is not a type a flow can declare, so <see cref="Parse"/> never returns
    /// it; the expression checker and evaluator treat it as CEL <c>dyn</c>, carried as JSON.</summary>
    public static readonly FlowType Dynamic = new("dyn");

    /// <summary>Whether this is <see cref="Dynamic"/>.</summary>
    public bool IsDynamic => Kind == "dyn";

    /// <summary>Whether this is a list.</summary>
    public bool IsList => Kind == "list";

    /// <summary>Whether the value is a scalar that can be written into a text.</summary>
    public bool IsScalar => Kind is "string" or "int" or "decimal" or "bool" or "datetime";

    /// <summary>A list of <paramref name="item"/>.</summary>
    public static FlowType ListOf(FlowType item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.IsList)
        {
            throw new ArgumentException("lists of lists are not a type of the format", nameof(item));
        }

        return new FlowType("list", item);
    }

    /// <summary>Parses a type name such as <c>decimal</c> or <c>list&lt;int&gt;</c>; null when it is not one.</summary>
    public static FlowType? Parse(string? name)
    {
        if (name is null)
        {
            return null;
        }

        if (name.StartsWith("list<", StringComparison.Ordinal) && name.EndsWith('>'))
        {
            var item = name[5..^1];
            return Names.Contains(item) ? ListOf(new FlowType(item)) : null;
        }

        return Names.Contains(name) ? new FlowType(name) : null;
    }

    /// <inheritdoc />
    public override string ToString() => IsList ? $"list<{Item?.ToString() ?? "dyn"}>" : Kind;
}
