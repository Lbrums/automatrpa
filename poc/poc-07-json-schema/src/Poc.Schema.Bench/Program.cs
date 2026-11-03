using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Poc.Schema;
using CorvusSchema = Corvus.Text.Json.Validator.JsonSchema;
using OracleSchema = Json.Schema.JsonSchema;

// PoC-07 bench: ADR-011 validation items 1 (corpus), 2 (oneOf branch), 3 (official suite), 4 (regex),
// 5 (messages), 6 (performance) and the vocabulary check. Writes results/<out>/*.json.
string Opt(string n, string d) { var i = Array.IndexOf(args, "--" + n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : d; }
var root = Path.GetFullPath(Opt("root", "."));
var outDir = Directory.CreateDirectory(Path.GetFullPath(Opt("out", "results/raw"))).FullName;
var suiteDir = Opt("suite", "");
var what = Opt("run", "all").Split(',');
var schemaText = File.ReadAllText(Path.Combine(root, "corpus/flow-v1.schema.json"));
var J = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
void Save(string name, object o) => File.WriteAllText(Path.Combine(outDir, name), JsonSerializer.Serialize(o, J));
bool Want(string w) => what.Contains("all") || what.Contains(w);

// The 13 keywords the flow schema uses plus the 5 the ADR allows when needed, and the annotations.
string[] vocabulary = ["$schema", "$id", "$ref", "$defs", "$comment", "title", "description", "default", "examples",
    "type", "properties", "required", "additionalProperties", "pattern", "enum", "items", "propertyNames", "oneOf",
    "minimum", "minItems", "maxLength", "const", "maximum", "maxItems", "minLength", "uniqueItems"];

// ---------------------------------------------------------------- vocabulary of the product schema
if (Want("vocab"))
{
    var used = new SortedSet<string>(StringComparer.Ordinal);
    Keywords(JsonNode.Parse(schemaText)!, used);
    var outside = used.Where(k => !vocabulary.Contains(k)).ToList();
    Save("vocabulary.json", new { schema = "flow-v1", used, outside, pass = outside.Count == 0 });
    Console.WriteLine($"vocab: {used.Count} keywords used, outside the vocabulary: [{string.Join(", ", outside)}]");
}

// ---------------------------------------------------------------- item 1 and 2: corpus, goldens, oracle
if (Want("corpus"))
{
    var checker = new FlowChecker(new CorvusStructuralValidator(schemaText));
    var oracle = OracleSchema.FromText(schemaText);
    var rows = new List<object>();
    var pass = 0; var total = 0;
    var files = Directory.GetFiles(Path.Combine(root, "corpus/valid"), "*.yaml").Concat(Directory.GetFiles(Path.Combine(root, "corpus/invalid"), "*.yaml"))
        .Concat(Directory.GetFiles(Path.Combine(root, "corpus/extra"), "*.yaml")).OrderBy(f => f, StringComparer.Ordinal);
    foreach (var f in files)
    {
        var name = Path.GetFileName(f);
        // Restricted-YAML loader cases (anchors, tags, duplicate keys...) are rejected before the schema (PoC-02).
        if (name.StartsWith("yaml_", StringComparison.Ordinal)) continue;
        total++;
        var (diags, json) = checker.Check(name, File.ReadAllText(f));
        var goldenPath = f.Contains("/extra/") ? f + ".expect.json" : Path.Combine(root, "corpus/golden", name + ".json");
        var golden = File.Exists(goldenPath) ? JsonNode.Parse(File.ReadAllText(goldenPath))!.AsArray() : new JsonArray();
        // Expected: the S001/S002 diagnostics of the golden (semantic V-codes are not this validator's job).
        var expected = golden.Select(g => g!).Where(g => ((string)g["code"]!).StartsWith('S'))
            .Select(g => $"{g["code"]} {g["line"]}:{g["column"]} {g["path"]}").OrderBy(x => x, StringComparer.Ordinal).ToList();
        var got = diags.Select(d => $"{d.Code} {d.Line}:{d.Column} {d.Path}").OrderBy(x => x, StringComparer.Ordinal).ToList();
        // Oracle: JsonSchema.Net on the same instance (after schema-guided typing), structural verdict only.
        var oracleValid = oracle.Evaluate(JsonSerializer.SerializeToElement(json)).IsValid;
        var oursValid = diags.All(d => d.Code != "S002");
        var ok = expected.SequenceEqual(got) && oracleValid == oursValid;
        if (ok) pass++;
        rows.Add(new { file = name, ok, expected, got, oracleValid, oursValid, messages = diags.Select(d => new { ptBR = d.Message("pt-BR"), en = d.Message("en") }) });
        if (!ok) Console.WriteLine($"corpus MISMATCH {name}: expected [{string.Join("; ", expected)}] got [{string.Join("; ", got)}] oracle={oracleValid} ours={oursValid}");
    }
    Save("corpus.json", new { pass, total, rows });
    Console.WriteLine($"corpus: {pass}/{total} match the golden and the oracle");
}

// ---------------------------------------------------------------- item 3: official JSON Schema Test Suite
if (Want("suite") && suiteDir.Length > 0)
{
    var files = Directory.GetFiles(Path.Combine(suiteDir, "tests/draft2020-12"), "*.json").OrderBy(f => f, StringComparer.Ordinal);
    var perFile = new List<object>();
    int inV = 0, inVPass = 0, all = 0, allPass = 0, skippedRemote = 0, compileErrors = 0;
    var failures = new List<object>();
    var n = 0;
    foreach (var file in files)
    {
        var groups = JsonNode.Parse(File.ReadAllText(file))!.AsArray();
        int fIn = 0, fInPass = 0, fAll = 0, fAllPass = 0;
        foreach (var g in groups)
        {
            var schema = g!["schema"]!;
            var text = schema.ToJsonString();
            if (text.Contains("http://localhost:1234", StringComparison.Ordinal)) { skippedRemote += g["tests"]!.AsArray().Count; continue; }
            var used = new SortedSet<string>(StringComparer.Ordinal);
            Keywords(schema, used);
            var inVocab = used.All(k => vocabulary.Contains(k));
            CorvusSchema? compiled = null;
            string? compileError = null;
            try { compiled = CorvusSchema.FromText(text, $"urn:jsts:{n++}", refreshCache: true); }
            catch (Exception e) { compileError = e.GetType().Name + ": " + e.Message; compileErrors++; }
            foreach (var t in g["tests"]!.AsArray())
            {
                var expect = (bool)t!["valid"]!;
                bool? got = null;
                try { got = compiled?.Validate(t["data"]?.ToJsonString() ?? "null"); } catch (Exception e) { compileError ??= "validate: " + e.GetType().Name + ": " + e.Message; }
                var ok = got == expect;
                all++; fAll++; if (ok) { allPass++; fAllPass++; }
                if (inVocab) { inV++; fIn++; if (ok) { inVPass++; fInPass++; } }
                if (!ok && failures.Count < 400)
                    failures.Add(new { file = Path.GetFileName(file), group = (string?)g["description"], test = (string?)t["description"], inVocab, expect, got, compileError });
            }
        }
        perFile.Add(new { file = Path.GetFileName(file), inVocabulary = fIn, inVocabularyPass = fInPass, all = fAll, allPass = fAllPass });
    }
    var commit = File.Exists(Path.Combine(suiteDir, ".commit")) ? File.ReadAllText(Path.Combine(suiteDir, ".commit")).Trim() : "unknown";
    Save("suite.json", new { suiteCommit = commit, inVocabulary = inV, inVocabularyPass = inVPass, all, allPass, skippedRemote, compileErrors, perFile, failures });
    Console.WriteLine($"suite: vocabulary {inVPass}/{inV}; whole draft 2020-12 {allPass}/{all}; remote-ref tests skipped {skippedRemote}");
}

// ---------------------------------------------------------------- item 4: patterns, ECMA-262 (Corvus and Node) vs .NET
if (Want("regex"))
{
    var cases = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "corpus/patterns.json")))!.AsArray();
    var schemaPatterns = new SortedSet<string>(StringComparer.Ordinal);
    Patterns(JsonNode.Parse(schemaText)!, schemaPatterns);
    var covered = cases.Select(c => (string)c!["pattern"]!).ToHashSet();
    var rows = new List<object>();
    var input = new JsonArray();
    foreach (var c in cases) foreach (var s in c!["samples"]!.AsArray()) input.Add(new JsonObject { ["pattern"] = (string)c["pattern"]!, ["value"] = (string)s! });
    var ecma = Node(input);
    var i = 0; var agree = 0; var corvusAgree = 0;
    foreach (var c in cases)
    {
        var p = (string)c!["pattern"]!;
        var corvus = CorvusSchema.FromText(new JsonObject { ["$schema"] = "https://json-schema.org/draft/2020-12/schema", ["type"] = "string", ["pattern"] = p }.ToJsonString(), $"urn:pattern:{i}");
        var dotnet = new Regex(p, RegexOptions.CultureInvariant);
        var dotnetEcma = new Regex(p, RegexOptions.ECMAScript | RegexOptions.CultureInvariant);
        foreach (var s in c["samples"]!.AsArray())
        {
            var v = (string)s!;
            var a = corvus.Validate(JsonSerializer.Serialize(v));
            var b = dotnet.IsMatch(v);
            var bE = dotnetEcma.IsMatch(v);
            var e = ecma?[input.IndexOf(input.First(x => (string)x!["pattern"]! == p && (string)x["value"]! == v))];
            var same = a == b && (e is null || e == a);
            var corvusEqualsEcma = e is null || e == a;
            if (same) agree++;
            rows.Add(new { pattern = p, value = v, corvus = a, nodeEcma = e, dotnet = b, dotnetEcmaScriptOption = bE, same, corvusEqualsEcma });
            if (corvusEqualsEcma) corvusAgree++;
            if (!same) Console.WriteLine($"regex DIFF /{p}/ '{v}': corvus={a} dotnet={b} node={e}");
        }
        i++;
    }
    Save("regex.json", new { corvusAgreesWithEcma = corvusAgree, schemaPatterns, uncovered = schemaPatterns.Where(p => !covered.Contains(p)), agree, total = rows.Count, nodeAvailable = ecma is not null, rows });
    Console.WriteLine($"regex: Corvus = Node ECMA-262 on {corvusAgree}/{rows.Count}; all three agree on {agree}/{rows.Count} samples")
    ;Console.WriteLine($"regex: {agree}/{rows.Count} samples agree (Corvus ECMA-262, .NET, Node {(ecma is null ? "n/a" : "yes")}); schema patterns not covered: {schemaPatterns.Count(p => !covered.Contains(p))}");
}

