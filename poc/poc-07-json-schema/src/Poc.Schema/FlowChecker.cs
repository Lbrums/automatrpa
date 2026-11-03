using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Poc.Schema;

/// <summary>A diagnostic as the platform reports it: a code, a message id with arguments (rendered from the
/// platform's own catalog, RNF-017) and the YAML position (CA-001.2).</summary>
public sealed record Diagnostic(string Code, string MessageId, IReadOnlyDictionary<string, string> Args, string File, int Line, int Column, string Path)
{
    public string Message(string lang = "pt-BR") => Messages.Render(lang, MessageId, Args);
}

/// <summary>Version check (S001), schema-guided typing of plain scalars, structural validation (S002).</summary>
public sealed class FlowChecker(IStructuralValidator validator)
{
    static readonly Regex Version = new(@"^automatrpa/flow/v([0-9]+)$", RegexOptions.CultureInvariant);

    public (List<Diagnostic> diags, JsonNode json) Check(string file, string text)
    {
        var y = YamlJson.Load(text);
        var diags = new List<Diagnostic>();
        if (y.Root is JsonObject o && o["schema"] is JsonValue sv && sv.TryGetValue<string>(out var s) && Version.Match(s) is { Success: true } m && m.Groups[1].Value != "1")
        {
            var p = y.Find("/schema");
            diags.Add(new Diagnostic("S001", "schema.version", new Dictionary<string, string> { ["found"] = s, ["supported"] = "automatrpa/flow/v1" }, file, p.Line, p.Column, p.Path));
            return (diags, y.Root);
        }
        IReadOnlyList<Failure> failures;
        // Schema-guided typing: a plain scalar the schema wants as text becomes its source text (ADR-005).
        for (var round = 0; ; round++)
        {
            failures = validator.Validate(y.Root);
            var retyped = failures.Where(f => f.Keyword == "type" && Expects(f.SchemaNode, "string")).Count(f => y.Retype(f.InstancePointer));
            if (retyped == 0 || round > 8) break;
        }
        foreach (var f in failures)
        {
            var (id, args, pointer) = Describe(f);
            var p = y.Find(pointer);
            diags.Add(new Diagnostic("S002", id, args, file, p.Line, p.Column, p.Path));
        }
        return (diags, y.Root);
    }

    static bool Expects(JsonNode? typeNode, string t) => typeNode switch
    {
        JsonValue v => (string?)v == t,
        JsonArray a => a.Any(x => (string?)x == t),
        _ => false,
    };

    /// <summary>Turns a failed keyword into a message id with arguments. Everything comes from the schema and
    /// the instance, never from the library's text.</summary>
    static (string id, Dictionary<string, string> args, string pointer) Describe(Failure f)
    {
        var args = new Dictionary<string, string>();
        var leaf = f.InstancePointer.Length == 0 ? "" : Pointers.Unescape(f.InstancePointer[(f.InstancePointer.LastIndexOf('/') + 1)..]);
        switch (f.Keyword)
        {
            case "additionalProperties":
                args["key"] = leaf;
                return ("schema.unknownKey", args, f.InstancePointer);
            case "required":
                // Corvus points at the missing member; the position is its object's.
                args["keys"] = leaf;
                return ("schema.required", args, f.InstancePointer.Length == 0 ? "" : f.InstancePointer[..f.InstancePointer.LastIndexOf('/')]);
            case "type":
                args["expected"] = f.SchemaNode is JsonArray ta ? string.Join(" | ", ta.Select(x => (string)x!)) : (string?)f.SchemaNode ?? "?";
                args["actual"] = KindOf(f.Instance);
                return ("schema.type", args, f.InstancePointer);
            case "pattern":
            {
                // Hint by the definition that holds the pattern (/$defs/duration/pattern), else by the property.
                var sp = f.SchemaPointer.Split('/');
                var def = sp.Length >= 3 && sp[1] == "$defs" ? sp[2] : leaf;
                args["value"] = Show((string?)f.Instance?.AsValue() ?? "");
                return (Messages.HasPatternHint(def) ? "schema.pattern." + def : "schema.pattern", args, f.InstancePointer);
            }
            case "enum":
                args["allowed"] = string.Join(", ", (f.SchemaNode as JsonArray)?.Select(x => x?.ToJsonString() ?? "null") ?? []);
                return ("schema.enum", args, f.InstancePointer);
            case "const":
                args["allowed"] = f.SchemaNode?.ToJsonString() ?? "null";
                return ("schema.enum", args, f.InstancePointer);
            case "minimum" or "maximum" or "minItems" or "maxItems" or "minLength" or "maxLength":
                args["limit"] = f.SchemaNode?.ToJsonString() ?? "?";
                return ("schema." + f.Keyword, args, f.InstancePointer);
            case "uniqueItems":
                return ("schema.uniqueItems", args, f.InstancePointer);
            case "propertyNames":
                args["key"] = leaf;
                return ("schema.propertyNames", args, f.InstancePointer);
            case "oneOf":
            {
                var kinds = (f.SchemaNode as JsonArray)?.Select(b => ((b as JsonObject)?["required"] as JsonArray)?.Select(r => (string)r!).LastOrDefault()).Where(k => k is not null) ?? [];
                args["kinds"] = string.Join(", ", kinds);
                return ("schema.oneOf", args, f.InstancePointer);
            }
            default:
                return ("schema.invalid", args, f.InstancePointer);
        }
    }

