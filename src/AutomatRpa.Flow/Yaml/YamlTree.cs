namespace AutomatRpa.Flow.Yaml;

/// <summary>A position in the file, 1-based.</summary>
/// <param name="Line">Line.</param>
/// <param name="Column">Column.</param>
public readonly record struct SourcePosition(int Line, int Column);

/// <summary>A node of a document read by <see cref="RestrictedYamlLoader"/>: only mappings with text keys,
/// sequences and scalars, each with its position. Anchors, aliases and tags never reach this tree.</summary>
public abstract record YamlNode(SourcePosition Position);

/// <summary>A scalar, kept as the text of the file.</summary>
/// <param name="Position">Where the value starts.</param>
/// <param name="Value">The text.</param>
/// <param name="Plain">True when it had no quotes and was not a block scalar: only then may it be typed as a
/// number, a boolean or null (ADR-005).</param>
public sealed record YamlScalar(SourcePosition Position, string Value, bool Plain) : YamlNode(Position);

/// <summary>A sequence.</summary>
public sealed record YamlSequence(SourcePosition Position, IReadOnlyList<YamlNode> Items) : YamlNode(Position);

/// <summary>One member of a mapping.</summary>
/// <param name="Key">The key text.</param>
/// <param name="KeyPosition">Where the key starts.</param>
/// <param name="Value">The value.</param>
public sealed record YamlMember(string Key, SourcePosition KeyPosition, YamlNode Value);

/// <summary>A mapping, in file order, with unique keys.</summary>
public sealed record YamlMapping(SourcePosition Position, IReadOnlyList<YamlMember> Members) : YamlNode(Position);