// ---------------------------------------------------------------- item 5: each keyword gives what the message needs
if (Want("messages"))
{
    var cases = new (string keyword, string schema, string instance, string pointer)[]
    {
        ("type", """{"type":"object","properties":{"a":{"type":"integer"}}}""", """{"a":"x"}""", "/a"),
        ("required", """{"type":"object","required":["a","b"]}""", """{"a":1}""", "/b"),
        ("additionalProperties", """{"type":"object","properties":{"a":{}},"additionalProperties":false}""", """{"a":1,"zz":2}""", "/zz"),
        ("pattern", """{"type":"object","properties":{"a":{"type":"string","pattern":"^[a-z]+$"}}}""", """{"a":"A1"}""", "/a"),
        ("enum", """{"type":"object","properties":{"a":{"enum":["x","y"]}}}""", """{"a":"z"}""", "/a"),
        ("const", """{"type":"object","properties":{"a":{"const":"x"}}}""", """{"a":"z"}""", "/a"),
        ("minimum", """{"type":"object","properties":{"a":{"type":"integer","minimum":1}}}""", """{"a":0}""", "/a"),
        ("maximum", """{"type":"object","properties":{"a":{"type":"integer","maximum":1}}}""", """{"a":2}""", "/a"),
        ("minItems", """{"type":"object","properties":{"a":{"type":"array","minItems":1}}}""", """{"a":[]}""", "/a"),
        ("maxItems", """{"type":"object","properties":{"a":{"type":"array","maxItems":1}}}""", """{"a":[1,2]}""", "/a"),
        ("minLength", """{"type":"object","properties":{"a":{"type":"string","minLength":2}}}""", """{"a":"x"}""", "/a"),
        ("maxLength", """{"type":"object","properties":{"a":{"type":"string","maxLength":2}}}""", """{"a":"xyz"}""", "/a"),
        ("uniqueItems", """{"type":"object","properties":{"a":{"type":"array","uniqueItems":true}}}""", """{"a":[1,1]}""", "/a"),
        ("propertyNames", """{"type":"object","properties":{"a":{"type":"object","propertyNames":{"pattern":"^[a-z]+$"}}}}""", """{"a":{"Bad":1}}""", "/a"),
        ("oneOf", """{"type":"object","properties":{"a":{"oneOf":[{"type":"object","required":["x"]},{"type":"object","required":["y"]}]}}}""", """{"a":{"z":1}}""", "/a"),
        ("items", """{"type":"object","properties":{"a":{"type":"array","items":{"type":"integer"}}}}""", """{"a":[1,"x"]}""", "/a/1"),
        ("$ref", """{"$defs":{"i":{"type":"integer"}},"type":"object","properties":{"a":{"$ref":"#/$defs/i"}}}""", """{"a":"x"}""", "/a"),
    };
    var rows = new List<object>();
    var ok = 0;
    foreach (var (kw, s, inst, ptr) in cases)
    {
        var doc = (JsonObject)JsonNode.Parse(s)!;
        doc["$schema"] = "https://json-schema.org/draft/2020-12/schema";
        var v = new CorvusStructuralValidator(new JsonObject(doc.Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))) { ["$id"] = $"urn:msg:{kw}" }.ToJsonString());
        var f = v.Validate(JsonNode.Parse(inst)!);
        // The library's own text is only checked for absence in what the platform renders.
        var expectedKeyword = kw is "items" or "$ref" ? "type" : kw;
        var good = f.Count == 1 && f[0].Keyword == expectedKeyword && f[0].InstancePointer == ptr;
        if (good) ok++;
        rows.Add(new { keyword = kw, expectedPointer = ptr, good, failures = f.Select(x => new { x.Keyword, x.InstancePointer, x.SchemaPointer }) });
        if (!good) Console.WriteLine($"messages: {kw} -> {string.Join("; ", f.Select(x => $"{x.Keyword} {x.InstancePointer} {x.SchemaPointer}"))}");
    }
    Save("messages.json", new { ok, total = cases.Length, rows, catalogIds = Messages.Ids });
    Console.WriteLine($"messages: {ok}/{cases.Length} keywords give keyword + instance pointer");
}

