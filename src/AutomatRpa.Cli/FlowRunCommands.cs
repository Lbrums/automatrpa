using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

namespace AutomatRpa.Cli;

/// <summary>The flow and run commands of the CLI (RF-018 domain operations; RF-017; the CLI of M3): publish a
/// flow file, trigger a run, list and show flows and runs, all over the public API with the stored person token,
/// so with the permissions and the audit of the interface. Every trigger and publication carries an
/// <c>Idempotency-Key</c>, so a repeat after a lost answer creates nothing twice (CA-017.2). The API's text is
/// shown as text, never interpreted (T-09).</summary>
public static class FlowRunCommands
{
    /// <summary>The help lines.</summary>
    public const string Help = """
          automatrpa flow publish <file.flow.yaml> (--folder <folder id> [--environment <name>] | --flow <flow id>) [--message <text>]
          automatrpa flow list [--environment <name>] [--key <text>]
          automatrpa run trigger --flow <key> [--environment <name>] [--param <name>=<value>]... [--priority <p>]
          automatrpa run show <run id>
          automatrpa run list [--environment <name>] [--state <state>[,<state>]] [--limit <n>]
          (after 'automatrpa login'; --idempotency-key <key> repeats a publication or a trigger safely;
           --format json prints the API's answer, as openapi.yaml documents it)
        """;

