using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Types;

namespace AutomatRpa.Core.Orchestration.Attempts;

/// <summary>The files of a successful result reach the run (RF-010, CA-010.3, CA-004.6, DEC-39): every file the
/// table and artifact outputs, the outputs delivered as artifacts and the kept artifacts name must have been
/// uploaded with the size and SHA-256 the result announces; each table is loaded into <c>run.db</c> as a generated
/// table, its rows checked against the manifest's columns; each artifact is registered and its file moved to
/// <c>artifacts/&lt;id&gt;</c>. All of it goes to the run store before the states commit (Data model D3). A result
/// recorded again after a crash finds what it already wrote: tables by output, artifacts by their derived id.</summary>
internal static class AttemptFileIntake
{
    /// <summary>The longest table line read, in bytes of UTF-8 text: 256 columns of long text.</summary>
    private const int MaxLineChars = 16 * 1024 * 1024;

    /// <summary>Whether the result has anything for the intake: without files, outputs go the M1 way.</summary>
    public static bool Concerns(AttemptResult result, StepTypeManifest manifest) =>
        result.Files is { Count: > 0 } || result.SpilledOutputs is { Count: > 0 } || !string.IsNullOrEmpty(result.ArtifactsJson)
        || manifest.Outputs.Values.Any(t => t.Kind is "table" or "artifact" || t.Item?.Kind is "table" or "artifact");

    /// <summary>Checks and stores the files and the outputs. Returns the verdict: the outputs stored, or why the
    /// attempt fails. Values are never in a failure: the output, the row and the column say where.</summary>
    public static OutputVerdict Store(string runDirectory, string stepRunId, AttemptResult result, StepTypeManifest manifest, OutputVerdict matched, DateTimeOffset now)
    {
        var attemptId = result.Attempt.AttemptId;
        var files = (result.Files ?? []).GroupBy(f => f.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var spilled = new HashSet<string>(result.SpilledOutputs ?? [], StringComparer.Ordinal);
        var outputs = new List<StepOutputValue>();
        var tables = new List<OutputTable>();
        var artifacts = new List<(StoredArtifact Artifact, string Source)>();
        try
        {
            foreach (var output in matched.Outputs)
            {
                var type = manifest.Outputs[output.Name];
                var value = JsonNode.Parse(output.ValueJson);
                if (spilled.Contains(output.Name))
                {
                    // CA-010.3: the value went over the inline limit; its file holds it, checked as its declared type.
                    var file = Artifact(runDirectory, stepRunId, attemptId, files, value, output.Name, "file", "application/json", artifacts);
                    if (file is null || !FitsFile(file.Value.Source, type))
                    {
                        return Mismatch(output.Name, file is null ? "missing_file" : "wrong_type", type.ToString());
                    }

                    outputs.Add(new StepOutputValue(output.Name, "artifact", file.Value.Value.ToJsonString()) { ArtifactId = file.Value.Id });
                }
                else if (type.Kind == "table")
                {
                    var path = (string)value!["path"]!;
                    var source = Located(runDirectory, attemptId, files, path, artifactId: null);
                    // A result recorded again after a crash: the table is loaded and its staged file is gone.
                    var loaded = source is null && files.ContainsKey(path) && Loaded(runDirectory, stepRunId).Contains(output.Name);
                    if (source is null && !loaded)
                    {
                        return Missing(path);
                    }

                    if (!manifest.OutputColumns.TryGetValue(output.Name, out var columns) || columns.Count == 0)
                    {
                        return new OutputVerdict("internal", "manifest_unavailable", [], []);
                    }

                    var announced = value["row_count"] is JsonValue c && c.TryGetValue<long>(out var n) ? n : (long?)null;
                    tables.Add(new OutputTable(output.Name, path, [.. columns.Select(k => new TableColumn(k.Name, k.Type.Kind))],
                        loaded ? [] : Rows(source!, output.Name, columns, announced)));
                    outputs.Add(output);
                }
                else if (type.Kind == "artifact")
                {
                    var file = Artifact(runDirectory, stepRunId, attemptId, files, value, output.Name, "file", "application/octet-stream", artifacts);
                    if (file is null)
                    {
                        return Missing((string?)value?["path"] ?? string.Empty);
                    }

                    outputs.Add(new StepOutputValue(output.Name, output.Type, file.Value.Value.ToJsonString()) { ArtifactId = file.Value.Id });
                }
                else if (type is { IsList: true, Item.Kind: "artifact" })
                {
                    var items = new JsonArray();
                    foreach (var item in value!.AsArray())
                    {
                        var file = Artifact(runDirectory, stepRunId, attemptId, files, item, output.Name, "file", "application/octet-stream", artifacts);
                        if (file is null)
                        {
                            return Missing((string?)item?["path"] ?? string.Empty);
                        }

                        items.Add(file.Value.Value);
                    }

                    outputs.Add(new StepOutputValue(output.Name, output.Type, items.ToJsonString()));
                }
                else
                {
                    outputs.Add(output);
                }
            }

            foreach (var kept in KeptArtifacts(result.ArtifactsJson))
            {
                if (Artifact(runDirectory, stepRunId, attemptId, files, kept, null, KeptKind(kept), "application/octet-stream", artifacts) is null)
                {
                    return Missing((string?)kept["path"] ?? string.Empty);
                }
            }

            using (var store = RunStore.Open(runDirectory))
            {
                store.WriteOutputs(stepRunId, outputs, tables, [.. artifacts.Select(a => a.Artifact)], now);
            }
        }
        catch (TableRowException row)
        {
            Discard(runDirectory, attemptId);
            return new OutputVerdict("permanent", "outputs_mismatch", [new OutputProblem(row.Output, OutputProblemKind.WrongType, row.Expected)], [])
            {
                Details = new JsonObject
                {
                    ["problems"] = new JsonArray(new JsonObject
                    {
                        ["output"] = row.Output,
                        ["kind"] = row.Kind,
                        ["row"] = row.Row,
                        ["column"] = row.Column,
                        ["expected"] = row.Expected,
                    }),
                }.ToJsonString(),
            };
        }

        // Data first (D3): the artifacts' bytes move after their rows are written; a crash in between finds the
        // staged file again when the agent sends the result once more.
        foreach (var (artifact, source) in artifacts)
        {
            var target = AttemptStaging.ArtifactFile(runDirectory, artifact.Id);
            if (source != target && File.Exists(source))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(source, target, overwrite: true);
            }
        }

        Discard(runDirectory, attemptId);
        return matched with { Outputs = outputs, Stored = true, ArtifactIds = [.. artifacts.Select(a => a.Artifact.Id)] };
    }

