extern alias CliHost;

using System.Text.Json.Nodes;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using AutomatRpa.Flow.Catalog;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>RF-001 and RF-005: the CLI's <c>validate</c>, which the Python SDK calls, gives the same result as the
/// validation at publication in the core (CA-001.3).</summary>
public class CliValidateTests
{
    private static readonly string Corpus = Path.Combine(AppContext.BaseDirectory, "Corpus");
    private static readonly string Catalog = Path.Combine(AppContext.BaseDirectory, "Catalog");

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = Cli.Run(args, output, error);
        return (code, output.ToString(), error.ToString());
    }

    public static TheoryData<string> CorpusFiles() =>
        [.. Directory.GetFiles(Corpus, "*.flow.yaml", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Corpus, f)).Order(StringComparer.Ordinal)];

    [Theory]
    [MemberData(nameof(CorpusFiles))]
    public void CA_001_3_local_validation_by_the_cli_equals_validation_at_publication(string file)
    {
        var path = Path.Combine(Corpus, file);
        var (code, output, _) = Run("validate", "--catalog", Catalog, "--format", "json", path);
        var local = JsonNode.Parse(output)!.AsArray().Single()!;

        var directory = Directory.CreateTempSubdirectory("arp-cli-").FullName;
        try
        {
            var database = Path.Combine(directory, "platform.db");
            new Migrator(TimeProvider.System).Migrate(database, PlatformMigrations.All);
            using var connection = PlatformDatabase.Open(database);
            using (var seed = connection.CreateCommand())
            {
                seed.CommandText = """
                    INSERT INTO environments (id, kind, name) VALUES ('env-test', 'development', 'test');
                    INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder-test', 'env-test', 'test', 0);
                    """;
                seed.ExecuteNonQuery();
            }

            var catalog = new InMemoryStepTypeCatalog(Directory.GetFiles(Catalog, "*.json").Select(f => StepTypeManifest.Parse(File.ReadAllText(f))));
            var published = new FlowPublisher(connection, catalog, TimeProvider.System).Publish(
                new FlowPublishRequest("env-test", "folder-test", Path.GetFileName(path), File.ReadAllBytes(path), FlowOrigin.Sdk, "tester"));

            var atPublication = published.Diagnostics.Select(d =>
                $"{d.Code} {d.Line}:{d.Column} {d.Path} {string.Join(";", d.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={a.Value}"))}");
            var byCli = local["diagnostics"]!.AsArray().Select(d =>
                $"{(string)d!["code"]!} {(int)d["line"]!}:{(int)d["column"]!} {(string)d["path"]!} {string.Join(";", d["arguments"]!.AsObject().Select(a => $"{a.Key}={(string)a.Value!}"))}");
            Assert.Equal(atPublication, byCli);
            Assert.Equal(published.IsPublished, (bool)local["valid"]!);
            Assert.Equal(published.IsPublished ? 0 : 1, code);
            if (published.IsPublished)
            {
                Assert.Equal(published.ContentHash, (string?)local["content_hash"]);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RF_005_text_output_has_file_position_code_message_and_path()
    {
        var (code, output, _) = Run("validate", "--catalog", Catalog, Path.Combine(Corpus, "invalid", "missing_input.flow.yaml"));

        Assert.Equal(Cli.Invalid, code);
        Assert.Matches(@"missing_input\.flow\.yaml:\d+:\d+: flow\.missing_input: .+ \[steps\[0\]\]", output);
    }

    [Fact]
    public void RF_005_valid_files_print_nothing_and_exit_0()
    {
        var (code, output, error) = Run("validate", "--catalog", Catalog, "--format", "text",
            Path.Combine(Corpus, "valid", "sequence_with_expressions.flow.yaml"), Path.Combine(Corpus, "valid", "extra_valid_coercion.flow.yaml"));

        Assert.Equal((Cli.Ok, string.Empty, string.Empty), (code, output, error));
    }

    [Fact]
    public void RF_005_without_a_catalog_every_step_type_is_unknown()
    {
        var (code, output, _) = Run("validate", "--format", "json", Path.Combine(Corpus, "valid", "sequence_and_retry.flow.yaml"));

        Assert.Equal(Cli.Invalid, code);
        Assert.Contains("flow.unknown_step_type", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("validate")]
    [InlineData("validate", "--format", "xml", "a.flow.yaml")]
    [InlineData("validate", "--unknown", "a.flow.yaml")]
    [InlineData("validate", "--catalog")]
    public void RF_005_a_wrong_command_line_prints_the_usage_and_exits_64(params string[] args)
    {
        var (code, _, error) = Run(args);

        Assert.Equal(Cli.Usage, code);
        Assert.Contains("usage", error, StringComparison.Ordinal);
    }

    [Fact]
    public void RF_005_an_unreadable_file_or_catalog_exits_66()
    {
        Assert.Equal(Cli.NoInput, Run("validate", Path.Combine(Corpus, "missing.flow.yaml")).Code);
        Assert.Equal(Cli.NoInput, Run("validate", "--catalog", Path.Combine(Catalog, "nowhere"), Path.Combine(Corpus, "valid", "sequence_and_retry.flow.yaml")).Code);

        var bad = Directory.CreateTempSubdirectory("arp-catalog-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(bad, "broken.json"), "{ \"name\": \"x\" }");
            var (code, _, error) = Run("validate", "--catalog", bad, Path.Combine(Corpus, "valid", "sequence_and_retry.flow.yaml"));
            Assert.Equal(Cli.NoInput, code);
            Assert.Contains("catalog", error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(bad, recursive: true);
        }
    }
}
