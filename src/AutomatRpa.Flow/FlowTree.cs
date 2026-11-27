using System.Globalization;
using System.Text.Json.Nodes;

namespace AutomatRpa.Flow;

/// <summary>Walks the tree of a valid flow document (ADR-005, "Estrutura"): the nodes of the main sequence and of
/// the final action, and the sequences each block holds. Only the structure is followed, never the values a node
/// carries (an input object holding an <c>id</c> or a <c>uses</c> member is data, not a node).</summary>
public static class FlowTree
{
    private static readonly string[] Kinds = ["uses", "choose", "parallel", "foreach", "try", "stop", "flow"];

    /// <summary>The kind of a node: <c>uses</c> for a step, otherwise the block's key (<c>choose</c>,
    /// <c>parallel</c>, <c>foreach</c>, <c>try</c>, <c>stop</c>, or <c>flow</c> for a subflow).</summary>
    public static string Kind(JsonObject node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return Kinds.First(node.ContainsKey);
    }

    /// <summary>Every node of <paramref name="document"/>, depth first in document order: the main sequence, then
    /// the final action.</summary>
    public static IEnumerable<JsonObject> Nodes(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var roots = new List<JsonArray> { document["steps"]!.AsArray() };
        if (document["finally"]?["steps"] is JsonArray final)
        {
            roots.Add(final);
        }

        return roots.SelectMany(Walk);
    }

    /// <summary>The sequences a node holds, each with its JSON pointer relative to the node (for example
    /// <c>/choose/1/otherwise/steps</c>); none for a step, a stop or a subflow.</summary>
    public static IEnumerable<(JsonArray Steps, string Pointer)> Sequences(JsonObject node)
    {
        ArgumentNullException.ThrowIfNull(node);
        switch (Kind(node))
        {
            case "choose":
                var branches = node["choose"]!.AsArray();
                for (var i = 0; i < branches.Count; i++)
                {
                    var branch = (JsonObject)branches[i]!;
                    var at = Index("/choose", i);
                    if (branch["steps"] is JsonArray steps)
                    {
                        yield return (steps, $"{at}/steps");
                    }
                    else
                    {
                        yield return Body(branch["otherwise"], $"{at}/otherwise");
                    }
                }

                break;
            case "parallel":
                var parallel = node["parallel"]!["branches"]!.AsArray();
                for (var i = 0; i < parallel.Count; i++)
                {
                    yield return (parallel[i]!["steps"]!.AsArray(), $"{Index("/parallel/branches", i)}/steps");
                }

                break;
            case "foreach":
                yield return (node["foreach"]!["steps"]!.AsArray(), "/foreach/steps");
                break;
            case "try":
                yield return (node["try"]!["steps"]!.AsArray(), "/try/steps");
                yield return Body(node["try"]!["catch"], "/try/catch");
                break;
        }
    }

    /// <summary>The steps of a body in the short form (a sequence) or the long form (<c>steps</c> and
    /// <c>outputs</c>).</summary>
    private static (JsonArray Steps, string Pointer) Body(JsonNode? body, string pointer) =>
        body is JsonArray steps ? (steps, pointer) : (body!["steps"]!.AsArray(), $"{pointer}/steps");

    private static IEnumerable<JsonObject> Walk(JsonArray sequence)
    {
        foreach (var node in sequence.OfType<JsonObject>())
        {
            yield return node;
            foreach (var inner in Sequences(node).SelectMany(s => Walk(s.Steps)))
            {
                yield return inner;
            }
        }
    }

    private static string Index(string pointer, int i) => string.Create(CultureInfo.InvariantCulture, $"{pointer}/{i}");
}
