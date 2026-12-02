using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Catalog;
using AutomatRpa.Protocol.Admin.V1;
using Google.Protobuf;
using Grpc.Core;

namespace AutomatRpa.Cli;

/// <summary>The commands of the homologated catalog (RF-024, DEC-23): local administration commands over the
/// channel of ADR-013, the only way to change the catalog (CA-024.1). Packages come from local files, for servers
/// without internet (CA-024.5), or from a package repository the administrator names (a PEP 691 simple index,
/// public or an internal mirror), whose announced hashes the core checks (CA-024.4).</summary>
public static class CatalogCommands
{
    /// <summary>The help lines of these commands.</summary>
    public const string Help = """
          automatrpa catalog list [--format text|json]
          automatrpa catalog add <file.whl>...
          automatrpa catalog add --index <https address of a simple index> <name>==<version>...
            (one operation: a library and every dependency it needs, CA-024.7)
          automatrpa catalog add-interpreter --version <x.y.z> --license <spdx> <archive.zip>
          automatrpa catalog add-browser --name <name> --version <version> --license <spdx> <archive.zip>
          automatrpa catalog remove library|python|browser <name> <version>
          automatrpa catalog vulnerabilities import <advisory.json | osv-export.zip>...
        """;

    /// <summary>Size of the chunks of an upload.</summary>
    public const int ChunkBytes = 1024 * 1024;

    /// <summary>Advisories sent per batch of an import.</summary>
    public const int AdvisoriesPerBatch = 200;

    /// <summary>The command of <paramref name="args"/> when it is one of these, ready to run on the channel.</summary>
    /// <returns>Null when <paramref name="args"/> is not a catalog command; a command that returns
    /// <see cref="Program.Usage"/> when its options are wrong.</returns>
    public static Func<LocalAdmin.LocalAdminClient, Task<int>>? TryParse(string[] args, TextWriter output, TextWriter error, HttpMessageHandler? http = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        static Func<LocalAdmin.LocalAdminClient, Task<int>> Usage() => _ => Task.FromResult(Program.Usage);
        switch (args)
        {
            case ["catalog", "list"]:
                return client => List(client, json: false, output);
            case ["catalog", "list", "--format", "text" or "json"]:
                return client => List(client, args[3] == "json", output);
            case ["catalog", "add", "--index", var index, .. var wanted] when wanted.Length > 0:
                return client => AddFromIndex(client, index, wanted, http, output, error);
            case ["catalog", "add", .. var files] when files.Length > 0 && files.All(f => !f.StartsWith("--", StringComparison.Ordinal)):
                return client => Add(client, [.. files.Select(f => (Header("library", f, null, null, null), f))], output, error);
            case ["catalog", "add-interpreter", .. var rest]:
                return Options(rest, ["--version", "--license"]) is { } interpreter
                    ? client => Add(client, [(Header("python", interpreter.File, "python", interpreter.Values["--version"], interpreter.Values["--license"]), interpreter.File)], output, error)
                    : Usage();
            case ["catalog", "add-browser", .. var rest]:
                return Options(rest, ["--name", "--version", "--license"]) is { } browser
                    ? client => Add(client, [(Header("browser", browser.File, browser.Values["--name"], browser.Values["--version"], browser.Values["--license"]), browser.File)], output, error)
                    : Usage();
            case ["catalog", "remove", "library" or "python" or "browser", var name, var version]:
                return client => Remove(client, args[2], name, version, output);
            case ["catalog", "vulnerabilities", "import", .. var files] when files.Length > 0:
                return client => ImportVulnerabilities(client, files, output, error);
            case ["catalog", ..]:
                return Usage();
            default:
                return null;
        }
    }

    private static (Dictionary<string, string> Values, string File)? Options(string[] rest, string[] required)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string? file = null;
        for (var i = 0; i < rest.Length; i++)
        {
            if (required.Contains(rest[i], StringComparer.Ordinal) && i + 1 < rest.Length && values.TryAdd(rest[i], rest[i + 1]))
            {
                i++;
            }
            else if (file is null && !rest[i].StartsWith("--", StringComparison.Ordinal))
            {
                file = rest[i];
            }
            else
            {
                return null;
            }
        }

