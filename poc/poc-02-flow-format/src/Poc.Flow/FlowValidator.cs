using System.Text.Json.Nodes;

namespace Poc.Flow;

/// <summary>
/// Static validation of RF-001 after the structure is known: unique identifiers, resolvable
/// references, step types and versions, input and expression types, credential bindings,
/// block outputs and installation limits. One implementation for the core, the CLI, the IDE
/// (through the API) and the SDK (through the CLI): CA-001.3 holds by construction.
/// </summary>
public sealed class FlowValidator(Catalog catalog)
{
    static readonly string[] NodeKinds = ["uses", "choose", "parallel", "foreach", "try", "stop", "flow"];
    // "loop" is a CEL reserved word (finding F-7): the iteration context is "iteration".
    static readonly HashSet<string> Reserved = ["params", "steps", "config", "state", "run", "iteration", "error",
        "as", "break", "const", "continue", "else", "for", "function", "if", "import", "let", "loop", "package", "namespace", "return", "var", "void", "while",
        "in", "true", "false", "null"];
    static readonly TypeRef ErrorType = TypeRef.ObjectOf(new Dictionary<string, TypeRef>
        { ["step"] = TypeRef.String, ["category"] = TypeRef.String, ["message"] = TypeRef.String });
    static readonly TypeRef IterationType = TypeRef.ObjectOf(new Dictionary<string, TypeRef> { ["index"] = TypeRef.Int });

    public Catalog Catalog { get; } = catalog;
    public ExpressionHost Host { get; } = new(catalog.Limits);

    /// <summary>Validates a loaded document. Returns the compiled expressions keyed by JSON pointer.</summary>
    public List<Diagnostic> Validate(FlowDocument doc) => new Run(this, doc).Execute();

    /// <summary>Names visible to expressions at one point of the flow.</summary>
    sealed record Scope(IReadOnlyDictionary<string, TypeRef> Steps, IReadOnlyDictionary<string, TypeRef> Extra)
    {
        public Scope WithStep(string id, TypeRef outputs) =>
            this with { Steps = new Dictionary<string, TypeRef>(Steps) { [id] = StepEntry(outputs) } };
        public Scope WithExtra(string name, TypeRef t) =>
            this with { Extra = new Dictionary<string, TypeRef>(Extra) { [name] = t } };
        static TypeRef StepEntry(TypeRef outputs) =>
            TypeRef.ObjectOf(new Dictionary<string, TypeRef> { ["outputs"] = outputs, ["status"] = TypeRef.String });
    }

    sealed class Run(FlowValidator v, FlowDocument doc)
    {
        readonly List<Diagnostic> diags = new();
        readonly HashSet<string> ids = new();
        readonly Dictionary<string, string> blockOf = new();
        readonly Stack<string> blocks = new();
        readonly Dictionary<string, TypeRef> baseVars = new();
        Catalog catalog => v.Catalog;

        public List<Diagnostic> Execute()
        {
            var root = doc.Root;
            var paramTypes = new Dictionary<string, TypeRef>();
            foreach (var (name, p) in root["params"] as JsonObject ?? new())
            {
                var t = TypeRef.Parse(p!["type"]);
                paramTypes[name] = t;
                if (p["default"] is { } def && t.CheckLiteral(def) is { } err)
                    Report("V016", $"default of parameter '{name}': {err}", $"/params/{name}/default");
            }
            baseVars["params"] = TypeRef.ObjectOf(paramTypes);
            baseVars["config"] = catalog.Environment is { } env ? TypeRef.ObjectOf(env.Config) : TypeRef.AnyObject;
            if (root["state"]?["variables"] is JsonObject vars)
            {
                var st = new Dictionary<string, TypeRef>();
                foreach (var (name, sv) in vars)
                {
                    st[name] = TypeRef.Parse(sv!["type"]);
                    if (sv["default"] is { } def && st[name].CheckLiteral(def) is { } err)
                        Report("V016", $"default of state variable '{name}': {err}", $"/state/variables/{name}/default");
                }
                baseVars["state"] = TypeRef.ObjectOf(st);
            }
            var runFields = new Dictionary<string, TypeRef>
            {
                ["id"] = TypeRef.String, ["flow_id"] = TypeRef.String, ["flow_version"] = TypeRef.Int,
                ["environment"] = TypeRef.String, ["trigger"] = TypeRef.String, ["started_at"] = TypeRef.DateTime,
            };
            baseVars["run"] = TypeRef.ObjectOf(runFields);

            var empty = new Scope(new Dictionary<string, TypeRef>(), new Dictionary<string, TypeRef>());
            var after = Sequence((JsonArray)root["steps"]!, "/steps", empty);
            CheckOutputs(root["outputs"] as JsonObject, "/outputs", after);

            if (root["finally"] is JsonObject fin)
            {
                // The final action sees the run, not the steps: any of them may not have run.
                var finRun = new Dictionary<string, TypeRef>(runFields) { ["status"] = TypeRef.String };
                var saved = baseVars["run"];
                baseVars["run"] = TypeRef.ObjectOf(finRun);
                Sequence((JsonArray)fin["steps"]!, "/finally/steps", empty);
                baseVars["run"] = saved;
            }
            return diags;
        }