    /// <summary>Keeps the evidence of a failed attempt (RF-013, CA-013.3, DEC-131): the files the step kept, such as
    /// the page's screenshot, each uploaded with its announced size and hash, become artifacts of the attempt. The
    /// failure stays what the step reported: a file that is missing, damaged or not an artifact value is left out,
    /// never a new failure. Nothing else of a failed attempt is kept (outputs, tables).</summary>
    /// <returns>The ids of the artifacts kept.</returns>
    public static IReadOnlyList<string> StoreEvidence(string runDirectory, string stepRunId, AttemptResult result, DateTimeOffset now)
    {
        var attemptId = result.Attempt.AttemptId;
        var files = (result.Files ?? []).GroupBy(f => f.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var artifacts = new List<(StoredArtifact Artifact, string Source)>();
        try
        {
            IEnumerable<JsonObject> kept;
            try
            {
                kept = KeptArtifacts(result.ArtifactsJson);
            }
            catch (TableRowException)
            {
                kept = [];
            }

            foreach (var item in kept)
            {
                _ = Artifact(runDirectory, stepRunId, attemptId, files, item, null, KeptKind(item), "application/octet-stream", artifacts);
            }

            if (artifacts.Count > 0)
            {
                using (var store = RunStore.Open(runDirectory))
                {
                    store.WriteOutputs(stepRunId, [], [], [.. artifacts.Select(a => a.Artifact)], now);
                }

                foreach (var (artifact, source) in artifacts)
                {
                    var target = AttemptStaging.ArtifactFile(runDirectory, artifact.Id);
                    if (source != target && File.Exists(source))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Move(source, target, overwrite: true);
                    }
                }
            }
        }
        finally
        {
            Discard(runDirectory, attemptId);
        }

        return [.. artifacts.Select(a => a.Artifact.Id)];
    }

