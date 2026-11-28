using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Steps;

/// <summary>Size limits of the files of an attempt, as the agent applies them before it uploads (Q-AG.1, RF-010).
/// The defaults are the core's (DEC-88: inline outputs up to 1 MiB; files up to 1 GiB each and per attempt).</summary>
public sealed record AttemptFileLimits
{
    /// <summary>Outputs above this size, as JSON text in UTF-8, go to files (CA-010.3).</summary>
    public long MaxOutputsBytes { get; init; } = 1024 * 1024;

    /// <summary>Largest single file.</summary>
    public long MaxFileBytes { get; init; } = 1L << 30;

    /// <summary>All the files of one attempt together.</summary>
    public long MaxAttemptBytes { get; init; } = 1L << 30;

    /// <summary>The defaults.</summary>
    public static AttemptFileLimits Default { get; } = new();
}

/// <summary>The files a successful step leaves for the core (RF-010, CA-010.3, DEC-89), copied out of the attempt
/// directory before it is removed (CA-012.4), into a folder the agent keeps with the result until the core
/// answers (ADR-007 rule 7):
/// <list type="bullet">
/// <item>every file a table or artifact output names, and every file the step kept (<c>ctx.keep</c>). Each path is
/// checked again here: the path rule of values/v1, inside the attempt directory, no link or junction on the way
/// (the step wrote the directory and is untrusted, T-09), a regular file within the limits;</item>
/// <item>a table is JSON lines the step wrote, so each line is masked like the outputs (CA-011.4); other files are
/// copied as they are;</item>
/// <item>when the outputs, as JSON, go over the inline limit, the largest values move to JSON files and become
/// artifact values, without the author doing anything (Q-AG.1, CA-010.3). Tables are always files.</item>
/// </list>
/// A staged file is named by the hash of its path, so the outbox finds it from the result alone.</summary>
internal static class AttemptFileCollector
{
    /// <summary>The name of the staged copy of <paramref name="relativePath"/>.</summary>
    public static string StagedName(string relativePath) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(relativePath)))[..32];

    /// <summary>Collects the files of <paramref name="outcome"/> into <paramref name="staging"/>; returns the outcome
    /// with its files, or a permanent failure that says which path is wrong, never a value.</summary>
    public static StepOutcome Collect(
        StepOutcome outcome, string workDir, string staging, IReadOnlyDictionary<string, string>? outputTypes, Func<string, string> mask, AttemptFileLimits limits)
    {
        if (outcome.Outcome != Outcome.Succeeded)
        {
            return Evidence(outcome, workDir, staging, limits);
        }

        JsonObject outputs;
        JsonArray kept;
        try
        {
            outputs = JsonNode.Parse(outcome.OutputsJson) as JsonObject ?? [];
            kept = string.IsNullOrEmpty(outcome.ArtifactsJson) ? [] : JsonNode.Parse(outcome.ArtifactsJson) as JsonArray ?? [];
        }
        catch (JsonException)
        {
            return Failed("the result of the step is not valid JSON");
        }

        var references = new List<(string Path, bool Table)>();
        var fileOutputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in outputs)
        {
            var type = outputTypes?.GetValueOrDefault(name);
            var kind = type ?? Guess(value);
            switch (kind)
            {
                case "table" or "artifact":
                    references.Add((PathOf(value), kind == "table"));
                    fileOutputs.Add(name);
                    break;
                case "list<table>" or "list<artifact>" when value is JsonArray items:
                    references.AddRange(items.Select(i => (PathOf(i), kind == "list<table>")));
                    fileOutputs.Add(name);
                    break;
                default:
                    break;
            }
        }

        references.AddRange(kept.Select(k => (PathOf(k), false)));
        if (references.Count == 0 && Encoding.UTF8.GetByteCount(outcome.OutputsJson) <= limits.MaxOutputsBytes)
        {
            return outcome;
        }

        Directory.CreateDirectory(staging);
        var root = Path.GetFullPath(workDir);
        var files = new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        long total = 0;
        foreach (var (path, table) in references)
        {
            if (files.ContainsKey(path))
            {
                continue;
            }

            if (Source(root, path) is not { } source)
            {
                return Failed(AttemptFilePaths.IsValid(path)
                    ? $"the file '{path}' named by the result is not a regular file inside the attempt directory"
                    : "a file named by the result has a path outside the attempt directory rule");
            }

            var size = new FileInfo(source).Length;
            if (size > limits.MaxFileBytes || total + size > limits.MaxAttemptBytes)
            {
                return Failed($"the file '{path}' goes over the size limits of the files of an attempt");
            }

            var entry = table ? CopyMasked(source, Target(staging, path), path, mask) : Copy(source, Target(staging, path), path);
            if (entry.SizeBytes > limits.MaxFileBytes || total + entry.SizeBytes > limits.MaxAttemptBytes)
            {
                return Failed($"the file '{path}' goes over the size limits of the files of an attempt");
            }

            total += entry.SizeBytes;
            files[path] = entry;
        }

        // Q-AG.1, CA-010.3: the largest inline values move to files until the outputs fit.
        var spilled = new List<string>();
        while (Encoding.UTF8.GetByteCount(outputs.ToJsonString()) > limits.MaxOutputsBytes)
        {
            var largest = outputs.Where(o => !fileOutputs.Contains(o.Key) && !spilled.Contains(o.Key))
                .Select(o => (o.Key, Json: o.Value?.ToJsonString() ?? "null")).OrderByDescending(o => o.Json.Length).FirstOrDefault();
            if (largest.Key is null)
            {
                return Failed("the outputs of the step go over the inline limit even without their largest values");
            }

            var path = "automatrpa-output-" + largest.Key + ".json";
            for (var n = 2; files.ContainsKey(path) || references.Any(r => r.Path == path); n++)
            {
                path = $"automatrpa-output-{largest.Key}-{n}.json";
            }

            var bytes = Encoding.UTF8.GetBytes(largest.Json);
            if (bytes.Length > limits.MaxFileBytes || total + bytes.Length > limits.MaxAttemptBytes)
            {
                return Failed($"the output '{largest.Key}' goes over the size limits of the files of an attempt");
            }

            File.WriteAllBytes(Target(staging, path), bytes);
            files[path] = new FileEntry { Path = path, SizeBytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
            total += bytes.Length;
            outputs[largest.Key] = new JsonObject { ["path"] = path, ["name"] = largest.Key, ["media_type"] = "application/json" };
            spilled.Add(largest.Key);
        }

        return outcome with
        {
            OutputsJson = outputs.ToJsonString(),
            Files = [.. files.Values],
            FilesDirectory = staging,
            SpilledOutputs = spilled,
        };
    }

    /// <summary>The files a failed step kept as evidence (RF-013, CA-013.3, DEC-131), such as the page's screenshot,
    /// checked like any file of a result. A file that breaks a rule is left out with the others kept: evidence
    /// never changes how the attempt failed.</summary>
    private static StepOutcome Evidence(StepOutcome outcome, string workDir, string staging, AttemptFileLimits limits)
    {
        if (outcome.FailureCategory is not (FailureCategory.Transient or FailureCategory.Permanent) || string.IsNullOrEmpty(outcome.ArtifactsJson))
        {
            return outcome with { ArtifactsJson = string.Empty };
        }

        JsonArray kept;
        try
        {
            kept = JsonNode.Parse(outcome.ArtifactsJson) as JsonArray ?? [];
        }
        catch (JsonException)
        {
            return outcome with { ArtifactsJson = string.Empty };
        }

        var root = Path.GetFullPath(workDir);
        var files = new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        var values = new JsonArray();
        long total = 0;
        foreach (var item in kept)
        {
            var path = PathOf(item);
            if (files.ContainsKey(path) || Source(root, path) is not { } source)
            {
                continue;
            }

            var size = new FileInfo(source).Length;
            if (size > limits.MaxFileBytes || total + size > limits.MaxAttemptBytes)
            {
                continue;
            }

            Directory.CreateDirectory(staging);
            var entry = Copy(source, Target(staging, path), path);
            if (entry.SizeBytes > limits.MaxFileBytes || total + entry.SizeBytes > limits.MaxAttemptBytes)
            {
                File.Delete(Target(staging, path));
                continue;
            }

            total += entry.SizeBytes;
            files[path] = entry;
            values.Add(item!.DeepClone());
        }

        return files.Count == 0
            ? outcome with { ArtifactsJson = string.Empty }
            : outcome with { ArtifactsJson = values.ToJsonString(), Files = [.. files.Values], FilesDirectory = staging };
    }

    /// <summary>Without the manifest (tests, and steps run outside the cache), a value shaped like a table or an
    /// artifact value is taken as one.</summary>
    private static string? Guess(JsonNode? value) =>
        value is JsonObject o && o["path"] is JsonValue p && p.GetValueKind() == JsonValueKind.String
        && o.All(m => m.Key is "path" or "name" or "media_type" or "row_count")
            ? o.ContainsKey("row_count") ? "table" : "artifact"
            : null;

    private static string PathOf(JsonNode? value) =>
        value is JsonObject o && o["path"] is JsonValue p && p.GetValueKind() == JsonValueKind.String ? (string)p! : string.Empty;

    private static string Target(string staging, string path) => Path.Combine(staging, StagedName(path));

    /// <summary>The absolute path of <paramref name="path"/> in the attempt directory, or null when it breaks the
    /// path rule, leaves the directory, crosses a link or a junction, or is not a regular file.</summary>
    private static string? Source(string root, string path)
    {
        if (!AttemptFilePaths.IsValid(path))
        {
            return null;
        }

        var current = root;
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            FileSystemInfo info = i == segments.Length - 1 ? new FileInfo(current) : new DirectoryInfo(current);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null)
            {
                return null;
            }
        }

        var full = Path.GetFullPath(current);
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !File.GetAttributes(full).HasFlag(FileAttributes.Directory) ? full : null;
    }

    private static FileEntry Copy(string source, string target, string path)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size = 0;
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
                size += read;
            }

            output.Flush(flushToDisk: true);
        }

        return new FileEntry { Path = path, SizeBytes = size, Sha256 = Convert.ToHexStringLower(hash.GetHashAndReset()) };
    }

    /// <summary>A table's lines are text the step wrote: each is masked (CA-011.4) and ends with a line feed.</summary>
    private static FileEntry CopyMasked(string source, string target, string path, Func<string, string> mask)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size = 0;
        var utf8 = new UTF8Encoding(false);
        using (var input = new StreamReader(source, utf8))
        using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            while (input.ReadLine() is { } line)
            {
                var bytes = utf8.GetBytes(mask(line) + "\n");
                hash.AppendData(bytes);
                output.Write(bytes);
                size += bytes.Length;
            }

            output.Flush(flushToDisk: true);
        }

        return new FileEntry { Path = path, SizeBytes = size, Sha256 = Convert.ToHexStringLower(hash.GetHashAndReset()) };
    }

    private static StepOutcome Failed(string message) => new(Outcome.Failed, FailureCategory.Permanent, Message: message);
}