        void Report(string code, string message, string pointer)
        {
            var (mark, path) = doc.Map.Find(pointer);
            diags.Add(new Diagnostic(code, message, doc.File, mark, path));
        }

        void ReportAt(string code, string message, string pointer, int offset, ExpressionError e)
        {
            var (mark, path) = doc.Map.Find(pointer);
            var line = mark.Line + e.Line - 1;
            var col = e.Line == 1 ? mark.Column + offset + e.Column - 1 : e.Column;
            diags.Add(new Diagnostic(code, message, doc.File, line, col, path));
        }

        // ---- sequences and nodes ----

        Scope Sequence(JsonArray seq, string pointer, Scope scope)
        {
            for (var i = 0; i < seq.Count; i++)
                scope = Node((JsonObject)seq[i]!, $"{pointer}/{i}", scope);
            return scope;
        }

        /// <summary>Validates one node and returns the scope for the nodes after it.</summary>
        Scope Node(JsonObject node, string p, Scope scope)
        {
            var id = node["id"]!.GetValue<string>();
            if (!ids.Add(id)) Report("V001", $"identifier '{id}' is already used in this flow", $"{p}/id");
            if (blocks.TryPeek(out var parent)) blockOf.TryAdd(id, parent);
            var kind = NodeKinds.First(node.ContainsKey);
            if (kind is "choose" or "parallel" or "foreach" or "try")
            {
                blocks.Push(id);
                try { return BlockNode(kind, id, node, p, scope); }
                finally { blocks.Pop(); }
            }
            switch (kind)
            {
                case "uses": return scope.WithStep(id, StepNode(node, p, scope));
                case "flow": return scope.WithStep(id, SubflowNode(node, p, scope));
                case "stop": StopNode((JsonObject)node["stop"]!, $"{p}/stop", scope); return scope;
                default: throw new InvalidOperationException(kind);
            }
        }

        Scope BlockNode(string kind, string id, JsonObject node, string p, Scope scope) => kind switch
        {
            "choose" => scope.WithStep(id, ChooseNode((JsonArray)node["choose"]!, $"{p}/choose", scope)),
            "parallel" => scope.WithStep(id, ParallelNode((JsonObject)node["parallel"]!, $"{p}/parallel", scope)),
            "foreach" => scope.WithStep(id, ForeachNode((JsonObject)node["foreach"]!, $"{p}/foreach", scope)),
            "try" => scope.WithStep(id, TryNode((JsonObject)node["try"]!, $"{p}/try", scope)),
            _ => throw new InvalidOperationException(kind),
        };

        TypeRef StepNode(JsonObject node, string p, Scope scope)
        {
            var uses = node["uses"]!.GetValue<string>();
            if (!catalog.StepTypes.TryGetValue(uses, out var m))
            {
                var name = uses.Split('@')[0];
                var known = catalog.StepTypes.Values.Where(s => s.Name == name).Select(s => s.Version).ToList();
                Report("V002", known.Count == 0
                    ? $"step type '{name}' is not in the catalog"
                    : $"step type '{name}' has no version {uses.Split('@')[1]}; published: {string.Join(", ", known)}", $"{p}/uses");
                CheckUntyped(node["with"], $"{p}/with", scope);
                return TypeRef.AnyObject;
            }
            Inputs(node["with"] as JsonObject, m.Inputs, $"{p}/with", scope, "input");

            var bound = node["credentials"] as JsonObject ?? new();
            foreach (var (slot, vaultName) in bound)
            {
                if (!m.Credentials.ContainsKey(slot))
                    Report("V005", $"step type '{uses}' declares no credential '{slot}' (declared: {string.Join(", ", m.Credentials.Keys)})", $"{p}/credentials/{slot}");
                else if (catalog.Environment is { } env && !env.Credentials.Contains(vaultName!.GetValue<string>()))
                    Report("V006", $"credential '{vaultName}' does not exist in the target environment", $"{p}/credentials/{slot}");
            }
            foreach (var (slot, required) in m.Credentials)
                if (required && !bound.ContainsKey(slot))
                    Report("V005", $"credential '{slot}' of step type '{uses}' is required", $"{p}/uses");
            return TypeRef.ObjectOf(m.Outputs);
        }

