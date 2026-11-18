using System.Text.Json.Nodes;

namespace AutomatRpa.Flow.Tests;

/// <summary>The flow corpus of ADR-011, decision 4: valid flows of every construct and invalid flows of every
/// structural rule, each with the exact code, line, column and path expected (CA-001.2). It gates every update
/// of the validation library.</summary>
public class CorpusTests
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Corpus");

    private static readonly JsonObject Expected =
        (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "expected.json")))!["files"]!;

    public static TheoryData<string> Files() => [.. Expected.Select(e => e.Key)];

    [Theory]
    [MemberData(nameof(Files))]
    public void CA_001_2_each_error_gives_file_line_column_path_and_reason(string file)
    {
        var name = Path.GetFileName(file);
        var result = new FlowStructureValidator().Validate(name, File.ReadAllBytes(Path.Combine(Root, file)));

        var expected = Expected[file]!.AsArray().Select(d => (
            (string)d!["code"]!, (int)d["line"]!, (int)d["column"]!, (string)d["path"]!,
            string.Join(";", d["arguments"]!.AsObject().OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={(string)a.Value!}")))).ToList();
        var actual = result.Diagnostics.Select(d => (
            d.Code, d.Line, d.Column, d.Path,
            string.Join(";", d.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={a.Value}")))).ToList();
        Assert.Equal(expected, actual);
        Assert.All(result.Diagnostics, d => Assert.Equal(name, d.File));
        Assert.Equal(result.Diagnostics.Count == 0, result.Document is not null);
    }

    [Fact]
    public void CA_001_2_the_expectations_cover_every_corpus_file()
    {
        var files = Directory.GetFiles(Root, "*.flow.yaml", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Root, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
        Assert.Equal(files, Expected.Select(e => e.Key).Order(StringComparer.Ordinal));
        Assert.All(Directory.GetFiles(Path.Combine(Root, "valid")), f => Assert.Empty(Expected[$"valid/{Path.GetFileName(f)}"]!.AsArray()));
    }
}
