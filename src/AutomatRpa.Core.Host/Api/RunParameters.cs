using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Flow;
using AutomatRpa.Flow.Semantics;

namespace AutomatRpa.Core.Host.Api;

/// <summary>The parameters of a run checked against the flow version that runs (CA-010.1): by <c>POST /runs</c>,
/// by a schedule when it is saved and again at each of its fires (RF-007).</summary>
internal static class RunParameters
{
    /// <summary>The parameters checked against the flow's declarations: unknown names, missing required ones and
    /// values of the wrong type are refused; declared defaults fill the others.</summary>
    public static (List<RunParameterValue> Values, JsonArray Problems) Check(string content, JsonObject given)
    {
        ArgumentNullException.ThrowIfNull(given);
        var declared = new FlowStructureValidator().Validate("flow", Encoding.UTF8.GetBytes(content)).Document?["params"] as JsonObject ?? [];
        var values = new List<RunParameterValue>();
        var problems = new JsonArray();
        foreach (var (name, _) in given)
        {
            if (!declared.ContainsKey(name))
            {
                problems.Add(Diagnostic("params.invalid", $"parameters.{name}", "the flow declares no such parameter"));
            }
        }

        foreach (var (name, spec) in declared.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var type = spec?["type"] is JsonValue t && t.TryGetValue<string>(out var text) ? text : "object";
            if (given.TryGetPropertyValue(name, out var value))
            {
                if (!FlowValues.Fits(type, value))
                {
                    problems.Add(Diagnostic("params.invalid", $"parameters.{name}", $"the value is not a {type}"));
                    continue;
                }

                values.Add(new RunParameterValue(name, type, value?.ToJsonString() ?? "null"));
            }
            else if (spec?["default"] is { } fallback)
            {
                values.Add(new RunParameterValue(name, type, fallback.ToJsonString()));
            }
            else if (spec?["required"] is JsonValue required && required.TryGetValue<bool>(out var isRequired) && isRequired)
            {
                problems.Add(Diagnostic("params.invalid", $"parameters.{name}", "the parameter is required"));
            }
        }

        return (values, problems);
    }

    /// <summary>The hash of the parameters, over their canonical JSON (names in order).</summary>
    public static string Hash(List<RunParameterValue> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var canonical = new JsonObject();
        foreach (var parameter in parameters.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            canonical[parameter.Name] = JsonNode.Parse(parameter.ValueJson);
        }

        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToJsonString())));
    }

    private static JsonObject Diagnostic(string code, string path, string message) => new() { ["code"] = code, ["path"] = path, ["message"] = message };
}
