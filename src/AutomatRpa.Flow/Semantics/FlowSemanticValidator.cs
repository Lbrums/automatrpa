using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Diagnostics;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Flow.Json;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Semantics;

/// <summary>The semantic phase of the flow validator (ADR-005): what the JSON Schema cannot say. It runs on a
/// document that passed the structural phase.
/// <para>In this release (M1) it covers a flow made of a sequence of steps:</para>
/// <list type="bullet">
/// <item>unique identifiers;</item>
/// <item>step types with their exact version in the catalog;</item>
/// <item>inputs and credentials against the manifest;</item>
/// <item>literals in the value encoding (DEC-89);</item>
/// <item>every expression checked against the parameters, the run and the outputs of the earlier steps, and
/// its type against the input it feeds.</item>
/// </list>
/// <para>The constructs that later milestones deliver (blocks, the final action, flow state, retry of a step or
/// of the whole run) are refused with <see cref="DiagnosticCodes.FlowNotAvailable"/>, so nothing is accepted that the engine of
/// this release cannot run (Delivery plan, M1 and M4).</para></summary>
public sealed class FlowSemanticValidator
{
    /// <summary>What a run exposes to expressions (ADR-005, "Contexto disponível").</summary>
    public static readonly IReadOnlyDictionary<string, FlowType> RunContext = new Dictionary<string, FlowType>(StringComparer.Ordinal)
    {
        ["run.id"] = FlowType.StringType,
        ["run.flow_id"] = FlowType.StringType,
        ["run.flow_version"] = FlowType.IntType,
        ["run.environment"] = FlowType.StringType,
        ["run.trigger_kind"] = FlowType.StringType,
        ["run.started_at"] = FlowType.DateTimeType,
    };

    private static readonly string[] Blocks = ["choose", "parallel", "foreach", "try", "stop", "flow"];

    private readonly IStepTypeCatalog catalog;
    private readonly IExpressionChecker expressions;