    /// <summary>The kind of a kept file: an image is a screenshot, a file named as a trace is a trace (RF-013).</summary>
    private static string KeptKind(JsonObject kept) =>
        ((string?)kept["media_type"] ?? string.Empty).StartsWith("image/", StringComparison.Ordinal) ? "screenshot"
        : ((string?)kept["name"] ?? (string?)kept["path"] ?? string.Empty).Contains("trace", StringComparison.OrdinalIgnoreCase) ? "trace"
        : "other";

    /// <summary>The table outputs of the step run already in the run store.</summary>
    private static HashSet<string> Loaded(string runDirectory, string stepRunId)
    {
        using var store = RunStore.Open(runDirectory);
        return [.. store.Tables(stepRunId).Keys];
    }

    /// <summary>The staging folder of a failed or finished attempt goes: nothing in it is kept.</summary>
    public static void Discard(string runDirectory, string attemptId)
    {
        var folder = AttemptStaging.Directory(runDirectory, attemptId);
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the purge of the run directory (CA-010.5).
        }
    }

    private static OutputVerdict Missing(string path) => new("internal", "attempt_files_missing", [], [])
    {
        Details = new JsonObject { ["path"] = AttemptFilePaths.IsValid(path) ? path : string.Empty }.ToJsonString(),
    };

    private static OutputVerdict Mismatch(string output, string kind, string expected) =>
        new("permanent", "outputs_mismatch", [new OutputProblem(output, OutputProblemKind.WrongType, expected)], [])
        {
            Details = new JsonObject { ["problems"] = new JsonArray(new JsonObject { ["output"] = output, ["kind"] = kind, ["expected"] = expected }) }.ToJsonString(),
        };

    /// <summary>Where the bytes of <paramref name="path"/> are now: the staged upload, or the artifact file a first
    /// recording of the same result already moved. Null when neither exists with the announced size.</summary>
    private static string? Located(string runDirectory, string attemptId, Dictionary<string, AttemptFileEntry> files, string path, string? artifactId)
    {
        if (!AttemptFilePaths.IsValid(path) || !files.TryGetValue(path, out var entry) || !AttemptStaging.IsSha256(entry.Sha256))
        {
            return null;
        }

        var staged = AttemptStaging.File(runDirectory, attemptId, path, entry.Sha256);
        if (File.Exists(staged) && new FileInfo(staged).Length == entry.SizeBytes)
        {
            return staged;
        }

        var moved = artifactId is null ? null : AttemptStaging.ArtifactFile(runDirectory, artifactId);
        return moved is not null && File.Exists(moved) && new FileInfo(moved).Length == entry.SizeBytes ? moved : null;
    }

    private static (string Id, JsonObject Value, string Source)? Artifact(
        string runDirectory, string stepRunId, string attemptId, Dictionary<string, AttemptFileEntry> files, JsonNode? value, string? outputName, string kind,
        string mediaType, List<(StoredArtifact Artifact, string Source)> artifacts)
    {
        if (value is not JsonObject o || o["path"] is not JsonValue p || !p.TryGetValue<string>(out var path))
        {
            return null;
        }

        var id = AttemptStaging.ArtifactId(attemptId, path);
        if (Located(runDirectory, attemptId, files, path, id) is not { } source)
        {
            return null;
        }

        var entry = files[path];
        var name = (string?)o["name"] ?? outputName ?? path[(path.LastIndexOf('/') + 1)..];
        var media = (string?)o["media_type"] ?? mediaType;
        if (!artifacts.Any(a => a.Artifact.Id == id))
        {
            artifacts.Add((new StoredArtifact(id, stepRunId, attemptId, name, kind, media, entry.SizeBytes, entry.Sha256), source));
        }

        var stored = (JsonObject)o.DeepClone();
        stored["name"] = name;
        stored["media_type"] = media;
        stored["artifact_id"] = id;
        return (id, stored, source);
    }

    private static IEnumerable<JsonObject> KeptArtifacts(string artifactsJson)
    {
        if (string.IsNullOrEmpty(artifactsJson))
        {
            return [];
        }

        try
        {
            return JsonNode.Parse(artifactsJson) is JsonArray items && items.All(i => ValueLiteralsFit(FlowType.ArtifactType, i))
                ? [.. items.Select(i => (JsonObject)i!)]
                : throw new TableRowException(string.Empty, 0, 0, "not_artifacts", "list<artifact>");
        }
        catch (JsonException)
        {
            throw new TableRowException(string.Empty, 0, 0, "not_artifacts", "list<artifact>");
        }
    }

    private static bool ValueLiteralsFit(FlowType type, JsonNode? value) => StepOutputs.Fits(type, value);

    /// <summary>Whether the JSON file of an output delivered as an artifact holds a value of its declared type.</summary>
    private static bool FitsFile(string path, FlowType type)
    {
        try
        {
            using var file = File.OpenRead(path);
            return StepOutputs.Fits(type, JsonNode.Parse(file, documentOptions: new JsonDocumentOptions { MaxDepth = 64 }));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The rows of a table file (JSON lines, one array per row in column order), checked as they are read:
    /// each row has one value per column and each value fits its column (values/v1) or is null, an empty cell
    /// (the SDK writes <c>None</c> so). The last check is the row count the step announced.</summary>
    private static IEnumerable<object?[]> Rows(string path, string output, IReadOnlyList<(string Name, FlowType Type)> columns, long? announced)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(false, throwOnInvalidBytes: true));
        long number = 0;
        while (true)
        {
            string? line;
            try
            {
                line = reader.ReadLine();
            }
            catch (DecoderFallbackException)
            {
                throw new TableRowException(output, number + 1, 0, "not_utf8", "utf-8");
            }

            if (line is null)
            {
                break;
            }

            number++;
            if (line.Length > MaxLineChars)
            {
                throw new TableRowException(output, number, 0, "row_too_long", "row");
            }

            JsonArray cells;
            try
            {
                cells = JsonNode.Parse(line, documentOptions: new JsonDocumentOptions { MaxDepth = 8 }) as JsonArray
                    ?? throw new TableRowException(output, number, 0, "not_a_row", "array");
            }
            catch (JsonException)
            {
                throw new TableRowException(output, number, 0, "not_a_row", "array");
            }

            if (cells.Count != columns.Count)
            {
                throw new TableRowException(output, number, 0, "wrong_arity", columns.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            var values = new object?[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                // A null is an empty cell in any column: the SDK writes None so.
                values[i] = cells[i] is null ? null
                    : Cell(cells[i], columns[i].Type) ?? throw new TableRowException(output, number, i + 1, "wrong_type", columns[i].Type.ToString());
            }

            yield return values;
        }

        if (announced is { } count && count != number)
        {
            throw new TableRowException(output, 0, 0, "row_count", count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>A cell as the run store keeps it, or null when it does not fit: text for string, decimal and
    /// datetime, an integer for int, 1 or 0 for bool.</summary>
    private static object? Cell(JsonNode? cell, FlowType type)
    {
        if (cell is not JsonValue v)
        {
            return null;
        }

        return type.Kind switch
        {
            "string" when v.GetValueKind() == JsonValueKind.String => (string)v!,
            "int" when v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<long>(out var n) => n,
            "bool" when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => (bool)v ? 1L : 0L,
            "decimal" or "datetime" when v.GetValueKind() == JsonValueKind.String && StepOutputs.Fits(type, v) => (string)v!,
            _ => null,
        };
    }
}

/// <summary>A table row that does not match its output's columns (CA-004.6): where, never the value.</summary>
internal sealed class TableRowException(string output, long row, int column, string kind, string expected) : Exception($"{output} row {row} column {column}: {kind}")
{
    public string Output { get; } = output;

    public long Row { get; } = row;

    public int Column { get; } = column;

    public string Kind { get; } = kind;

    public string Expected { get; } = expected;
}