        TypeRef SubflowNode(JsonObject node, string p, Scope scope)
        {
            var target = node["flow"]!.GetValue<string>();
            if (!catalog.Flows.TryGetValue(target, out var f))
            {
                Report("V011", $"flow version '{target}' is not published", $"{p}/flow");
                CheckUntyped(node["with"], $"{p}/with", scope);
                return TypeRef.AnyObject;
            }
            Inputs(node["with"] as JsonObject, f.Params, $"{p}/with", scope, "parameter");
            return TypeRef.ObjectOf(f.Outputs);
        }

        void Inputs(JsonObject? with, IReadOnlyDictionary<string, InputSpec> spec, string p, Scope scope, string what)
        {
            with ??= new JsonObject();
            foreach (var (name, value) in with)
            {
                if (!spec.TryGetValue(name, out var s))
                {
                    Report("V003", $"unknown {what} '{name}' (expected: {string.Join(", ", spec.Keys)})", $"{p}/{name}");
                    continue;
                }
                Value(value, s.Type, $"{p}/{name}", scope);
            }
            foreach (var (name, s) in spec)
                if (s.Required && !with.ContainsKey(name))
                    Report("V003", $"required {what} '{name}' is missing", p);
        }

        void StopNode(JsonObject stop, string p, Scope scope) => Value(stop["message"], TypeRef.String, $"{p}/message", scope);

        TypeRef ChooseNode(JsonArray branches, string p, Scope scope)
        {
            var results = new List<(IReadOnlyDictionary<string, TypeRef>? Outputs, bool Stops, string Pointer)>();
            for (var i = 0; i < branches.Count; i++)
            {
                var b = (JsonObject)branches[i]!;
                var bp = $"{p}/{i}";
                JsonArray steps;
                JsonObject? outputs;
                string stepsPointer, outPointer;
                if (b["otherwise"] is { } other)
                {
                    if (i != branches.Count - 1) Report("V013", "'otherwise' must be the last branch", bp);
                    bp += "/otherwise";
                    if (other is JsonArray a)
                        (steps, outputs, stepsPointer, outPointer) = (a, null, bp, bp);
                    else
                        (steps, outputs, stepsPointer, outPointer) = ((JsonArray)other["steps"]!, other["outputs"] as JsonObject, $"{bp}/steps", $"{bp}/outputs");
                }
                else
                {
                    Expression(b["when"]!, TypeRef.Bool, $"{bp}/when", scope, wholeOnly: true);
                    (steps, outputs, stepsPointer, outPointer) = ((JsonArray)b["steps"]!, b["outputs"] as JsonObject, $"{bp}/steps", $"{bp}/outputs");
                }
                var inner = Sequence(steps, stepsPointer, scope);
                results.Add((CheckOutputs(outputs, outPointer, inner), EndsInStop(steps), bp));
            }
            return MergeBranchOutputs(results, p, "branch");
        }

        TypeRef ParallelNode(JsonObject par, string p, Scope scope)
        {
            var branches = (JsonArray)par["branches"]!;
            var union = scope;
            for (var i = 0; i < branches.Count; i++)
            {
                var after = Sequence((JsonArray)branches[i]!["steps"]!, $"{p}/branches/{i}/steps", scope);
                foreach (var (id, t) in after.Steps)
                    if (!scope.Steps.ContainsKey(id)) union = union with { Steps = new Dictionary<string, TypeRef>(union.Steps) { [id] = t } };
            }
            return TypeRef.ObjectOf(CheckOutputs(par["outputs"] as JsonObject, $"{p}/outputs", union) ?? new Dictionary<string, TypeRef>());
        }

