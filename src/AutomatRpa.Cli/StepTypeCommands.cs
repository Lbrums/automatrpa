using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.StepTypes;

namespace AutomatRpa.Cli;

/// <summary>The step type commands of the CLI (RF-004, RF-005, RF-018 domain operations): publish the folder of a
/// step type version and list the step types, over the public API with the stored person token, so with the
/// permissions and the audit of the interface. The core publishes only in a development environment (CA-005.4)
/// and only with dependencies from the catalog (CA-024.2); the CLI shows its refusal as text (T-09). The Python
/// SDK calls these commands, so it has one path to the core and never reads a secret from it (CA-005.3).</summary>
public static class StepTypeCommands
{
    /// <summary>The help lines.</summary>
    public const string Help = """
          automatrpa step-type publish <folder> [--environment <name>]
            (the folder holds manifest.json and the files of the version; a new name creates the step type,
             a known one adds the version)
          automatrpa step-type list [--environment <name>]
          automatrpa catalog export [--out <file>]
            (the catalog as the API exports it, for the SDK's local dependency check)
          (after 'automatrpa login'; --format json prints the API's answer)
        """;

    /// <summary>The largest folder the command sends: the API's limit.</summary>
    public const long MaxPackageBytes = 128L * 1024 * 1024;

    /// <summary>Runs <paramref name="args"/> when it is one of these commands; null otherwise.</summary>
    public static int? TryRun(string[] args, TextWriter output, TextWriter error, string? profile = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args is not (["step-type", "publish" or "list", ..] or ["catalog", "export", ..]))
        {
            return null;
        }

        var json = false;
        if (Array.IndexOf(args, "--format") is var at and >= 2 && at + 1 < args.Length && args[at + 1] is "json" or "text")
        {
            json = args[at + 1] == "json";
            args = [.. args[..at], .. args[(at + 2)..]];
        }

        if (DomainCommands.Load(profile) is not { } login)
        {
            error.WriteLine("not logged in: run 'automatrpa login'");
            return AdminCommands.NoPermission;
        }

