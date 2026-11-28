extern alias CliHost;

using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The local SDK (RF-005, DEC-25): the official example runs on the developer's workstation with the
/// documented command and no core (CA-005.1), a dependency outside the exported catalog is warned about locally and
/// refused at publication (CA-005.2), the SDK has no way to read a secret from the core (CA-005.3), and the
/// publication it makes through the CLI is refused outside development (CA-005.4).</summary>
public sealed partial class FlowRoutesTests
{
    private static readonly string Repository = FindRepository();

    private static string FindRepository()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "AutomatRpa.slnx")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }

    private static readonly string[] PythonNames = ["python3", "python"];

    private static readonly string[] NetworkModules = ["socket", "ssl", "http", "urllib", "asyncio", "requests", "xmlrpc", "ftplib", "smtplib"];

    private static string PythonOnPath() => PythonNames.SelectMany(name =>
            (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
                .SelectMany(d => new[] { Path.Combine(d, name + ".exe"), Path.Combine(d, name) }))
        .First(File.Exists);

    /// <summary>The SDK's documented command, <c>python -m automatrpa</c>, from the SDK's source folder.</summary>
    private static async Task<(int Code, string Output, string Error)> Sdk(params string[] args)
    {
        var start = new ProcessStartInfo(PythonOnPath()) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.Combine(Repository, "sdk", "python") };
        start.ArgumentList.Add("-m");
        start.ArgumentList.Add("automatrpa");
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["PYTHONPATH"] = Path.Combine(Repository, "sdk", "python", "src");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, await output, await error);
    }

    private (int Code, string Output, string Error) CliAs(string user, params string[] args)
    {
        var profile = Path.Combine(directory, "profile-" + user);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = CliHost::AutomatRpa.Cli.DomainCommands.TryRun(args, new StringReader(Password + "\n"), output, error, profile)
            ?? CliHost::AutomatRpa.Cli.StepTypeCommands.TryRun(args, output, error, profile) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    private string StepTypeFolder(string name, string version, params (string Name, string Version)[] dependencies)
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, "sdk-" + name + "-" + version)).FullName;
        var manifest = new JsonObject
        {
            ["manifest_version"] = 1,
            ["name"] = name,
            ["version"] = version,
            ["contract_version"] = 1,
            ["runtime"] = new JsonObject { ["language"] = "python", ["version"] = "3.12" },
            ["entry_point"] = new JsonObject { ["path"] = "main.py" },
            ["dependencies"] = new JsonArray([.. dependencies.Select(d => (JsonNode)new JsonObject { ["name"] = d.Name, ["version"] = d.Version })]),
        };
        File.WriteAllText(Path.Combine(folder, "manifest.json"), manifest.ToJsonString());
        File.WriteAllText(Path.Combine(folder, "main.py"), "print('fake step')\n");
        Directory.CreateDirectory(Path.Combine(folder, "__pycache__"));
        File.WriteAllText(Path.Combine(folder, "__pycache__", "main.cpython-312.pyc"), "left out");
        return folder;
    }

    [Fact]
    public async Task CA_005_1_the_official_example_runs_locally_with_the_documented_command_without_the_core()
    {
        // No core is started: the run happens on the workstation only.
        var example = Path.Combine(Repository, "sdk", "python", "examples", "hello");
        var run = await Sdk("run", example, "--inputs", Path.Combine(example, "inputs.json"));

        Assert.True(run.Code == 0, run.Error);
        Assert.Equal("""{"greeting": "hello, Ana", "letters": 3}""", run.Output.Trim());
        Assert.Contains("python -m automatrpa run examples/hello --inputs examples/hello/inputs.json",
            await File.ReadAllTextAsync(Path.Combine(Repository, "sdk", "python", "README.md"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_005_2_a_dependency_outside_the_exported_catalog_is_warned_about_locally_and_refused_at_publication()
    {
        await Start();
        CatalogWheel("fake-http", "2.31.0");
        var login = CliAs("developer", "login", "--server", new Uri(core!.ApiAddress!, "/").ToString(), "--user", "developer", "--pin", pinned!);
        Assert.True(login.Code == 0, login.Error);
        var exported = Path.Combine(directory, "catalog.txt");
        Assert.Equal(0, CliAs("developer", "catalog", "export", "--out", exported).Code);
        var folder = StepTypeFolder("fake.sdk.deps", "1.0.0", ("fake-http", "2.31.0"), ("fake-absent", "1.0"));

        var warned = await Sdk("check", folder, "--catalog", exported);
        var refused = CliAs("developer", "step-type", "publish", folder, "--environment", "development");

        Assert.Equal(1, warned.Code);
        Assert.Contains("warning: fake-absent==1.0 is not in the catalog", warned.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-http", warned.Error, StringComparison.Ordinal);
        Assert.Equal(1, refused.Code);
        Assert.Contains("catalog.dependency_missing", refused.Error, StringComparison.Ordinal);
        Assert.Contains("fake-absent==1.0", refused.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void CA_005_3_no_operation_of_the_sdk_reads_a_secret_from_the_core()
    {
        // The SDK has no network code: the only way to the core is the product CLI, which publishes and never
        // returns a secret value (RF-011); local runs take credentials from the developer's own files.
        var imports = new Regex(@"^\s*(?:from|import)\s+([A-Za-z_][\w]*)", RegexOptions.Multiline);
        var sources = Directory.GetFiles(Path.Combine(Repository, "sdk", "python", "src", "automatrpa"), "*.py");
        Assert.NotEmpty(sources);
        foreach (var source in sources)
        {
            var modules = imports.Matches(File.ReadAllText(source)).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            Assert.Empty(modules.Intersect(NetworkModules));
        }
    }

    [Fact]
    public async Task CA_005_4_publishing_through_the_cli_the_sdk_calls_is_refused_outside_development()
    {
        await Start();
        var login = CliAs("developer", "login", "--server", new Uri(core!.ApiAddress!, "/").ToString(), "--user", "developer", "--pin", pinned!);
        Assert.True(login.Code == 0, login.Error);
        var folder = StepTypeFolder("fake.sdk.publish", "1.0.0");

        var production = CliAs("developer", "step-type", "publish", folder, "--environment", "production");
        var development = CliAs("developer", "step-type", "publish", folder, "--environment", "development");
        var again = CliAs("developer", "step-type", "publish", folder, "--environment", "development");
        var next = CliAs("developer", "step-type", "publish", StepTypeFolder("fake.sdk.publish", "1.1.0"), "--environment", "development", "--format", "json");
        var listed = CliAs("developer", "step-type", "list", "--environment", "development");

        Assert.Equal(77, production.Code);
        Assert.Contains("(403)", production.Error, StringComparison.Ordinal);
        Assert.True(development.Code == 0, development.Error);
        Assert.Contains("step type fake.sdk.publish 1.0.0 published", development.Output, StringComparison.Ordinal);
        Assert.True(again.Code == 0, again.Error);
        Assert.True(next.Code == 0, next.Error);
        Assert.Equal("1.1.0", (string?)JsonNode.Parse(next.Output)!["version"]);
        // The cache of the Python bytecode is not part of the version.
        Assert.DoesNotContain(JsonNode.Parse(next.Output)!["files"]!.AsArray(), f => ((string)f!["path"]!).Contains("__pycache__", StringComparison.Ordinal));
        Assert.Contains("fake.sdk.publish\tcustom\t1.0.0, 1.1.0", listed.Output, StringComparison.Ordinal);
        Assert.Equal(64, CliAs("developer", "step-type", "publish", folder, "--unknown", "x").Code);
        Assert.Equal(66, CliAs("developer", "step-type", "publish", Path.Combine(directory, "missing")).Code);
    }
}
