using System.Text.Json.Nodes;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Semantics;

/// <summary>Checks a value given at a trigger against the type its flow declares, with the same published value
/// encoding the validator uses for literals (DEC-89; CA-010.1).</summary>
public static class FlowValues
{
    /// <summary>Whether <paramref name="value"/> is a valid value of the flow type named <paramref name="type"/>;
    /// false for an unknown type.</summary>
    public static bool Fits(string? type, JsonNode? value) => FlowType.Parse(type) is { } parsed && ValueLiterals.Fits(parsed, value);
}