// ---------------------------------------------------------------- item 6: performance, warm, in process
if (Want("perf"))
{
    var big = Directory.GetFiles(Path.Combine(root, "corpus/valid"), "*.yaml").OrderByDescending(f => new FileInfo(f).Length).First();
    var bad = Path.Combine(root, "corpus/invalid/schema_unknown_key.flow.yaml");
    var sw = Stopwatch.StartNew();
    var validator = new CorvusStructuralValidator(schemaText);
    var compileMs = sw.Elapsed.TotalMilliseconds;
    var checker = new FlowChecker(validator);
    sw.Restart();
    checker.Check("big", File.ReadAllText(big));
    var firstMs = sw.Elapsed.TotalMilliseconds;
    sw.Restart();
    var oracle = OracleSchema.FromText(schemaText);
    var oracleJson = JsonSerializer.SerializeToElement(YamlJson.Load(File.ReadAllText(big)).Root);
    oracle.Evaluate(oracleJson);
    var oracleFirstMs = sw.Elapsed.TotalMilliseconds;
    var bigJson = YamlJson.Load(File.ReadAllText(big)).Root;
    double[] Measure(Action a, int n)
    {
        for (var i = 0; i < 200; i++) a();
        var t = new double[n];
        for (var i = 0; i < n; i++) { var s = Stopwatch.GetTimestamp(); a(); t[i] = Stopwatch.GetElapsedTime(s).TotalMilliseconds; }
        Array.Sort(t);
        return t;
    }
    object Stats(double[] t) => new { p50 = Math.Round(t[t.Length / 2], 4), p99 = Math.Round(t[(int)(t.Length * 0.99)], 4), max = Math.Round(t[^1], 4) };
    var structural = Measure(() => validator.Validate(bigJson), 3000);
    var fullValid = Measure(() => checker.Check("big", File.ReadAllText(big)), 2000);
    var fullInvalid = Measure(() => checker.Check("bad", File.ReadAllText(bad)), 2000);
    var oracleStructural = Measure(() => oracle.Evaluate(oracleJson), 3000);
    var res = new
    {
        file = Path.GetFileName(big), bytes = new FileInfo(big).Length,
        compileMs = Math.Round(compileMs, 1), firstCheckMs = Math.Round(firstMs, 1), oracleFirstMs = Math.Round(oracleFirstMs, 1),
        corvusStructuralMs = Stats(structural), checkValidFileMs = Stats(fullValid), checkInvalidFileMs = Stats(fullInvalid), oracleStructuralMs = Stats(oracleStructural),
        cpus = Environment.ProcessorCount, os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
    };
    Save("perf.json", res);
    Console.WriteLine("perf: " + JsonSerializer.Serialize(res));
}
return 0;

