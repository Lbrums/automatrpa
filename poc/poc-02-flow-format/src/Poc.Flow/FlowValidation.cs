using System.Text.Encodings.Web;
using System.Text.Json;

namespace Poc.Flow;

/// <summary>The whole validation of one file, as the core, the CLI and the IDE run it.</summary>
public static class FlowValidation
{
    /// <summary>Wire format of diagnostics for the CLI and the SDK.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static List<Diagnostic> ValidateFile(string path, Catalog catalog) =>
        Validate(File.ReadAllBytes(path), Path.GetFileName(path), catalog);

    public static List<Diagnostic> Validate(byte[] content, string file, Catalog catalog)
    {
        var diags = new List<Diagnostic>();
        var doc = FlowLoader.Load(content, file, diags);
        if (doc is not null) diags.AddRange(new FlowValidator(catalog).Validate(doc));
        return diags.OrderBy(d => d.Line).ThenBy(d => d.Column).ThenBy(d => d.Code).ToList();
    }
}