        TypeRef ForeachNode(JsonObject fe, string p, Scope scope)
        {
            var asName = fe["as"]!.GetValue<string>();
            if (Reserved.Contains(asName)) Report("V012", $"'{asName}' is a reserved name", $"{p}/as");
            var items = Expression(fe["items"]!, null, $"{p}/items", scope, wholeOnly: true);
            var itemType = TypeRef.Dyn;
            if (items is not null)
            {
                if (items.Kind == "list") itemType = items.Items!;
                else if (items.Kind != "dyn") Report("V004", $"'items' must be a list, not {items}", $"{p}/items");
            }
            var max = fe["max_iterations"]?.GetValue<long>();
            if (max > catalog.Limits.MaxIterations)
                Report("V010", $"max_iterations {max} is above the installation limit of {catalog.Limits.MaxIterations}", $"{p}/max_iterations");
            var maxPar = fe["max_parallel"]?.GetValue<long>();
            if (maxPar > catalog.Limits.MaxParallel)
                Report("V010", $"max_parallel {maxPar} is above the installation limit of {catalog.Limits.MaxParallel}", $"{p}/max_parallel");
            if (maxPar is not null && (fe["mode"]?.GetValue<string>() ?? "serial") != "parallel")
                Report("V010", "max_parallel applies only to mode: parallel", $"{p}/max_parallel");
            var body = scope.WithExtra(asName, itemType).WithExtra("iteration", IterationType);
            var inner = Sequence((JsonArray)fe["steps"]!, $"{p}/steps", body);
            var outputs = CheckOutputs(fe["outputs"] as JsonObject, $"{p}/outputs", inner);
            return TypeRef.ListOf(TypeRef.ObjectOf(outputs ?? new Dictionary<string, TypeRef>()));
        }

        TypeRef TryNode(JsonObject tr, string p, Scope scope)
        {
            var body = Sequence((JsonArray)tr["steps"]!, $"{p}/steps", scope);
            var outputs = CheckOutputs(tr["outputs"] as JsonObject, $"{p}/outputs", body);
            var catchNode = tr["catch"]!;
            var catchScope = scope.WithExtra("error", ErrorType);
            var (catchSteps, catchOutputs, cp) = catchNode is JsonArray a
                ? (a, (JsonObject?)null, $"{p}/catch")
                : ((JsonArray)catchNode["steps"]!, catchNode["outputs"] as JsonObject, $"{p}/catch/steps");
            var afterCatch = Sequence(catchSteps, cp, catchScope);
            var recovered = tr["outcome"]?.GetValue<string>() == "recovered";
            if (!recovered) return TypeRef.ObjectOf(outputs ?? new Dictionary<string, TypeRef>());
            var caught = CheckOutputs(catchOutputs, $"{p}/catch/outputs", afterCatch);
            return MergeBranchOutputs(
                [(outputs, false, p), (caught, EndsInStop(catchSteps), $"{p}/catch")], p, "body and catch");
        }

        static bool EndsInStop(JsonArray steps) => steps[^1] is JsonObject last && last.ContainsKey("stop");

        /// <summary>
        /// Outputs of a block are what its branches provide, with the same names and types, so no
        /// reference outside the block can point at a step that was skipped. A branch that ends in
        /// stop is exempt.
        /// </summary>
        TypeRef MergeBranchOutputs(List<(IReadOnlyDictionary<string, TypeRef>? Outputs, bool Stops, string Pointer)> branches, string p, string what)
        {
            var live = branches.Where(b => !b.Stops).ToList();
            var declared = live.FirstOrDefault(b => b.Outputs is { Count: > 0 }).Outputs;
            if (declared is null) return TypeRef.ObjectOf(new Dictionary<string, TypeRef>());
            foreach (var b in live)
            {
                var o = b.Outputs ?? new Dictionary<string, TypeRef>();
                var missing = declared.Keys.Except(o.Keys).ToList();
                var extra = o.Keys.Except(declared.Keys).ToList();
                if (missing.Count > 0 || extra.Count > 0)
                    Report("V009", $"every {what} must provide the same outputs ({string.Join(", ", declared.Keys)}); "
                                   + (missing.Count > 0 ? $"missing: {string.Join(", ", missing)}" : $"extra: {string.Join(", ", extra)}"), b.Pointer);
                foreach (var (k, t) in o)
                    if (declared.TryGetValue(k, out var d) && !d.Accepts(t) && !t.Accepts(d))
                        Report("V009", $"output '{k}' is {t} here but {d} in another {what}", b.Pointer);
            }
            return TypeRef.ObjectOf(declared);
        }