        return file is not null && required.All(values.ContainsKey) ? (values, file) : null;
    }

    private static CatalogPackageHeader Header(string kind, string file, string? name, string? version, string? license) => new()
    {
        Kind = kind,
        FileName = Path.GetFileName(file),
        SourceKind = "local_package",
        Source = Path.GetFileName(file),
        Name = name ?? string.Empty,
        Version = version ?? string.Empty,
        License = license ?? string.Empty,
    };

    private static async Task<int> List(LocalAdmin.LocalAdminClient client, bool json, TextWriter output)
    {
        var catalog = await client.ListCatalogAsync(new ListCatalogRequest(), new CallOptions(deadline: DateTime.UtcNow.AddSeconds(30))).ConfigureAwait(false);
        if (json)
        {
            output.WriteLine(Google.Protobuf.JsonFormatter.Default.Format(catalog));
            return Program.Ok;
        }

        Print(catalog, output);
        return Program.Ok;
    }

    private static void Print(CatalogEntries catalog, TextWriter output)
    {
        foreach (var entry in catalog.Entries)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{entry.Kind} {entry.Name} {entry.Version} sha256:{entry.Sha256} {entry.License} from {entry.SourceKind} {entry.Source}, by {entry.ApprovedBy} at {DateTimeOffset.FromUnixTimeMilliseconds(entry.ApprovedAtUnixMs):yyyy-MM-ddTHH:mm:ssZ}"));
            foreach (var vulnerability in entry.Vulnerabilities)
            {
                // Advisory text comes from the configurable base: printed as plain text on one line.
                output.WriteLine($"  WARNING vulnerability {vulnerability.AdvisoryId} ({vulnerability.Severity}): {OneLine(vulnerability.Summary)} [{vulnerability.Source}]");
            }
        }
    }

    private static string OneLine(string text) => new([.. text.Select(c => char.IsControl(c) ? ' ' : c)]);

    private static async Task<int> Add(LocalAdmin.LocalAdminClient client, IReadOnlyList<(CatalogPackageHeader Header, string File)> packages, TextWriter output, TextWriter error)
    {
        foreach (var (_, file) in packages)
        {
            if (!File.Exists(file))
            {
                error.WriteLine($"cannot read '{file}'");
                return Program.NoInput;
            }
        }

        // No deadline: a browser build is large; the core keeps the operation atomic.
        using var call = client.ApproveCatalogPackages();
        var buffer = new byte[ChunkBytes];
        foreach (var (header, file) in packages)
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            header.Size = (ulong)stream.Length;
            await call.RequestStream.WriteAsync(new CatalogUpload { Package = header }).ConfigureAwait(false);
            int read;
            while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                await call.RequestStream.WriteAsync(new CatalogUpload { Chunk = ByteString.CopyFrom(buffer, 0, read) }).ConfigureAwait(false);
            }
        }

        await call.RequestStream.CompleteAsync().ConfigureAwait(false);
        var entries = await call.ResponseAsync.ConfigureAwait(false);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{entries.Entries.Count} catalog entr{(entries.Entries.Count == 1 ? "y" : "ies")} in force:"));
        Print(entries, output);
        return Program.Ok;
    }

    /// <summary>Downloads the wheels of <c>name==version</c> from a PEP 691 simple index, with the hashes the index
    /// announces, then homologates them in one operation. Only HTTPS, except to the loopback address.</summary>
    private static async Task<int> AddFromIndex(LocalAdmin.LocalAdminClient client, string index, string[] wanted, HttpMessageHandler? http, TextWriter output, TextWriter error)
    {
        if (!Uri.TryCreate(index.EndsWith('/') ? index : index + "/", UriKind.Absolute, out var root)
            || !(root.Scheme == Uri.UriSchemeHttps || (root.Scheme == Uri.UriSchemeHttp && root.IsLoopback)))
        {
            error.WriteLine($"'{index}' is not an https address of a package index");
            return Program.Usage;
        }

        var folder = Directory.CreateTempSubdirectory("automatrpa-catalog-").FullName;
        try
        {
            using var web = http is null ? new HttpClient() : new HttpClient(http, disposeHandler: false);
            web.Timeout = TimeSpan.FromMinutes(10);
            var packages = new List<(CatalogPackageHeader, string)>();
            // The wheel each agent interpreter can import: the cataloged CPython versions, or 3.12 while there is none
            // (DEC-128); the core refuses any other (finding V-7).
            var listed = await client.ListCatalogAsync(new ListCatalogRequest(), new CallOptions(deadline: DateTime.UtcNow.AddSeconds(30))).ConfigureAwait(false);
            var pythons = listed.Entries.Where(e => e.Kind == "python").Select(e => e.Version).Distinct(StringComparer.Ordinal).ToList();
            if (pythons.Count == 0)
            {
                pythons.Add("3.12");
            }

            foreach (var item in wanted)
            {
                var parts = item.Split("==", 2);
                if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                {
                    error.WriteLine($"'{item}' is not <name>==<version>");
                    return Program.Usage;
                }

                var (file, url, sha) = await FindWheel(web, root, parts[0], parts[1], pythons).ConfigureAwait(false) ?? (null!, null!, null!);
                if (file is null)
                {
                    error.WriteLine($"the index has no wheel of {parts[0]} {parts[1]} for CPython {string.Join(", ", pythons)} on Windows x64, or pure, with a sha256 hash");
                    return AdminCommands.Failed;
                }

                var path = Path.Combine(folder, file);
                using (var response = await web.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    await using var to = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await response.Content.CopyToAsync(to).ConfigureAwait(false);
                }

                var header = Header("library", path, parts[0], parts[1], null);
                header.SourceKind = "repository";
                header.Source = root.GetLeftPart(UriPartial.Path);
                header.ExpectedSha256 = sha;
                packages.Add((header, path));
            }

            return await Add(client, packages, output, error).ConfigureAwait(false);
        }
        catch (HttpRequestException unreachable)
        {
            error.WriteLine($"the package index '{root}' cannot be read: {unreachable.Message}");
            return AdminCommands.Failed;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<(string File, Uri Url, string Sha256)?> FindWheel(HttpClient web, Uri root, string name, string version, IReadOnlyList<string> pythons)
    {
        var project = new Uri(root, System.Text.RegularExpressions.Regex.Replace(name, "[-_.]+", "-").ToLowerInvariant() + "/");
        using var request = new HttpRequestMessage(HttpMethod.Get, project);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.pypi.simple.v1+json"));
        using var response = await web.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        JsonObject page;
        try
        {
            page = JsonNode.Parse(text) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return null;
        }

        var normalized = name.Replace('-', '_').Replace('.', '_');
        var candidates = new List<(string File, Uri Url, string Sha256, int Rank)>();
        foreach (var file in (page["files"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var filename = (string?)file["filename"];
            var url = (string?)file["url"];
            var sha = (string?)(file["hashes"] as JsonObject)?["sha256"];
            if (filename is null || url is null || sha is null || !filename.EndsWith(".whl", StringComparison.OrdinalIgnoreCase)
                || filename.Contains('/', StringComparison.Ordinal) || filename.Contains('\\', StringComparison.Ordinal) || (file["yanked"] is JsonValue y && y.GetValueKind() != JsonValueKind.False))
            {
                continue;
            }

            var tags = Path.GetFileNameWithoutExtension(filename).Split('-');
            if (tags.Length < 5 || !string.Equals(tags[0], normalized, StringComparison.OrdinalIgnoreCase) || tags[1] != version)
            {
                continue;
            }

            if (pythons.All(p => WheelTags.Fits(filename, p)))
            {
                candidates.Add((filename, new Uri(project, url), sha.ToLowerInvariant(), WheelTags.Preference(filename)));
            }
        }

        var best = candidates.OrderByDescending(c => c.Rank).ThenBy(c => c.File, StringComparer.Ordinal).FirstOrDefault();
        return best.File is null ? null : (best.File, best.Url, best.Sha256);
    }

    private static async Task<int> Remove(LocalAdmin.LocalAdminClient client, string kind, string name, string version, TextWriter output)
    {
        await client.RemoveCatalogEntryAsync(new RemoveCatalogEntryRequest { Kind = kind, Name = name, Version = version }, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(30))).ConfigureAwait(false);
        output.WriteLine($"{kind} {name} {version} removed from the catalog");
        return Program.Ok;
    }

    private static async Task<int> ImportVulnerabilities(LocalAdmin.LocalAdminClient client, string[] files, TextWriter output, TextWriter error)
    {
        var advisories = new List<string>();
        foreach (var file in files)
        {
            try
            {
                if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    using var archive = ZipFile.OpenRead(file);
                    foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && e.Length <= 4 * 1024 * 1024))
                    {
                        using var reader = new StreamReader(entry.Open());
                        advisories.Add(await reader.ReadToEndAsync().ConfigureAwait(false));
                    }
                }
                else
                {
                    advisories.Add(await File.ReadAllTextAsync(file).ConfigureAwait(false));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                error.WriteLine($"cannot read '{file}': {e.Message}");
                return Program.NoInput;
            }
        }

        using var call = client.ImportCatalogVulnerabilities();
        var source = string.Join(", ", files.Select(Path.GetFileName));
        foreach (var batch in advisories.Chunk(AdvisoriesPerBatch))
        {
            var message = new VulnerabilityBatch { Source = source.Length > 200 ? source[..200] : source };
            message.Advisories.AddRange(batch);
            await call.RequestStream.WriteAsync(message).ConfigureAwait(false);
        }

        await call.RequestStream.CompleteAsync().ConfigureAwait(false);
        var result = await call.ResponseAsync.ConfigureAwait(false);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{result.Advisories} advisories read, {result.Matches} new matches in the catalog"));
        return Program.Ok;
    }
}
