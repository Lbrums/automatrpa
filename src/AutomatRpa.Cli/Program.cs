using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Flow;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Diagnostics;

namespace AutomatRpa.Cli;

/// <summary>Entry point of the local CLI.</summary>
public static class Program
{
    /// <summary>Success.</summary>
    public const int Ok = 0;

    /// <summary>At least one file is invalid.</summary>
    public const int Invalid = 1;

    /// <summary>The command line is wrong (sysexits EX_USAGE).</summary>
    public const int Usage = 64;

    /// <summary>A file or the catalog could not be read (sysexits EX_NOINPUT).</summary>
    public const int NoInput = 66;

    private static readonly string Help = """
        usage:
          automatrpa --version
          automatrpa validate [--catalog <folder of step-type manifests>] [--format text|json] <file.flow.yaml>...
        """ + "\n" + string.Join('\n', DomainCommands.Help, FlowRunCommands.Help, StepTypeCommands.Help, InstallCommands.Help, InstallerCommands.Help, UpdateCommands.Help, AdminCommands.Help, AgentAdminCommands.Help);

    /// <summary>Runs the program and returns the process exit code.</summary>
    public static int Main(string[] args)
    {
        // Cel.NET writes syntax errors to the standard error as well (ADR-005); the CLI reports them itself, so the
        // library's copy is dropped and the CLI keeps the real standard error for its own messages.
        var error = Console.Error;
        Console.SetError(TextWriter.Null);
        try
        {
            return Run(args, Console.Out, error);
        }
        finally
        {
            Console.SetError(error);
        }
    }

    /// <summary>Runs a command with the given output streams.</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error) => Run(args, null, output, error);

    /// <summary>Runs a command with the given streams; <paramref name="input"/> gives the secrets a command
    /// reads, null for the standard input.</summary>
    public static int Run(string[] args, TextReader? input, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (SecretArguments.Find(args) is { } secret)
        {
            error.WriteLine($"'{secret}' is refused: {SecretArguments.Guidance}");
            return Usage;
        }

        switch (args)
        {
            case ["--version"]:
                output.WriteLine(ProductVersion());
                return Ok;
            case ["validate", .. var rest]:
                return Validate(rest, output, error);
            default:
                var code = InstallerCommands.TryRun(args, output, error) ?? InstallCommands.TryRun(args, output, error) ?? UpdateCommands.TryRun(args, input, output, error) ?? FlowRunCommands.TryRun(args, output, error) ?? StepTypeCommands.TryRun(args, output, error) ?? DomainCommands.TryRun(args, input, output, error) ?? AgentAdminCommands.TryRun(args, output, error, input: input) ?? AdminCommands.TryRun(args, input, output, error, null) ?? Usage;
                if (code == Usage)
                {
                    error.WriteLine(Help);
                }

                return code;
        }
    }

    /// <summary>The informational version of this assembly.</summary>
    public static string ProductVersion() =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary><c>validate</c>: the single flow validator of ADR-005 on local files, with the same result as the
    /// validation at publication (CA-001.3). The Python SDK calls it with <c>--format json</c>.</summary>
    private static int Validate(string[] args, TextWriter output, TextWriter error)
    {
        string? catalogFolder = null;
        var json = false;
        var files = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--catalog" when i + 1 < args.Length:
                    catalogFolder = args[++i];
                    break;
                case "--format" when i + 1 < args.Length && args[i + 1] is "text" or "json":
                    json = args[++i] == "json";
                    break;
                case var option when option.StartsWith("--", StringComparison.Ordinal):
                    error.WriteLine(Help);
                    return Usage;
                default:
                    files.Add(args[i]);
                    break;
            }
        }

        if (files.Count == 0)
        {
            error.WriteLine(Help);
            return Usage;
        }

        IStepTypeCatalog catalog;
        try
        {
            catalog = new InMemoryStepTypeCatalog(catalogFolder is null
                ? []
                : Directory.GetFiles(catalogFolder, "*.json").Order(StringComparer.Ordinal).Select(f => StepTypeManifest.Parse(File.ReadAllText(f))).ToList());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            error.WriteLine($"cannot read the step-type catalog '{catalogFolder}': {e.Message}");
            return NoInput;
        }

        var validator = new FlowValidator(catalog);
        var results = new List<(string File, FlowValidationResult Result)>();
        foreach (var file in files)
        {
            byte[] content;
            try
            {
                content = File.ReadAllBytes(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                error.WriteLine($"cannot read '{file}': {e.Message}");
                return NoInput;
            }

            results.Add((file, validator.Validate(Path.GetFileName(file), content)));
        }

        if (json)
        {
            output.WriteLine(Json(results).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            foreach (var (file, result) in results)
            {
                foreach (var d in result.Diagnostics)
                {
                    output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{file}:{d.Line}:{d.Column}: {d.Code}: {DiagnosticMessages.Format(d, CultureInfo.CurrentUICulture)}{(d.Path.Length > 0 ? $" [{d.Path}]" : string.Empty)}"));
                }
            }
        }

        return results.All(r => r.Result.IsValid) ? Ok : Invalid;
    }

    /// <summary>The machine-readable result: per file, whether it is valid, its content hash and the diagnostics
    /// with code, position, path, arguments and message.</summary>
    public static JsonArray Json(IEnumerable<(string File, FlowValidationResult Result)> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        return [.. results.Select(r => (JsonNode?)new JsonObject
        {
            ["file"] = r.File,
            ["valid"] = r.Result.IsValid,
            ["content_hash"] = r.Result.ContentHash,
            ["diagnostics"] = new JsonArray([.. r.Result.Diagnostics.Select(d => (JsonNode?)new JsonObject
            {
                ["code"] = d.Code,
                ["line"] = d.Line,
                ["column"] = d.Column,
                ["path"] = d.Path,
                ["arguments"] = new JsonObject(d.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal)
                    .Select(a => KeyValuePair.Create(a.Key, (JsonNode?)JsonValue.Create(a.Value)))),
                ["message"] = DiagnosticMessages.Format(d, CultureInfo.CurrentUICulture),
            })]),
        })];
    }
}