        IReadOnlyDictionary<string, TypeRef>? CheckOutputs(JsonObject? outputs, string p, Scope scope)
        {
            if (outputs is null) return null;
            var result = new Dictionary<string, TypeRef>();
            foreach (var (name, expr) in outputs)
                result[name] = Template.Parse(expr!.GetValue<string>()) is { Parts.Count: 0, Error: null }
                    ? TypeRef.String // literal text
                    : Expression(expr, null, $"{p}/{name}", scope, wholeOnly: false) ?? TypeRef.Dyn;
            return result;
        }

        // ---- values and expressions ----

        /// <summary>A value given to an input: a literal checked against the type, or an expression whose type must fit.</summary>
        void Value(JsonNode? value, TypeRef expected, string p, Scope scope)
        {
            if (value is JsonValue v && v.TryGetValue<string>(out var s) && Template.Parse(s) is { Parts.Count: > 0 } or { Error: not null })
            {
                Expression(value, expected, p, scope, wholeOnly: false);
                return;
            }
            switch (value)
            {
                case JsonObject o when expected.Kind is "object" or "dyn":
                    foreach (var (k, child) in o)
                    {
                        var ft = expected.Fields is null ? TypeRef.Dyn
                            : expected.Fields.TryGetValue(k, out var f) ? f : null;
                        if (ft is null) Report("V004", $"unknown field '{k}'", $"{p}/{k}");
                        else Value(child, ft, $"{p}/{k}", scope);
                    }
                    return;
                case JsonArray a when expected.Kind is "list" or "dyn":
                    for (var i = 0; i < a.Count; i++) Value(a[i], expected.Items ?? TypeRef.Dyn, $"{p}/{i}", scope);
                    return;
            }
            if (expected.CheckLiteral(value) is { } err) Report("V004", err, p);
        }

        void CheckUntyped(JsonNode? value, string p, Scope scope) => Value(value, TypeRef.Dyn, p, scope);

        /// <summary>Compiles the ${{ }} parts of a value and checks the result type. Returns the value's type.</summary>
        TypeRef? Expression(JsonNode node, TypeRef? expected, string p, Scope scope, bool wholeOnly)
        {
            var text = node.GetValue<string>();
            var t = Template.Parse(text);
            if (t.Error is not null) { Report("V007", t.Error, p); return null; }
            if (t.Parts.Count == 0 || (wholeOnly && !t.Whole))
            {
                Report("V007", "expected one expression written as ${{ ... }}", p);
                return null;
            }
            var vars = new Dictionary<string, TypeRef>(baseVars) { ["steps"] = TypeRef.ObjectOf(scope.Steps) };
            foreach (var (k, x) in scope.Extra) vars[k] = x;

            TypeRef? result = null;
            foreach (var (expr, offset) in t.Parts)
            {
                var (compiled, errors) = v.Host.Compile(expr, vars);
                foreach (var e in errors)
                {
                    // A reference to a step that exists but is not visible here (inside a block, a later step).
                    var m = System.Text.RegularExpressions.Regex.Match(e.Message, "^undefined field '([a-z0-9_]+)'$");
                    if (m.Success && ids.Contains(m.Groups[1].Value) || m.Success && blockOf.ContainsKey(m.Groups[1].Value))
                    {
                        var x = m.Groups[1].Value;
                        ReportAt("V008", blockOf.TryGetValue(x, out var b) && !scope.Steps.ContainsKey(x)
                            ? $"step '{x}' is inside block '{b}' and is not visible here; use the outputs of '{b}'"
                            : $"step '{x}' is not visible here", p, offset, e);
                    }
                    else ReportAt("V007", e.Message, p, offset, e);
                }
                if (compiled is null) return null;
                result = compiled.ResultType;
                if (!t.Whole && result.Kind is "list" or "object" or "table" or "artifact")
                    Report("V004", $"a {result} cannot be interpolated into text", p);
            }
            if (!t.Whole) result = TypeRef.String;
            if (expected is not null && !expected.Accepts(result!))
                Report("V004", $"expected {expected}, but the expression is {result}"
                               + (expected.Kind == "decimal" && result!.Kind is "int" or "double" ? " (convert with decimal(...))" : ""), p);
            return result;
        }
    }
}
