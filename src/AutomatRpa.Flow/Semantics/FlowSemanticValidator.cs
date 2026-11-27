using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Diagnostics;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Flow.Json;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Flow.Semantics;

/// <summary>The semantic phase of the flow validator (ADR-005): what the JSON Schema cannot say. It runs on a
/// document that passed the structural phase and covers the whole flow language (RF-001, RF-002, RF-003):
/// <list type="bullet">
/// <item>identifiers unique across the flow, the final action included;</item>
/// <item>step types with their exact version in the catalog, inputs and credentials against the manifest;</item>
/// <item>literals in the value encoding (DEC-89), parameter and state defaults included;</item>
/// <item>every expression checked against what is visible where it is written (ADR-005, "Contexto disponível"),
/// and its type against the value it feeds;</item>
/// <item>the blocks: <c>choose</c> (conditions, branch outputs, the place of <c>otherwise</c>), <c>parallel</c>,
/// <c>foreach</c> (the list, the loop variable, its options), <c>try</c> (the error, the outputs of a recovered
/// block), <c>stop</c>, subflows (against the published flows, when a flow catalog is given), the step
/// <c>retry</c> and the final action.</item>
/// </list>
/// <para>Visibility follows the tree: a node sees the nodes before it in its sequence and in the enclosing
/// sequences before the enclosing block, and the blocks already completed. The steps of a <c>choose</c> branch, of a
/// <c>try</c> or of a <c>foreach</c> are seen outside only through the block's <c>outputs</c> (a list, one entry
/// per iteration, for a loop); the steps of every <c>parallel</c> branch are seen after the join. A reference to a
/// later node or to the node itself is never visible, so the tree has no cycle outside loops and retries
/// (CA-002.6).</para></summary>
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

    /// <summary>The configuration of the environment (RF-010): one name, <c>config</c>, whose members are known only
    /// at run time, so <c>config.&lt;name&gt;</c> is <see cref="FlowType.Dynamic"/>.</summary>
    public const string ConfigName = "config";

    /// <summary>What the final action sees besides the run, the parameters, the configuration and the state: the
    /// final status of the run (ADR-005, "Ação final").</summary>
    public const string RunStatusName = "run.status";

    /// <summary>What a <c>catch</c> sees (ADR-005, "Captura"): the failed step, the category and the masked message.</summary>
    public static readonly IReadOnlyDictionary<string, FlowType> ErrorContext = new Dictionary<string, FlowType>(StringComparer.Ordinal)
    {
        ["error.step"] = FlowType.StringType,
        ["error.category"] = FlowType.StringType,
        ["error.message"] = FlowType.StringType,
    };

    /// <summary>The index of the current iteration of a loop, from 0.</summary>
    public const string IterationIndexName = "iteration.index";

    /// <summary>Names a loop variable cannot take (ADR-005, "Nomes reservados"): the CEL reserved words and the
    /// roots of the context.</summary>
    public static readonly IReadOnlySet<string> ReservedNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "true", "false", "null", "in", "as", "break", "const", "continue", "else", "for", "function", "if", "import", "let",
        "loop", "package", "namespace", "return", "var", "void", "while",
        "params", "steps", "run", "config", "state", "iteration", "error",
    };

    private readonly IStepTypeCatalog catalog;
    private readonly IExpressionChecker expressions;
    private readonly IFlowCatalog? flows;

    /// <summary>Creates the validator without a flow catalog: subflow calls are not checked against the published
    /// flows (local validation).</summary>
    public FlowSemanticValidator(IStepTypeCatalog catalog, IExpressionChecker expressions)
        : this(catalog, expressions, null)
    {
    }

    /// <summary>Creates the validator.</summary>
    /// <param name="catalog">The step types of the environment.</param>
    /// <param name="expressions">The expression checker.</param>
    /// <param name="flows">The published flows of the environment, for subflow calls; null skips the check of
    /// the called flow and of its parameters.</param>
    public FlowSemanticValidator(IStepTypeCatalog catalog, IExpressionChecker expressions, IFlowCatalog? flows)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(expressions);
        this.catalog = catalog;
        this.expressions = expressions;
        this.flows = flows;
    }

    /// <summary>Validates <paramref name="document"/>, whose positions come from <paramref name="source"/>.</summary>
    public IReadOnlyList<FlowDiagnostic> Validate(string file, JsonObject document, YamlJsonDocument source)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(source);
        var run = new Pass(file, source, catalog, expressions, flows);
        run.Flow(document);
        return run.Diagnostics
            .OrderBy(d => d.Line).ThenBy(d => d.Column).ThenBy(d => d.Code, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The outputs a branch of a block provides.</summary>
    /// <param name="Pointer">Where a mismatch is reported.</param>
    /// <param name="Key">Whether <see cref="Pointer"/> is reported at its key.</param>
    /// <param name="Outputs">The outputs and their types.</param>
    /// <param name="OutputsPointer">The pointer of the outputs member, or null.</param>
    /// <param name="Exempt">Whether the branch ends in a <c>stop</c>, so it never provides the outputs.</param>
    private sealed record BranchOutputs(string Pointer, bool Key, IReadOnlyDictionary<string, FlowType> Outputs, string? OutputsPointer, bool Exempt);

    private sealed class Pass(string file, YamlJsonDocument source, IStepTypeCatalog catalog, IExpressionChecker expressions, IFlowCatalog? flows)
    {
        private readonly Dictionary<string, string> allSteps = new(StringComparer.Ordinal);

        // Ids of a node already refused (a step type or a flow the catalog lacks): references to them are not
        // reported again.
        private readonly HashSet<string> unavailable = new(StringComparer.Ordinal);

        // The names visible at the node being checked.
        private Dictionary<string, FlowType> context = new(RunContext, StringComparer.Ordinal);

        public List<FlowDiagnostic> Diagnostics { get; } = [];

        public void Flow(JsonObject flow)
        {
            context[ConfigName] = FlowType.Dynamic;
            if (flow["params"] is JsonObject parameters)
            {
                Declarations(parameters, "params", "/params");
            }

            if (flow["state"]?["variables"] is JsonObject variables)
            {
                Declarations(variables, "state", "/state/variables");
            }

            // RF-028: the global variables it reads share the state context; an administrator declares them.
            foreach (var (name, spec) in flow["state"]?["globals"] as JsonObject ?? [])
            {
                if (context.ContainsKey($"state.{name}"))
                {
                    Report(DiagnosticCodes.FlowStateNameTaken, $"/state/globals/{JsonPointer.Escape(name)}", ("name", name));
                }

                context[$"state.{name}"] = FlowType.Parse((string?)spec!["type"])!;
            }

            // The final action sees the run, the parameters, the configuration and the state, never the steps.
            var final = new Dictionary<string, FlowType>(context, StringComparer.Ordinal) { [RunStatusName] = FlowType.StringType };

            var steps = flow["steps"]!.AsArray();
            CollectIds(steps, "/steps");
            var finalSteps = flow["finally"]?["steps"] as JsonArray;
            if (finalSteps is not null)
            {
                CollectIds(finalSteps, "/finally/steps");
            }

            Sequence(steps, "/steps");
            if (flow["outputs"] is JsonObject outputs)
            {
                foreach (var (name, value) in outputs)
                {
                    Value(null, value, $"/outputs/{JsonPointer.Escape(name)}");
                }
            }

            if (finalSteps is not null)
            {
                context = final;
                Sequence(finalSteps, "/finally/steps");
            }
        }

        /// <summary>Typed names with an optional default: the parameters and the state variables.</summary>
        private void Declarations(JsonObject declarations, string root, string pointer)
        {
            foreach (var (name, spec) in declarations)
            {
                var type = FlowType.Parse((string?)spec!["type"])!;
                context[$"{root}.{name}"] = type;
                var at = $"{pointer}/{JsonPointer.Escape(name)}/default";
                if (spec["default"] is { } value && !Literal(type, value, at))
                {
                    Report(DiagnosticCodes.FlowTypeMismatch, at, ("expected", type.ToString()), ("actual", Describe(value)));
                }
            }
        }

        /// <summary>Every node id in the flow, blocks and the final action included, is unique (ADR-005).</summary>
        private void CollectIds(JsonArray sequence, string pointer)
        {
            for (var i = 0; i < sequence.Count; i++)
            {
                var node = (JsonObject)sequence[i]!;
                var at = Index(pointer, i);
                var name = (string)node["id"]!;
                if (allSteps.TryGetValue(name, out var first))
                {
                    Report(DiagnosticCodes.FlowDuplicateId, $"{at}/id", ("id", name),
                        ("first_line", source.Locate(first).Value.Line.ToString(CultureInfo.InvariantCulture)));
                }
                else
                {
                    allSteps[name] = $"{at}/id";
                }

                foreach (var (steps, inner) in FlowTree.Sequences(node))
                {
                    CollectIds(steps, at + inner);
                }
            }
        }

        /// <summary>A body in the short form (a sequence) or the long form (<c>steps</c> and <c>outputs</c>).</summary>
        private static (JsonArray Steps, string StepsPointer, JsonObject? Outputs, string? OutputsPointer) Body(JsonNode? body, string pointer) =>
            body is JsonArray steps
                ? (steps, pointer, null, null)
                : (body!["steps"]!.AsArray(), $"{pointer}/steps", body["outputs"] as JsonObject, $"{pointer}/outputs");

        private static string Index(string pointer, int i) => string.Create(CultureInfo.InvariantCulture, $"{pointer}/{i}");

        private static bool EndsInStop(JsonArray steps) => steps[^1] is JsonObject last && last.ContainsKey("stop");

        /// <summary>A sequence: each node sees the nodes before it. The names it adds stay in <see cref="context"/>.</summary>
        private void Sequence(JsonArray steps, string pointer)
        {
            for (var i = 0; i < steps.Count; i++)
            {
                Node((JsonObject)steps[i]!, Index(pointer, i));
            }
        }

        /// <summary>A sequence that starts from <paramref name="start"/>; returns the names visible at its end.</summary>
        private Dictionary<string, FlowType> Branch(IReadOnlyDictionary<string, FlowType> start, JsonArray steps, string pointer)
        {
            var saved = context;
            context = new Dictionary<string, FlowType>(start, StringComparer.Ordinal);
            Sequence(steps, pointer);
            var end = context;
            context = saved;
            return end;
        }

        /// <summary>The outputs of a block or branch, checked where <paramref name="scope"/> is visible, with the
        /// type of each value.</summary>
        private Dictionary<string, FlowType> Outputs(JsonObject? outputs, string? pointer, Dictionary<string, FlowType> scope)
        {
            var types = new Dictionary<string, FlowType>(StringComparer.Ordinal);
            if (outputs is null)
            {
                return types;
            }

            var saved = context;
            context = scope;
            foreach (var (name, value) in outputs)
            {
                types[name] = Text(null, (string)value!, $"{pointer}/{JsonPointer.Escape(name)}");
            }

            context = saved;
            return types;
        }

        private void Node(JsonObject node, string pointer)
        {
            var id = (string)node["id"]!;
            switch (FlowTree.Kind(node))
            {
                case "uses":
                    Step(node, id, pointer);
                    return;
                case "choose":
                    Choose(node, id, pointer);
                    break;
                case "parallel":
                    Parallel(node, id, pointer);
                    break;
                case "foreach":
                    Foreach(node, id, pointer);
                    break;
                case "try":
                    Try(node, id, pointer);
                    break;
                case "stop":
                    Text(FlowType.StringType, (string)node["stop"]!["message"]!, $"{pointer}/stop/message");
                    break;
                case "flow":
                    Subflow(node, id, pointer);
                    break;
            }

            // Every block has a status once it completed.
            context[$"steps.{id}.status"] = FlowType.StringType;
        }

        private void Step(JsonObject node, string id, string pointer)
        {
            if (node["retry"] is JsonObject retry && (string?)retry["initial"] is { } initial && (string?)retry["max_interval"] is { } longest &&
                Milliseconds(longest) < Milliseconds(initial))
            {
                Report(DiagnosticCodes.FlowRetryInterval, $"{pointer}/retry/max_interval", ("initial", initial), ("max_interval", longest));
            }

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

            // Later nodes see this one's outputs; its own expressions do not (only earlier nodes are visible).
            context[$"steps.{id}.status"] = FlowType.StringType;
            foreach (var (output, type) in manifest?.Outputs ?? new Dictionary<string, FlowType>())
            {
                context[$"steps.{id}.outputs.{output}"] = type;
            }
        }

        /// <summary>A condition (RF-002): each <c>when</c> is a boolean expression; only the block's outputs are
        /// visible after it, and every branch provides them.</summary>
        private void Choose(JsonObject node, string id, string pointer)
        {
            var start = context;
            var branches = node["choose"]!.AsArray();
            var provided = new List<BranchOutputs>();
            var otherwise = false;
            for (var i = 0; i < branches.Count; i++)
            {
                var branch = (JsonObject)branches[i]!;
                var at = Index($"{pointer}/choose", i);
                if (branch["when"] is { } when)
                {
                    Condition(when, $"{at}/when");
                    var steps = branch["steps"]!.AsArray();
                    var end = Branch(start, steps, $"{at}/steps");
                    var outputs = branch["outputs"] as JsonObject;
                    provided.Add(new BranchOutputs(outputs is null ? at : $"{at}/outputs", outputs is not null, Outputs(outputs, $"{at}/outputs", end),
                        outputs is null ? null : $"{at}/outputs", EndsInStop(steps)));
                    continue;
                }

                if (i != branches.Count - 1)
                {
                    Report(DiagnosticCodes.FlowOtherwiseNotLast, $"{at}/otherwise", key: true);
                }

                otherwise = true;
                var (body, bodyAt, bodyOutputs, outputsAt) = Body(branch["otherwise"], $"{at}/otherwise");
                var last = Branch(start, body, bodyAt);
                provided.Add(new BranchOutputs(bodyOutputs is null ? $"{at}/otherwise" : outputsAt!, true, Outputs(bodyOutputs, outputsAt, last),
                    outputsAt, EndsInStop(body)));
            }

            context = start;
            var block = BlockOutputs(id, provided);
            if (block.Count > 0 && !otherwise)
            {
                Report(DiagnosticCodes.FlowOutputsWithoutOtherwise, pointer, ("block", id));
            }

            foreach (var (name, type) in block)
            {
                context[$"steps.{id}.outputs.{name}"] = type;
            }
        }

        /// <summary>A parallel block (RF-002, DEC-58): a branch does not see its siblings; after the join, and in
        /// the block's outputs, the steps of every branch are visible.</summary>
        private void Parallel(JsonObject node, string id, string pointer)
        {
            var start = context;
            var joined = new Dictionary<string, FlowType>(start, StringComparer.Ordinal);
            var block = node["parallel"]!;
            var branches = block["branches"]!.AsArray();
            for (var i = 0; i < branches.Count; i++)
            {
                foreach (var (name, type) in Branch(start, branches[i]!["steps"]!.AsArray(), $"{Index($"{pointer}/parallel/branches", i)}/steps"))
                {
                    joined[name] = type;
                }
            }

            var outputs = Outputs(block["outputs"] as JsonObject, $"{pointer}/parallel/outputs", joined);
            context = joined;
            foreach (var (name, type) in outputs)
            {
                context[$"steps.{id}.outputs.{name}"] = type;
            }
        }

        /// <summary>A loop over a list (RF-002): the list is a whole expression; inside, the loop variable and
        /// <c>iteration.index</c> are visible; outside, the block's outputs are a list with one entry per
        /// iteration (ADR-005, "Laço sobre coleção").</summary>
        private void Foreach(JsonObject node, string id, string pointer)
        {
            var start = context;
            var loop = node["foreach"]!.AsObject();
            var item = Items(loop["items"]!, $"{pointer}/foreach/items");
            var variable = (string)loop["as"]!;
            var inner = new Dictionary<string, FlowType>(start, StringComparer.Ordinal) { [IterationIndexName] = FlowType.IntType };
            if (ReservedNames.Contains(variable))
            {
                Report(DiagnosticCodes.FlowReservedName, $"{pointer}/foreach/as", ("name", variable));
            }
            else
            {
                inner[variable] = item;
            }

            if (loop.ContainsKey("max_parallel") && (string?)loop["mode"] != "parallel")
            {
                Report(DiagnosticCodes.FlowMaxParallelSerial, $"{pointer}/foreach/max_parallel", key: true);
            }

            var end = Branch(inner, loop["steps"]!.AsArray(), $"{pointer}/foreach/steps");
            var outputs = loop["outputs"] as JsonObject;
            Outputs(outputs, $"{pointer}/foreach/outputs", end);
            context = start;
            if (outputs is not null)
            {
                context[$"steps.{id}.outputs"] = FlowType.ListOf(FlowType.ObjectType);
            }
        }

        /// <summary>A protected block (RF-003): <c>catch</c> sees the error, not the protected steps; outside,
        /// only the block's outputs are visible, which a recovering <c>catch</c> provides too.</summary>
        private void Try(JsonObject node, string id, string pointer)
        {
            var start = context;
            var block = node["try"]!;
            var steps = block["steps"]!.AsArray();
            var end = Branch(start, steps, $"{pointer}/try/steps");
            var outputs = block["outputs"] as JsonObject;
            var provided = new List<BranchOutputs>
            {
                new(outputs is null ? $"{pointer}/try" : $"{pointer}/try/outputs", outputs is not null, Outputs(outputs, $"{pointer}/try/outputs", end),
                    outputs is null ? null : $"{pointer}/try/outputs", EndsInStop(steps)),
            };

            var handlerStart = new Dictionary<string, FlowType>(start, StringComparer.Ordinal);
            foreach (var (name, type) in ErrorContext)
            {
                handlerStart[name] = type;
            }

            var (handler, handlerAt, handlerOutputs, handlerOutputsAt) = Body(block["catch"], $"{pointer}/try/catch");
            var handled = Branch(handlerStart, handler, handlerAt);
            var recovered = Outputs(handlerOutputs, handlerOutputsAt, handled);
            if ((string?)block["outcome"] == "recovered")
            {
                // The block succeeds through the catch too: it provides the same outputs.
                provided.Add(new BranchOutputs(handlerOutputsAt ?? $"{pointer}/try/catch", true, recovered, handlerOutputsAt, EndsInStop(handler)));
            }

            context = start;
            foreach (var (name, type) in BlockOutputs(id, provided))
            {
                context[$"steps.{id}.outputs.{name}"] = type;
            }
        }

        /// <summary>A subflow call (RF-002, DEC-20). With a flow catalog, the flow and version must be published
        /// and <c>with</c> follows its parameters; its outputs are known only at run time.</summary>
        private void Subflow(JsonObject node, string id, string pointer)
        {
            var reference = (string)node["flow"]!;
            var at = reference.LastIndexOf('@');
            var (key, number) = (reference[..at], reference[(at + 1)..]);
            var with = node["with"] as JsonObject;
            if (flows is null)
            {
                foreach (var (name, value) in with ?? [])
                {
                    Value(null, value, $"{pointer}/with/{JsonPointer.Escape(name)}");
                }

                context[$"steps.{id}.outputs"] = FlowType.Dynamic;
                return;
            }

            var signature = int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? flows.Find(key, version) : null;
            if (signature is null)
            {
                unavailable.Add(id);
                var versions = flows.Versions(key);
                if (versions.Count == 0)
                {
                    Report(DiagnosticCodes.FlowUnknownFlow, $"{pointer}/flow", ("flow", key));
                }
                else
                {
                    Report(DiagnosticCodes.FlowUnknownFlowVersion, $"{pointer}/flow", ("flow", key), ("version", number),
                        ("published", string.Join(", ", versions.Select(v => v.ToString(CultureInfo.InvariantCulture)))));
                }

                foreach (var (name, value) in with ?? [])
                {
                    Value(null, value, $"{pointer}/with/{JsonPointer.Escape(name)}");
                }

                return;
            }

            foreach (var (param, _) in signature.Parameters.Where(p => p.Value.Required))
            {
                if (with is null || !with.ContainsKey(param))
                {
                    Report(DiagnosticCodes.FlowMissingParam, with is null ? pointer : $"{pointer}/with", ("param", param), ("flow", signature.Reference));
                }
            }

            foreach (var (name, value) in with ?? [])
            {
                var valueAt = $"{pointer}/with/{JsonPointer.Escape(name)}";
                if (!signature.Parameters.TryGetValue(name, out var spec))
                {
                    Report(DiagnosticCodes.FlowUnknownParam, valueAt, key: true, ("param", name),
                        ("expected", string.Join(", ", signature.Parameters.Keys.Order(StringComparer.Ordinal))));
                    continue;
                }

                Value(spec.Type, value, valueAt);
            }

            foreach (var output in signature.Outputs)
            {
                context[$"steps.{id}.outputs.{output}"] = FlowType.Dynamic;
            }
        }

        /// <summary>The outputs a block exposes, from what its branches provide: every branch that does not end in
        /// a <c>stop</c> provides the names of the first one, with types that agree.</summary>
        private Dictionary<string, FlowType> BlockOutputs(string id, IReadOnlyList<BranchOutputs> branches)
        {
            var providing = branches.Where(b => !b.Exempt).ToList();
            if (providing.Count == 0)
            {
                // Every branch stops the run: nothing after the block runs.
                return new Dictionary<string, FlowType>(branches[0].Outputs, StringComparer.Ordinal);
            }

            var reference = providing[0];
            var names = reference.Outputs.Keys.Order(StringComparer.Ordinal).ToList();
            foreach (var other in providing.Skip(1))
            {
                if (!other.Outputs.Keys.Order(StringComparer.Ordinal).SequenceEqual(names, StringComparer.Ordinal))
                {
                    Report(DiagnosticCodes.FlowBranchOutputsMismatch, other.Pointer, other.Key, ("block", id), ("expected", string.Join(", ", names)),
                        ("actual", string.Join(", ", other.Outputs.Keys.Order(StringComparer.Ordinal))));
                }
            }

            var block = new Dictionary<string, FlowType>(StringComparer.Ordinal);
            foreach (var name in names)
            {
                var type = reference.Outputs[name];
                foreach (var other in providing.Skip(1).Where(b => b.Outputs.ContainsKey(name)))
                {
                    var merged = Merge(type, other.Outputs[name]);
                    if (merged is null)
                    {
                        Report(DiagnosticCodes.FlowOutputTypeConflict, $"{other.OutputsPointer}/{JsonPointer.Escape(name)}", ("block", id), ("output", name),
                            ("types", $"{type}, {other.Outputs[name]}"));
                        merged = FlowType.Dynamic;
                    }

                    type = merged;
                }

                block[name] = type;
            }

            return block;
        }

        /// <summary>The type of an output two branches give; null when they disagree. A type known only at run
        /// time agrees with any other and makes the output dynamic.</summary>
        private static FlowType? Merge(FlowType first, FlowType second)
        {
            if (first == second)
            {
                return first;
            }

            if (first.IsDynamic || second.IsDynamic)
            {
                return FlowType.Dynamic;
            }

            return first.IsList && second.IsList && (first.Item is null || second.Item is null) ? FlowType.AnyList : null;
        }

        /// <summary>A <c>when</c>: a whole boolean expression.</summary>
        private void Condition(JsonNode when, string pointer)
        {
            var check = WholeExpression((string)when!, pointer, "when");
            if (check is { Kind: not ResultKind.Dynamic } && check.Type != FlowType.BoolType)
            {
                Report(DiagnosticCodes.FlowTypeMismatch, pointer, ("expected", "bool"), ("actual", check.Description));
            }
        }

        /// <summary>The <c>items</c> of a loop: a whole expression giving a list; returns the type of its items.</summary>
        private FlowType Items(JsonNode items, string pointer)
        {
            var check = WholeExpression((string)items!, pointer, "items");
            if (check is null || check.Kind == ResultKind.Dynamic)
            {
                return FlowType.Dynamic;
            }

            if (check.Type is { IsList: true } list)
            {
                return list.Item ?? FlowType.Dynamic;
            }

            Report(DiagnosticCodes.FlowTypeMismatch, pointer, ("expected", "list"), ("actual", check.Description));
            return FlowType.Dynamic;
        }

        /// <summary>A member that is always one whole expression; null when it is not, or when the expression has
        /// problems (already reported).</summary>
        private ExpressionCheck? WholeExpression(string text, string pointer, string member)
        {
            var template = ExpressionTemplate.Parse(text);
            if (template.UnclosedAt >= 0)
            {
                Report(DiagnosticCodes.ExpressionUnclosed, pointer, ("offset", (template.UnclosedAt + 1).ToString(CultureInfo.InvariantCulture)));
                return null;
            }

            if (!template.IsWholeExpression)
            {
                Report(DiagnosticCodes.FlowExpressionRequired, pointer, ("member", member));
                return null;
            }

            var check = Expression(template.Expressions[0], pointer);
            return check.Issues.Count == 0 ? check : null;
        }

        /// <summary>A duration of the format (<c>10s</c>, <c>2m</c>...) in milliseconds.</summary>
        private static BigInteger Milliseconds(string duration)
        {
            var unit = duration.EndsWith("ms", StringComparison.Ordinal) ? "ms" : duration[^1..];
            var amount = BigInteger.Parse(duration[..^unit.Length], NumberStyles.None, CultureInfo.InvariantCulture);
            return amount * unit switch
            {
                "ms" => 1,
                "s" => 1_000,
                "m" => 60_000,
                "h" => 3_600_000,
                _ => 86_400_000,
            };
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
                        Value(expected?.Item, items[i], Index(pointer, i));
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

        /// <summary>Checks a text value; returns the type it produces (<see cref="FlowType.Dynamic"/> when it is
        /// known only at run time or the text has problems).</summary>
        private FlowType Text(FlowType? expected, string text, string pointer)
        {
            var template = ExpressionTemplate.Parse(text);
            if (template.UnclosedAt >= 0)
            {
                Report(DiagnosticCodes.ExpressionUnclosed, pointer, ("offset", (template.UnclosedAt + 1).ToString(CultureInfo.InvariantCulture)));
                return FlowType.Dynamic;
            }

            if (template.Expressions.Count == 0)
            {
                if (expected is not null && !Literal(expected, JsonValue.Create(template.Literal), pointer))
                {
                    Report(DiagnosticCodes.FlowTypeMismatch, pointer, ("expected", expected.ToString()), ("actual", "string"));
                }

                return FlowType.StringType;
            }

            var results = template.Expressions.Select(e => (Expression: e, Check: Expression(e, pointer))).ToList();
            if (template.IsWholeExpression)
            {
                var check = results[0].Check;
                if (check is { Issues.Count: 0 } && expected is not null && !Compatible(expected, check))
                {
                    Report(DiagnosticCodes.FlowTypeMismatch, pointer, ("expected", expected.ToString()), ("actual", check.Description));
                }

                return check is { Issues.Count: 0, Kind: ResultKind.Known } ? check.Type! : FlowType.Dynamic;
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

            return FlowType.StringType;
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

        /// <summary>Whether a name belongs to a node already refused.</summary>
        private bool Suppressed(string name)
        {
            var parts = name.Split('.');
            return parts.Length >= 2 && parts[0] == "steps" && unavailable.Contains(parts[1]);
        }

        /// <summary>The node a <c>steps.&lt;id&gt;...</c> name points at when that node exists but is not visible here.</summary>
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