        using var client = DomainCommands.Client(login.Server, login.Pin, login.Token);
        try
        {
            return (args[0], args[1], args[2..]) switch
            {
                ("step-type", "publish", [var folder, .. var rest]) when !folder.StartsWith("--", StringComparison.Ordinal) =>
                    Publish(client, folder, rest, output, error, json).GetAwaiter().GetResult(),
                ("step-type", "list", var rest) => List(client, rest, output, error, json).GetAwaiter().GetResult(),
                ("catalog", "export", var rest) => Export(client, rest, output, error).GetAwaiter().GetResult(),
                _ => Program.Usage,
            };
        }
        catch (HttpRequestException e)
        {
            error.WriteLine($"the core cannot be reached: {e.Message}");
            return AdminCommands.Unavailable;
        }
    }

    /// <summary>The ZIP of a step type folder: its files with forward slashes, the paths the core checks again.
    /// </summary>
    /// <exception cref="ArgumentException">A path the platform refuses, or the folder is too large.</exception>
    public static byte[] Package(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var root = Path.GetFullPath(folder);
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.Split('/').Any(s => s is "__pycache__" or ".git") || relative.EndsWith(".pyc", StringComparison.Ordinal))
                {
                    continue;
                }

                if (StepTypeContent.PathProblem(relative) is { } problem)
                {
                    throw new ArgumentException($"'{relative}': {problem}");
                }

                total += new FileInfo(file).Length;
                if (total > MaxPackageBytes)
                {
                    throw new ArgumentException($"the folder is larger than {MaxPackageBytes} bytes");
                }

                archive.CreateEntryFromFile(file, relative, CompressionLevel.Optimal);
            }
        }

        return memory.ToArray();
    }

    private static async Task<int> Publish(HttpClient client, string folder, string[] args, TextWriter output, TextWriter error, bool json)
    {
        if (Options(args, ["--environment"]) is not { } options)
        {
            return Program.Usage;
        }

        string? name;
        byte[] package;
        try
        {
            name = (JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "manifest.json")).ConfigureAwait(false)) as JsonObject)?["name"]?.GetValue<string>();
            package = Package(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            error.WriteLine($"cannot read the step type in '{folder}': {e.Message}");
            return Program.NoInput;
        }
        catch (ArgumentException e)
        {
            error.WriteLine($"cannot publish '{folder}': {e.Message}");
            return Program.Invalid;
        }

        var environment = options.GetValueOrDefault("--environment");
        var query = environment is null ? string.Empty : "?environment=" + Uri.EscapeDataString(environment);
        string path = "step-types" + query;
        using (var listed = await client.GetAsync("step-types" + query).ConfigureAwait(false))
        {
            if (listed.IsSuccessStatusCode
                && (await listed.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false))?["items"] is JsonArray items
                && items.OfType<JsonObject>().FirstOrDefault(t => (string?)t["name"] == name) is { } known)
            {
                path = $"step-types/{Uri.EscapeDataString((string)known["id"]!)}/versions";
            }
        }

        using var content = new ByteArrayContent(package);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var response = await client.PostAsync(path, content).ConfigureAwait(false);
        var answer = await Answer(response).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            error.WriteLine($"the core refused ({(int)response.StatusCode}) {answer?["code"]}: {answer?["title"]}");
            foreach (var item in answer?["errors"] as JsonArray ?? [])
            {
                error.WriteLine($"  {item?["path"]}: {item?["message"]}");
            }

            return (int)response.StatusCode is 401 or 403 ? AdminCommands.NoPermission : AdminCommands.Failed;
        }

        if (json)
        {
            output.WriteLine(answer?.ToJsonString());
        }
        else
        {
            output.WriteLine($"step type {answer?["name"]} {answer?["version"]} published ({answer?["id"]}), {answer?["contentHash"]}");
        }

        return Program.Ok;
    }

    private static async Task<int> List(HttpClient client, string[] args, TextWriter output, TextWriter error, bool json)
    {
        if (Options(args, ["--environment"]) is not { } options)
        {
            return Program.Usage;
        }

        var environment = options.GetValueOrDefault("--environment");
        using var response = await client.GetAsync("step-types" + (environment is null ? string.Empty : "?environment=" + Uri.EscapeDataString(environment))).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return await DomainCommands.Refused(response, error).ConfigureAwait(false);
        }

        var page = await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
        if (json)
        {
            output.WriteLine(page?.ToJsonString());
            return Program.Ok;
        }

        foreach (var type in page?["items"] as JsonArray ?? [])
        {
            var versions = string.Join(", ", (type?["versions"] as JsonArray ?? []).Select(v => (string?)v?["version"]));
            output.WriteLine($"{type?["name"]}\t{type?["origin"]}\t{versions}\t{type?["id"]}");
        }

        return Program.Ok;
    }

    private static async Task<int> Export(HttpClient client, string[] args, TextWriter output, TextWriter error)
    {
        if (Options(args, ["--out"]) is not { } options)
        {
            return Program.Usage;
        }

        using var response = await client.GetAsync("catalog/export").ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return await DomainCommands.Refused(response, error).ConfigureAwait(false);
        }

        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (options.TryGetValue("--out", out var file))
        {
            await File.WriteAllTextAsync(file, text).ConfigureAwait(false);
            output.WriteLine($"catalog exported to {file}");
        }
        else
        {
            output.Write(text);
        }

        return Program.Ok;
    }

    private static async Task<JsonObject?> Answer(HttpResponseMessage response)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<string, string>? Options(string[] args, string[] known)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || !known.Contains(args[i]) || !options.TryAdd(args[i], args[i + 1]))
            {
                return null;
            }
        }

        return options;
    }
}