    /// <summary>Runs <paramref name="args"/> when it is a flow or run command; null otherwise.</summary>
    public static int? TryRun(string[] args, TextWriter output, TextWriter error, string? profile = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args is not ["flow" or "run", "publish" or "list" or "trigger" or "show", ..])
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
        var shown = json ? new JsonWriter(output) : null;
        try
        {
            return (args[0], args[1], args[2..]) switch
            {
                ("flow", "publish", [var file, .. var rest]) when !file.StartsWith("--", StringComparison.Ordinal) =>
                    Publish(client, file, rest, output, error, shown).GetAwaiter().GetResult(),
                ("flow", "list", var rest) => ListFlows(client, rest, output, error, shown).GetAwaiter().GetResult(),
                ("run", "trigger", var rest) => Trigger(client, rest, output, error, shown).GetAwaiter().GetResult(),
                ("run", "show", [var id]) => ShowRun(client, id, output, error, shown).GetAwaiter().GetResult(),
                ("run", "list", var rest) => ListRuns(client, rest, output, error, shown).GetAwaiter().GetResult(),
                _ => Program.Usage,
            };
        }
        catch (HttpRequestException e)
        {
            error.WriteLine($"the core cannot be reached: {e.Message}");
            return AdminCommands.Unavailable;
        }
    }

    private static async Task<int> Publish(HttpClient client, string file, string[] args, TextWriter output, TextWriter error, JsonWriter? shown)
    {
        if (Options(args, ["--folder", "--environment", "--flow", "--message", "--idempotency-key"]) is not { } options
            || (options.ContainsKey("--folder") == options.ContainsKey("--flow"))
            || (options.ContainsKey("--flow") && options.ContainsKey("--environment"))
            || (options.TryGetValue("--folder", out var folderText) && !Guid.TryParse(folderText, out _))
            || (options.TryGetValue("--flow", out var flowText) && !Guid.TryParse(flowText, out _)))
        {
            return Program.Usage;
        }

        string content;
        try
        {
            content = (await File.ReadAllTextAsync(file).ConfigureAwait(false)).Replace("\r\n", "\n", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"cannot read '{file}': {e.Message}");
            return 66;
        }

        var body = new JsonObject { ["content"] = content };
        if (options.TryGetValue("--message", out var message))
        {
            body["message"] = message;
        }

        string path;
        if (options.TryGetValue("--folder", out var folder))
        {
            body["folderId"] = folder;
            if (options.TryGetValue("--environment", out var environment))
            {
                body["environment"] = environment;
            }

            path = "flows";
        }
        else
        {
            path = $"flows/{Uri.EscapeDataString(options["--flow"])}/versions";
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", options.GetValueOrDefault("--idempotency-key") ?? Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        if ((int)response.StatusCode == 422)
        {
            return await Diagnostics(response, error).ConfigureAwait(false);
        }

        if (!response.IsSuccessStatusCode)
        {
            return await DomainCommands.Refused(response, error).ConfigureAwait(false);
        }

        var answer = await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
        if (shown is not null)
        {
            return shown.Write(answer);
        }

        if (path == "flows")
        {
            output.WriteLine($"flow {answer!["key"]} created ({answer["id"]}) in {answer["environment"]}, version 1");
        }
        else
        {
            output.WriteLine((int)response.StatusCode == 201
                ? $"version {answer!["number"]} saved"
                : $"the content equals version {answer!["number"]}: nothing was created");
        }

        return Program.Ok;
    }

    private static async Task<int> ListFlows(HttpClient client, string[] args, TextWriter output, TextWriter error, JsonWriter? shown)
    {
        if (Options(args, ["--environment", "--key"]) is not { } options)
        {
            return Program.Usage;
        }

        var query = Query(("environment", options.GetValueOrDefault("--environment")), ("q", options.GetValueOrDefault("--key")));
        using var response = await client.GetAsync("flows" + query).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return await DomainCommands.Refused(response, error).ConfigureAwait(false);
        }

        var page = await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
        if (shown is not null)
        {
            return shown.Write(page);
        }

        foreach (var flow in page!["items"]!.AsArray())
        {
            var active = flow!["activeVersion"] is JsonObject version ? $"active v{version["number"]}" : "no active version";
            output.WriteLine($"{flow["key"]}\t{flow["environment"]}\t{active}\t{flow["id"]}");
        }

        return Program.Ok;
    }

    private static async Task<int> Trigger(HttpClient client, string[] args, TextWriter output, TextWriter error, JsonWriter? shown)
    {
        var parameters = new JsonObject();
        var rest = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--param" && i + 1 < args.Length && args[i + 1].IndexOf('=', StringComparison.Ordinal) is > 0 and var equals)
            {
                // Text values; the core converts and validates them against the declared types (CA-010.1).
                parameters[args[i + 1][..equals]] = args[i + 1][(equals + 1)..];
                i++;
            }
            else
            {
                rest.Add(args[i]);
            }
        }

        if (Options([.. rest], ["--flow", "--environment", "--priority", "--idempotency-key"]) is not { } options || !options.TryGetValue("--flow", out var key))
        {
            return Program.Usage;
        }

        var flow = new JsonObject { ["key"] = key };
        if (options.TryGetValue("--environment", out var environment))
        {
            flow["environment"] = environment;
        }

        var body = new JsonObject { ["flow"] = flow, ["parameters"] = parameters };
        if (options.TryGetValue("--priority", out var priority))
        {
            body["priority"] = priority;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "runs") { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", options.GetValueOrDefault("--idempotency-key") ?? Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return (int)response.StatusCode == 422
                ? await Diagnostics(response, error).ConfigureAwait(false)
                : await DomainCommands.Refused(response, error).ConfigureAwait(false);
        }

        var run = await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
        if (shown is not null)
        {
            return shown.Write(run);
        }

        output.WriteLine($"run {run!["id"]} {run["state"]} ({run["flow"]!["key"]} v{run["flowVersion"]!["number"]})"
            + ((int)response.StatusCode == 200 ? ", already triggered with this key" : string.Empty));
        return Program.Ok;
    }

    private static async Task<int> ShowRun(HttpClient client, string id, TextWriter output, TextWriter error, JsonWriter? shown)
    {
        if (!Guid.TryParse(id, out _))
        {
            return Program.Usage;
        }

        using var response = await client.GetAsync($"runs/{id}").ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return await DomainCommands.Refused(response, error).ConfigureAwait(false);
        }

        var run = await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
        if (shown is not null)
        {
            return shown.Write(run);
        }

        output.WriteLine($"run {run!["id"]}");
        output.WriteLine($"flow: {run["flow"]!["key"]} v{run["flowVersion"]!["number"]} in {run["environment"]}");
        output.WriteLine($"state: {run["state"]}");
        output.WriteLine($"requested: {run["requestedAt"]} by {run["triggeredBy"]} ({run["triggerKind"]})");
        if (run["queue"] is JsonObject queue)
        {
            output.WriteLine($"queue: position {queue["position"]}, {queue["reason"]}");
        }

        return Program.Ok;
    }

    private static async Task<int> ListRuns(HttpClient client, string[] args, TextWriter output, TextWriter error, JsonWriter? shown)
    {
        if (Options(args, ["--environment", "--state", "--limit"]) is not { } options
            || (options.TryGetValue("--limit", out var limit) && !int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            return Program.Usage;
        }

        var query = Query(("environment", options.GetValueOrDefault("--environment")), ("state", options.GetValueOrDefault("--state")),
            ("limit", options.GetValueOrDefault("--limit")));
        using var response = await client.GetAsync("runs" + query).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return await DomainCommands.Refused(response, error).ConfigureAwait(false);
        }

        var page = await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
        if (shown is not null)
        {
            return shown.Write(page);
        }

        foreach (var run in page!["items"]!.AsArray())
        {
            output.WriteLine($"{run!["id"]}\t{run["state"]}\t{run["flow"]!["key"]} v{run["flowVersion"]!["number"]}\t{run["requestedAt"]}");
        }

        return Program.Ok;
    }

    /// <summary>The validator's diagnostics of a 422, one per line (CA-001.3: the same as the publication's).</summary>
    private static async Task<int> Diagnostics(HttpResponseMessage response, TextWriter error)
    {
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
        error.WriteLine($"the core refused (422) {problem?["code"]}: {problem?["title"]}");
        if (problem?["errors"] is JsonArray errors)
        {
            foreach (var item in errors)
            {
                error.WriteLine($"  {item?["pointer"] ?? item?["line"]}: {item?["code"]} {item?["message"]}");
            }
        }

        if (problem?["diagnostics"] is JsonArray diagnostics)
        {
            foreach (var item in diagnostics)
            {
                error.WriteLine($"  {item?["line"]}:{item?["column"]}: {item?["code"]} {item?["message"]}");
            }
        }

        return AdminCommands.Failed;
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

    private static string Query(params (string Name, string? Value)[] parameters)
    {
        var text = new StringBuilder();
        foreach (var (name, value) in parameters)
        {
            if (value is not null)
            {
                text.Append(text.Length == 0 ? '?' : '&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
            }
        }

        return text.ToString();
    }

    /// <summary>CA-018.5: the API's answer printed as one line of JSON, the shape openapi.yaml documents.</summary>
    private sealed class JsonWriter(TextWriter output)
    {
        public int Write(JsonNode? answer)
        {
            output.WriteLine(answer?.ToJsonString() ?? "null");
            return Program.Ok;
        }
    }
}