    static string KindOf(JsonNode? n) => n switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.String => "string",
            System.Text.Json.JsonValueKind.Number => v.TryGetValue<long>(out _) ? "integer" : "number",
            System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => "boolean",
            _ => "null",
        },
        _ => "?",
    };

    /// <summary>Untrusted text in a message: printable characters only, truncated (T-09).</summary>
    static string Show(string s) => new(s.Take(80).Select(c => char.IsControl(c) ? '?' : c).ToArray());
}

/// <summary>The platform's message catalog (RNF-017). Library messages never reach the user.</summary>
public static class Messages
{
    static readonly Dictionary<string, Dictionary<string, string>> Catalog = new()
    {
        ["pt-BR"] = new()
        {
            ["schema.version"] = "formato de fluxo '{found}' não suportado; esta versão aceita {supported}",
            ["schema.unknownKey"] = "chave desconhecida '{key}'",
            ["schema.required"] = "falta {keys}",
            ["schema.type"] = "esperado {expected}, encontrado {actual}",
            ["schema.pattern"] = "valor '{value}' fora do formato esperado",
            ["schema.pattern.duration"] = "esperada uma duração como 500ms, 30s, 5m, 2h ou 1d; encontrado '{value}'",
            ["schema.pattern.identifier"] = "esperado um identificador: letras minúsculas, dígitos e _, começando por letra",
            ["schema.pattern.uses"] = "esperado <tipo de etapa>@<maior>.<menor>.<correção>, por exemplo http.request@1.0.0",
            ["schema.pattern.flow"] = "esperado <fluxo>@<versão>, por exemplo notify_owner@3",
            ["schema.pattern.schema"] = "esperado automatrpa/flow/v<N>",
            ["schema.pattern.typeName"] = "tipo desconhecido '{value}'",
            ["schema.enum"] = "valor não permitido; use um de: {allowed}",
            ["schema.minimum"] = "o valor mínimo é {limit}",
            ["schema.maximum"] = "o valor máximo é {limit}",
            ["schema.minItems"] = "a lista precisa de pelo menos {limit} item(ns)",
            ["schema.maxItems"] = "a lista aceita no máximo {limit} item(ns)",
            ["schema.minLength"] = "o texto precisa de pelo menos {limit} caractere(s)",
            ["schema.maxLength"] = "o texto aceita no máximo {limit} caractere(s)",
            ["schema.uniqueItems"] = "a lista não pode ter itens repetidos",
            ["schema.propertyNames"] = "nome '{key}' inválido",
            ["schema.oneOf"] = "não é possível saber o tipo deste nó; use uma destas chaves: {kinds}",
            ["schema.invalid"] = "o documento não segue o esquema do fluxo",
        },
        ["en"] = new()
        {
            ["schema.version"] = "unsupported flow format '{found}'; this version supports {supported}",
            ["schema.unknownKey"] = "unknown key '{key}'",
            ["schema.required"] = "missing {keys}",
            ["schema.type"] = "expected {expected}, found {actual}",
            ["schema.pattern"] = "value '{value}' does not have the expected format",
            ["schema.pattern.duration"] = "expected a duration such as 500ms, 30s, 5m, 2h or 1d; found '{value}'",
            ["schema.pattern.identifier"] = "expected an identifier: lowercase letters, digits and _, starting with a letter",
            ["schema.pattern.uses"] = "expected <step type>@<major>.<minor>.<patch>, for example http.request@1.0.0",
            ["schema.pattern.flow"] = "expected <flow id>@<version>, for example notify_owner@3",
            ["schema.pattern.schema"] = "expected automatrpa/flow/v<N>",
            ["schema.pattern.typeName"] = "unknown type '{value}'",
            ["schema.enum"] = "value not allowed; use one of: {allowed}",
            ["schema.minimum"] = "the minimum is {limit}",
            ["schema.maximum"] = "the maximum is {limit}",
            ["schema.minItems"] = "the list needs at least {limit} item(s)",
            ["schema.maxItems"] = "the list takes at most {limit} item(s)",
            ["schema.minLength"] = "the text needs at least {limit} character(s)",
            ["schema.maxLength"] = "the text takes at most {limit} character(s)",
            ["schema.uniqueItems"] = "the list cannot repeat items",
            ["schema.propertyNames"] = "invalid name '{key}'",
            ["schema.oneOf"] = "cannot tell what kind of node this is; use one of these keys: {kinds}",
            ["schema.invalid"] = "the document does not follow the flow schema",
        },
    };

    public static bool HasPatternHint(string def) => Catalog["en"].ContainsKey("schema.pattern." + def);

    public static IEnumerable<string> Ids => Catalog["en"].Keys;

    public static string Render(string lang, string id, IReadOnlyDictionary<string, string> args)
    {
        var text = Catalog.GetValueOrDefault(lang, Catalog["en"]).GetValueOrDefault(id, id);
        foreach (var (k, v) in args) text = text.Replace("{" + k + "}", v, StringComparison.Ordinal);
        return text;
    }
}
