using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Poc.Flow.Tests;

/// <summary>RF-001 static validation over the sample flows (CA-001.1 to CA-001.4, CA-002.6).</summary>
public class ValidationTests
{
    public static TheoryData<string> Valid() => new(Directory.GetFiles(Paths.Samples("valid"), "*.yaml").Select(Path.GetFileName).Order()!);
    public static TheoryData<string> Invalid() => new(Directory.GetFiles(Paths.Samples("invalid"), "*.yaml").Select(Path.GetFileName).Order()!);

    [Theory, MemberData(nameof(Valid))]
    public void CA_001_1_valid_flow_is_accepted_locally_and_at_publication(string file)
    {
        var path = Path.Combine(Paths.Samples("valid"), file);
        Assert.Empty(FlowValidation.ValidateFile(path, Paths.Local()));
        Assert.Empty(FlowValidation.ValidateFile(path, Paths.Publish()));
    }

    [Theory, MemberData(nameof(Invalid))]
    public void CA_001_2_invalid_flow_reports_code_with_file_line_and_path(string file)
    {
        var path = Path.Combine(Paths.Samples("invalid"), file);
        var header = File.ReadLines(path).Take(2).ToArray();
        var expected = header[0]["# expect: ".Length..];
        var catalog = header[1].EndsWith("publish") ? Paths.Publish() : Paths.Local();

        var diags = FlowValidation.ValidateFile(path, catalog);

        Assert.NotEmpty(diags);
        Assert.All(diags, d => Assert.Equal(expected, d.Code));
        Assert.All(diags, d =>
        {
            Assert.Equal(file, d.File);
            Assert.True(d.Line >= 3, $"line {d.Line} should point into the document, below the header comments");
            Assert.True(d.Column >= 1);
            Assert.False(string.IsNullOrWhiteSpace(d.Message));
        });
    }

    [Fact]
    public void CA_001_3_vault_names_are_checked_only_at_publication()
    {
        var path = Path.Combine(Paths.Samples("invalid"), "credential_not_in_environment.flow.yaml");
        Assert.Empty(FlowValidation.ValidateFile(path, Paths.Local()));
        Assert.Equal("V006", Assert.Single(FlowValidation.ValidateFile(path, Paths.Publish())).Code);
    }

    [Fact]
    public void CA_001_3_cli_gives_the_same_diagnostics_as_in_process_validation()
    {
        var files = Directory.GetFiles(Paths.Samples("invalid"), "*.yaml").Order().ToArray();
        var inProcess = files.SelectMany(f => FlowValidation.ValidateFile(f, Paths.Local())).ToList();

        var cli = Path.Combine(AppContext.BaseDirectory, "flowc.dll");
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in new[] { cli, "validate" }.Concat(files).Concat(["--catalog", Paths.CatalogDir, "--json"])) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();

        var fromCli = JsonSerializer.Deserialize<List<Wire>>(stdout, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!
            .Select(w => new Diagnostic(w.Code, w.Message, w.File, w.Line, w.Column, w.Path)).ToList();
        Assert.Equal(1, p.ExitCode);
        Assert.Equal(inProcess, fromCli);
    }

    sealed record Wire(string Code, string Message, string File, int Line, int Column, string Path);

    [Fact]
    public void CA_001_4_unsupported_format_version_is_rejected_explicitly()
    {
        var d = Assert.Single(FlowValidation.Validate("schema: automatrpa/flow/v7\nid: x\nsteps: []\n"u8.ToArray(), "x.flow.yaml", Paths.Local()));
        Assert.Equal("S001", d.Code);
        Assert.Contains("automatrpa/flow/v1", d.Message);
    }

    [Fact]
    public void CA_001_6_published_schema_is_valid_json_schema_2020_12()
    {
        // The schema itself is compiled by FlowLoader on first use; every valid sample goes through it.
        var text = FlowLoader.SchemaText();
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", System.Text.Json.Nodes.JsonNode.Parse(text)!["$schema"]!.GetValue<string>());
    }

    /// <summary>Golden files for the Python SDK test: the CLI output it must reproduce.</summary>
    [Fact]
    public void Golden_files_match_in_process_diagnostics()
    {
        Directory.CreateDirectory(Paths.Golden);
        var options = FlowValidation.JsonOptions;
        foreach (var f in Directory.GetFiles(Paths.Samples("invalid"), "*.yaml").Order())
        {
            var golden = Path.Combine(Paths.Golden, Path.GetFileName(f) + ".json");
            var actual = JsonSerializer.Serialize(FlowValidation.ValidateFile(f, Paths.Local()), options) + "\n";
            if (Environment.GetEnvironmentVariable("POC_UPDATE_GOLDEN") == "1") File.WriteAllText(golden, actual);
            Assert.Equal(File.ReadAllText(golden), actual);
        }
    }
}
