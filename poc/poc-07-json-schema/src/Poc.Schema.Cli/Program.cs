using System.Text.Json;
using Poc.Schema;

// flowcheck: structural validation of flow files, as the product CLI would run it (cold start measured here).
// Usage: flowcheck [--lang pt-BR|en] <file.flow.yaml>...   Prints a JSON array of diagnostics; exit 1 if any.
var lang = "pt-BR";
var files = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--lang" && i + 1 < args.Length) lang = args[++i];
    else files.Add(args[i]);
}
using var s = typeof(Program).Assembly.GetManifestResourceStream("flow-v1.schema.json")!;
var checker = new FlowChecker(new CorvusStructuralValidator(new StreamReader(s).ReadToEnd()));
var count = 0;
using var stdout = Console.OpenStandardOutput();
using (var w = new Utf8JsonWriter(stdout, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
{
    w.WriteStartArray();
    foreach (var f in files)
    {
        var (diags, _) = checker.Check(Path.GetFileName(f), File.ReadAllText(f));
        foreach (var d in diags)
        {
            count++;
            w.WriteStartObject();
            w.WriteString("code", d.Code);
            w.WriteString("message", d.Message(lang));
            w.WriteString("file", d.File);
            w.WriteNumber("line", d.Line);
            w.WriteNumber("column", d.Column);
            w.WriteString("path", d.Path);
            w.WriteEndObject();
        }
    }
    w.WriteEndArray();
}
Console.WriteLine();
return count == 0 ? 0 : 1;

public partial class Program;