static void Keywords(JsonNode node, ISet<string> used)
{
    // Keys at schema positions; names under properties/$defs/patternProperties are not keywords; enum/const values are data.
    if (node is JsonArray a) { foreach (var x in a) if (x is not null) Keywords(x, used); return; }
    if (node is not JsonObject o) return;
    foreach (var (k, v) in o)
    {
        used.Add(k);
        if (v is null) continue;
        if (k is "properties" or "$defs" or "definitions" or "patternProperties" or "dependentSchemas")
        { if (v is JsonObject m) foreach (var (_, sub) in m) if (sub is not null) Keywords(sub, used); }
        else if (k is "enum" or "const" or "examples" or "default" or "required" or "dependentRequired") { }
        else Keywords(v, used);
    }
}

static void Patterns(JsonNode node, ISet<string> found)
{
    if (node is JsonArray a) { foreach (var x in a) if (x is not null) Patterns(x, found); return; }
    if (node is not JsonObject o) return;
    foreach (var (k, v) in o)
    {
        if (k == "pattern" && v is JsonValue s && s.TryGetValue<string>(out var p)) found.Add(p);
        else if (v is not null) Patterns(v, found);
    }
}

static bool?[]? Node(JsonArray input)
{
    // ECMA-262 reference: Node's RegExp with the "u" flag, as JSON Schema implementations commonly use.
    try
    {
        var psi = new ProcessStartInfo("node", ["-e", "let d='';process.stdin.on('data',c=>d+=c).on('end',()=>{const a=JSON.parse(d);process.stdout.write(JSON.stringify(a.map(x=>new RegExp(x.pattern,'u').test(x.value))))})"])
        { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        p.StandardInput.Write(input.ToJsonString());
        p.StandardInput.Close();
        var outText = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return JsonSerializer.Deserialize<bool?[]>(outText);
    }
    catch { return null; }
}