    /// <summary>Creates the validator.</summary>
    public FlowSemanticValidator(IStepTypeCatalog catalog, IExpressionChecker expressions)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(expressions);
        this.catalog = catalog;
        this.expressions = expressions;
    }

    /// <summary>Validates <paramref name="document"/>, whose positions come from <paramref name="source"/>.</summary>
    public IReadOnlyList<FlowDiagnostic> Validate(string file, JsonObject document, YamlJsonDocument source)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(source);
        var run = new Pass(file, source, catalog, expressions);
        run.Flow(document);
        return run.Diagnostics
            .OrderBy(d => d.Line).ThenBy(d => d.Column).ThenBy(d => d.Code, StringComparer.Ordinal)
            .ToList();
    }

    private sealed class Pass(string file, YamlJsonDocument source, IStepTypeCatalog catalog, IExpressionChecker expressions)
    {
        private readonly Dictionary<string, FlowType> context = new(RunContext, StringComparer.Ordinal);
        private readonly Dictionary<string, string> allSteps = new(StringComparer.Ordinal);

        // Ids of a construct already refused (not available, or a step type the catalog lacks): references to them
        // are not reported again.
        private readonly HashSet<string> unavailable = new(StringComparer.Ordinal);
        private bool stateRefused;

        public List<FlowDiagnostic> Diagnostics { get; } = [];

        public void Flow(JsonObject flow)
        {
            foreach (var later in new[] { "finally", "state" })
            {
                if (flow.ContainsKey(later))
                {
                    NotAvailable($"/{later}", later, key: true);
                    Ids(flow[later], unavailable);
                }
            }

            stateRefused = flow.ContainsKey("state");

            if (flow["run"]?["on_failure"] is not null)
            {
                NotAvailable("/run/on_failure", "run.on_failure", key: true);
            }

            if (flow["params"] is JsonObject parameters)
            {
                foreach (var (name, spec) in parameters)
                {
                    var type = FlowType.Parse((string?)spec!["type"])!;
                    context[$"params.{name}"] = type;
                    var pointer = $"/params/{JsonPointer.Escape(name)}/default";
                    if (spec["default"] is { } value && !Literal(type, value, pointer))
                    {
                        Report(DiagnosticCodes.FlowTypeMismatch, pointer, ("expected", type.ToString()), ("actual", Describe(value)));
                    }
                }
            }

            var steps = flow["steps"]!.AsArray();
            CollectIds(steps, "/steps");
            for (var i = 0; i < steps.Count; i++)
            {
                Node((JsonObject)steps[i]!, $"/steps/{i}");
            }

            if (flow["outputs"] is JsonObject outputs)
            {
                foreach (var (name, value) in outputs)
                {
                    Value(null, value, $"/outputs/{JsonPointer.Escape(name)}");
                }
            }
        }

        /// <summary>Every node id in the flow, blocks included, is unique (ADR-005).</summary>
        private void CollectIds(JsonNode? node, string pointer)
        {
            switch (node)
            {
                case JsonArray items:
                    for (var i = 0; i < items.Count; i++)
                    {
                        CollectIds(items[i], string.Create(CultureInfo.InvariantCulture, $"{pointer}/{i}"));
                    }

                    break;
                case JsonObject o:
                    if (o["id"] is JsonValue id && id.GetValueKind() == JsonValueKind.String && (o.ContainsKey("uses") || Blocks.Any(o.ContainsKey)))
                    {
                        var name = (string)id!;
                        if (allSteps.TryGetValue(name, out var first))
                        {
                            Report(DiagnosticCodes.FlowDuplicateId, $"{pointer}/id", ("id", name),
                                ("first_line", source.Locate(first).Value.Line.ToString(CultureInfo.InvariantCulture)));
                        }
                        else
                        {
                            allSteps[name] = $"{pointer}/id";
                        }
                    }

                    foreach (var (key, child) in o)
                    {
                        CollectIds(child, $"{pointer}/{JsonPointer.Escape(key)}");
                    }

                    break;
            }
        }

        private void Node(JsonObject node, string pointer)
        {
            var block = Blocks.FirstOrDefault(node.ContainsKey);
            if (block is not null)
            {
                NotAvailable(pointer, block == "flow" ? "subflow" : block, key: false);
                Ids(node, unavailable);
                return;
            }

            // The engine gives each step one attempt until M4 (RF-003, DEC-92).
            if (node.ContainsKey("retry"))
            {
                NotAvailable($"{pointer}/retry", "retry", key: true);
            }

            var id = (string)node["id"]!;
            var uses = (string)node["uses"]!;
            var at = uses.LastIndexOf('@');
            var (name, version) = (uses[..at], uses[(at + 1)..]);
            var manifest = catalog.Find(name, version);
            if (manifest is null)
            {
                // Its outputs are unknown: references to them would only repeat this error.
                unavailable.Add(id);
                var versions = catalog.Versions(name);
                if (versions.Count == 0)
                {
                    Report(DiagnosticCodes.FlowUnknownStepType, $"{pointer}/uses", ("step_type", name));
                }
                else
                {
                    Report(DiagnosticCodes.FlowUnknownStepVersion, $"{pointer}/uses", ("step_type", name), ("version", version),
                        ("published", string.Join(", ", versions)));
                }
            }
            else
            {
                Inputs(manifest, node["with"] as JsonObject, pointer);
                Credentials(manifest, node["credentials"] as JsonObject, pointer);
            }

            // Later steps see this one's outputs; its own expressions do not (only earlier steps are visible).
            context[$"steps.{id}.status"] = FlowType.StringType;
            foreach (var (output, type) in manifest?.Outputs ?? new Dictionary<string, FlowType>())
            {
                context[$"steps.{id}.outputs.{output}"] = type;
            }
        }

        private void Inputs(StepTypeManifest manifest, JsonObject? with, string pointer)
        {
            foreach (var (input, spec) in manifest.Inputs.Where(i => i.Value.Required && i.Value.Default is null))
            {
                if (with is null || !with.ContainsKey(input))
                {
                    Report(DiagnosticCodes.FlowMissingInput, with is null ? pointer : $"{pointer}/with", ("input", input), ("step_type", manifest.Reference));
                }
            }

            foreach (var (input, value) in with ?? [])
            {
                var at = $"{pointer}/with/{JsonPointer.Escape(input)}";
                if (!manifest.Inputs.TryGetValue(input, out var spec))
                {
                    Report(DiagnosticCodes.FlowUnknownInput, at, key: true, ("input", input),
                        ("expected", string.Join(", ", manifest.Inputs.Keys.Order(StringComparer.Ordinal))));
                    continue;
                }

                Value(spec.Type, value, at);
            }
        }

        private void Credentials(StepTypeManifest manifest, JsonObject? bound, string pointer)
        {
            foreach (var (credential, _) in manifest.Credentials.Where(c => c.Value.Required))
            {
                if (bound is null || !bound.ContainsKey(credential))
                {
                    Report(DiagnosticCodes.FlowMissingCredential, bound is null ? pointer : $"{pointer}/credentials",
                        ("credential", credential), ("step_type", manifest.Reference));
                }
            }

            foreach (var (credential, _) in bound ?? [])
            {
                if (!manifest.Credentials.ContainsKey(credential))
                {
                    Report(DiagnosticCodes.FlowUnknownCredential, $"{pointer}/credentials/{JsonPointer.Escape(credential)}", key: true,
                        ("credential", credential), ("step_type", manifest.Reference),
                        ("declared", string.Join(", ", manifest.Credentials.Keys.Order(StringComparer.Ordinal))));
                }
            }
        }

        /// <summary>Checks a value that feeds <paramref name="expected"/> (null: any type, as for flow outputs).</summary>
        private void Value(FlowType? expected, JsonNode? value, string pointer)
        {
            switch (value)
            {
                case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                    Text(expected, (string)v!, pointer);
                    return;
                case JsonArray items when expected is null || expected.IsList:
                    for (var i = 0; i < items.Count; i++)
                    {
                        Value(expected?.Item, items[i], string.Create(CultureInfo.InvariantCulture, $"{pointer}/{i}"));
                    }

                    return;
                case JsonObject members when expected is null || expected.Kind is "object" or "artifact" or "table":
                    // A fixed object may hold expressions in its values; their types are free.
                    foreach (var (key, member) in members)
                    {
                        Value(null, member, $"{pointer}/{JsonPointer.Escape(key)}");
                    }

                    if (expected is not null && expected.Kind != "object" && !ValueLiterals.Fits(expected, Unescaped(value)))
                    {
                        Report(DiagnosticCodes.FlowTypeMismatch, pointer, ("expected", expected.ToString()), ("actual", "object"));
                    }

                    return;
            }

            if (expected is not null && !Literal(expected, value, pointer))
            {
                Report(DiagnosticCodes.FlowTypeMismatch, pointer, ("expected", expected.ToString()), ("actual", Describe(value)));
            }
        }

        private void Text(FlowType? expected, string text, string pointer)
        {
            var template = ExpressionTemplate.Parse(text);
            if (template.UnclosedAt >= 0)
            {
                Report(DiagnosticCodes.ExpressionUnclosed, pointer, ("offset", (template.UnclosedAt + 1).ToString(CultureInfo.InvariantCulture)));
                return;
            }

            if (template.Expressions.Count == 0)
            {
                if (expected is not null && !Literal(expected, JsonValue.Create(template.Literal), pointer))
                {
                    Report(DiagnosticCodes.FlowTypeMismatch, pointer, ("expected", expected.ToString()), ("actual", "string"));
                }

                return;
            }

            var results = template.Expressions.Select(e => (Expression: e, Check: Expression(e, pointer))).ToList();
            if (template.IsWholeExpression)
            {
                var check = results[0].Check;
                if (check is { Issues.Count: 0 } && expected is not null && !Compatible(expected, check))
                {
                    Report(DiagnosticCodes.FlowTypeMismatch, pointer, ("expected", expected.ToString()), ("actual", check.Description));
                }

                return;
            }

            // Interpolation produces text, and only scalars can be written into a text.
            foreach (var (_, check) in results.Where(r => r.Check.Issues.Count == 0))
            {
                if (check.Kind == ResultKind.Unsupported || check.Type is { IsScalar: false })
                {
                    Report(DiagnosticCodes.FlowNotInterpolable, pointer, ("type", check.Description));
                }
            }

            if (expected is not null && expected.Kind != "string")
            {
                Report(DiagnosticCodes.FlowTypeMismatch, pointer, ("expected", expected.ToString()), ("actual", "string"));
            }
        }

        private ExpressionCheck Expression(TemplateExpression expression, string pointer)
        {
            var check = expressions.Check(expression.Source, context);
            foreach (var issue in check.Issues)
            {
                var offset = ("offset", (expression.Offset + issue.Offset + 1).ToString(CultureInfo.InvariantCulture));
                switch (issue.Problem)
                {
                    case ExpressionProblem.TooLong:
                        Report(DiagnosticCodes.ExpressionTooLong, pointer, ("limit", issue.Name));
                        break;
                    case ExpressionProblem.Undefined when Suppressed(issue.Name):
                        break;
                    case ExpressionProblem.Undefined when issue.Name.StartsWith("config.", StringComparison.Ordinal):
                        NotAvailable(pointer, "config", key: false);
                        break;
                    case ExpressionProblem.Undefined when NotVisible(issue.Name) is { } step:
                        Report(DiagnosticCodes.ExpressionStepNotVisible, pointer, ("step", step), offset);
                        break;
                    case ExpressionProblem.Undefined:
                        Report(DiagnosticCodes.ExpressionUndefined, pointer, ("name", issue.Name), offset);
                        break;
                    case ExpressionProblem.NoOverload:
                        Report(DiagnosticCodes.ExpressionNoOverload, pointer, ("operator", issue.Name), ("types", issue.Types), offset);
                        break;
                    case ExpressionProblem.Syntax:
                        Report(DiagnosticCodes.ExpressionSyntax, pointer, offset);
                        break;
                    default:
                        Report(DiagnosticCodes.ExpressionInvalid, pointer, offset);
                        break;
                }
            }

            return check;
        }

        /// <summary>Whether a name belongs to a construct already refused as not available.</summary>
        private bool Suppressed(string name)
        {
            var parts = name.Split('.');
            return (parts[0] == "state" && stateRefused) || (parts.Length >= 2 && parts[0] == "steps" && unavailable.Contains(parts[1]));
        }

        /// <summary>The ids of every node in <paramref name="node"/>.</summary>
        private static void Ids(JsonNode? node, HashSet<string> into)
        {
            switch (node)
            {
                case JsonArray items:
                    foreach (var item in items)
                    {
                        Ids(item, into);
                    }

                    break;
                case JsonObject o:
                    if (o["id"] is JsonValue id && id.GetValueKind() == JsonValueKind.String)
                    {
                        into.Add((string)id!);
                    }

                    foreach (var (_, child) in o)
                    {
                        Ids(child, into);
                    }

                    break;
            }
        }

        /// <summary>The step a <c>steps.&lt;id&gt;...</c> name points at when that step exists but is not visible here.</summary>
        private string? NotVisible(string name)
        {
            var parts = name.Split('.');
            return parts.Length >= 2 && parts[0] == "steps" && allSteps.ContainsKey(parts[1]) &&
                !context.Keys.Any(k => k.StartsWith($"steps.{parts[1]}.", StringComparison.Ordinal))
                ? parts[1]
                : null;
        }

        /// <summary>Whether an expression result can feed <paramref name="expected"/>. A result known only at run
        /// time is checked when the step runs (CA-004.6). There is no implicit conversion: an int does not
        /// become a decimal without <c>decimal(...)</c>.</summary>
        private static bool Compatible(FlowType expected, ExpressionCheck check) => check.Kind switch
        {
            ResultKind.Dynamic => true,
            ResultKind.Unsupported => false,
            _ => Same(expected, check.Type!),
        };

        private static bool Same(FlowType expected, FlowType actual) => expected.IsList
            ? actual.IsList && (actual.Item is null || Same(expected.Item!, actual.Item))
            : expected.Kind == actual.Kind;

        /// <summary>A fixed value in the value encoding. A plain YAML scalar feeding a type carried as text
        /// (string, decimal, datetime) is read as its exact source text (ADR-005).</summary>
        private bool Literal(FlowType type, JsonNode? value, string pointer)
        {
            if (type.Kind is "string" or "decimal" or "datetime" && source.PlainText(pointer) is { } text && value is not null)
            {
                value = JsonValue.Create(text);
            }

            return ValueLiterals.Fits(type, Unescaped(value));
        }

        /// <summary>The value with <c>$${{</c> written as the literal <c>${{</c>.</summary>
        private static JsonNode? Unescaped(JsonNode? value) => value switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.String => JsonValue.Create(ExpressionTemplate.Parse((string)v!).Literal),
            JsonObject o => new JsonObject(o.Select(m => KeyValuePair.Create(m.Key, Unescaped(m.Value)))),
            JsonArray a => new JsonArray([.. a.Select(Unescaped)]),
            _ => value?.DeepClone(),
        };

        private static string Describe(JsonNode? value) => value switch
        {
            null => "null",
            JsonObject => "object",
            JsonArray => "list",
            JsonValue v => v.GetValueKind() switch
            {
                JsonValueKind.String => "string",
                JsonValueKind.True or JsonValueKind.False => "bool",
                JsonValueKind.Number when v.TryGetValue<long>(out _) => "int",
                JsonValueKind.Number => "number",
                _ => "null",
            },
            _ => "null",
        };

        private void NotAvailable(string pointer, string construct, bool key) =>
            Report(DiagnosticCodes.FlowNotAvailable, pointer, key, ("construct", construct));

        private void Report(string code, string pointer, params (string Key, string Value)[] arguments) => Report(code, pointer, false, arguments);

        private void Report(string code, string pointer, bool key, params (string Key, string Value)[] arguments)
        {
            var at = source.Locate(pointer);
            var position = key ? at.Key : at.Value;
            Diagnostics.Add(new FlowDiagnostic(code, file, position.Line, position.Column, at.Path,
                arguments.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal)));
        }
    }
}
