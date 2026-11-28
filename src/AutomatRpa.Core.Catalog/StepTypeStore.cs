using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.StepTypes;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Catalog;

/// <summary>The step type versions of the catalog with their files (RF-004, RF-024; Data model, section 6.4):
/// <c>step_types</c>, <c>step_type_versions</c> and <c>step_type_files</c>, and the bytes in the content-addressed
/// store <c>blobs/sha256/&lt;ab&gt;/&lt;hash&gt;</c> of the data folder (Q-DM.8). Versions are immutable: publishing
/// the same version with the same content does nothing, with another content it is refused. With the library
/// catalog, a version whose dependencies or interpreter are not homologated is refused with the list of what is
/// missing (CA-024.2), and the entries it depends on are recorded in <c>step_type_libraries</c>, so they cannot be
/// removed while it exists.</summary>
public sealed class StepTypeStore(SqliteConnection connection, string dataDirectory, IAuditTrail audit, TimeProvider clock, Libraries.LibraryCatalog? libraries = null) : IStepTypeFiles
{
    /// <summary>Largest file of a step type, in bytes.</summary>
    public const long MaxFileBytes = 64L * 1024 * 1024;

    /// <summary>Most files in one version.</summary>
    public const int MaxFiles = 2000;

    private string BlobPath(string sha256) => Path.Combine(dataDirectory, "blobs", "sha256", sha256[..2], sha256);

    /// <summary>Publishes a version of a step type in an environment.</summary>
    /// <param name="environmentId">The environment.</param>
    /// <param name="manifestJson">The manifest (<c>step-type/v1</c>), already validated by the caller.</param>
    /// <param name="files">The files, by relative path; the entry point of the manifest must be one of them.</param>
    /// <param name="origin"><c>standard</c> or <c>custom</c>.</param>
    /// <param name="actor">Who publishes.</param>
    /// <returns>The version id and its content hash.</returns>
    /// <exception cref="ArgumentException">A bad manifest, path or size, or a missing entry point.</exception>
    /// <exception cref="InvalidOperationException">The version exists with another content.</exception>
    /// <exception cref="Libraries.CatalogRefusedException">A dependency or the interpreter is not in the catalog.</exception>
    public (string VersionId, string ContentHash) Publish(string environmentId, string manifestJson, IReadOnlyDictionary<string, byte[]> files, string origin, AuditActor actor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentNullException.ThrowIfNull(manifestJson);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(actor);
        JsonObject manifest;
        try
        {
            manifest = JsonNode.Parse(manifestJson) as JsonObject ?? throw new ArgumentException("the manifest is a JSON object", nameof(manifestJson));
        }
        catch (JsonException e)
        {
            throw new ArgumentException("the manifest is not JSON", nameof(manifestJson), e);
        }

        var name = Text(manifest, "name");
        var version = Text(manifest, "version");
        var contract = manifest["contract_version"]?.ToString() ?? throw new ArgumentException("the manifest has no contract_version", nameof(manifestJson));
        var entry = (manifest["entry_point"] as JsonObject)?["path"]?.GetValue<string>() ?? throw new ArgumentException("the manifest has no entry_point.path", nameof(manifestJson));
        if (origin is not ("standard" or "custom"))
        {
            throw new ArgumentException("the origin is standard or custom", nameof(origin));
        }

        if (files.Count is 0 or > MaxFiles || !files.ContainsKey(entry))
        {
            throw new ArgumentException($"a step type has 1 to {MaxFiles} files and its entry point '{entry}' among them", nameof(files));
        }

        var listed = new List<StepTypeFile>();
        foreach (var (path, bytes) in files)
        {
            if (StepTypeContent.PathProblem(path) is { } problem)
            {
                throw new ArgumentException($"'{path}': {problem}", nameof(files));
            }

            if (bytes.LongLength > MaxFileBytes)
            {
                throw new ArgumentException($"'{path}' is larger than {MaxFileBytes} bytes", nameof(files));
            }

            listed.Add(new StepTypeFile(path, StepTypeContent.Sha256(bytes), bytes.LongLength));
        }

        // Windows does not tell paths apart by case: two such paths would be one file on the agent.
        if (listed.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != listed.Count)
        {
            throw new ArgumentException("two file paths differ only by case", nameof(files));
        }

        var (missing, catalogEntries) = libraries?.Check(manifest) ?? ([], []);
        if (missing.Count > 0)
        {
            throw new Libraries.CatalogRefusedException($"{name} {version} depends on what the catalog does not have: {string.Join(", ", missing)}", missing);
        }

        var contentHash = StepTypeContent.Hash(manifestJson, listed);
        var idempotent = manifest["idempotent"]?.GetValueKind() == JsonValueKind.True;
        var capabilities = (manifest["capabilities"] as JsonArray)?.ToJsonString() ?? "[]";

        // The bytes first: a blob without a row is harmless, a row without its blob is not.
        foreach (var file in listed)
        {
            WriteBlob(file.Sha256, files[file.Path]);
        }

        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var now = clock.GetUtcNow();
            var at = now.ToUnixTimeMilliseconds();
            var typeId = Scalar(tx, "SELECT id FROM step_types WHERE environment_id = @environment AND name = @name;", ("@environment", environmentId), ("@name", name)) as string;
            if (typeId is null)
            {
                typeId = Guid.CreateVersion7(now).ToString();
                Execute(tx, "INSERT INTO step_types (id, environment_id, name, origin, description, created_at) VALUES (@id, @environment, @name, @origin, @description, @at);",
                    ("@id", typeId), ("@environment", environmentId), ("@name", name), ("@origin", origin),
                    ("@description", (object?)manifest["description"]?.ToString() ?? DBNull.Value), ("@at", at));
            }

            if (Scalar(tx, "SELECT id || ' ' || content_hash FROM step_type_versions WHERE step_type_id = @type AND version = @version;", ("@type", typeId), ("@version", version)) is string existing)
            {
                var parts = existing.Split(' ', 2);
                return parts[1] == contentHash
                    ? (parts[0], contentHash)
                    : throw new InvalidOperationException($"{name} {version} is already published with another content: a version never changes");
            }

            var versionId = Guid.CreateVersion7(now).ToString();
            Execute(tx, """
                INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, idempotent, capabilities, created_by, created_at)
                VALUES (@id, @type, @version, @manifest, @manifestHash, @contentHash, @contract, @idempotent, @capabilities, @by, @at);
                """, ("@id", versionId), ("@type", typeId), ("@version", version), ("@manifest", manifestJson),
                ("@manifestHash", "sha256:" + StepTypeContent.Sha256(System.Text.Encoding.UTF8.GetBytes(manifestJson))), ("@contentHash", contentHash), ("@contract", contract),
                ("@idempotent", idempotent ? 1 : 0), ("@capabilities", capabilities), ("@by", actor.Id ?? actor.Label), ("@at", at));
            foreach (var file in listed)
            {
                Execute(tx, "INSERT INTO step_type_files (step_type_version_id, path, sha256, size_bytes) VALUES (@version, @path, @sha, @size);",
                    ("@version", versionId), ("@path", file.Path), ("@sha", file.Sha256), ("@size", file.SizeBytes));
            }

            foreach (var library in catalogEntries.Distinct(StringComparer.Ordinal))
            {
                Execute(tx, "INSERT INTO step_type_libraries (step_type_version_id, catalog_entry_id) VALUES (@version, @entry);", ("@version", versionId), ("@entry", library));
            }

            audit.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "step_type.publish", "step_type_version", versionId, $"{name} {version}", environmentId, actor.Source, "allowed", null,
                new JsonObject { ["content_hash"] = contentHash, ["files"] = listed.Count, ["origin"] = origin }.ToJsonString()));
            tx.Commit();
            return (versionId, contentHash);
        }
    }

    /// <inheritdoc />
    public StepTypeListing? Listing(string environmentId, string name, string version)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT v.id, v.content_hash, v.manifest FROM step_type_versions v JOIN step_types t ON t.id = v.step_type_id
                WHERE t.environment_id = @environment AND t.name = @name AND v.version = @version;
                """;
            command.Parameters.AddWithValue("@environment", environmentId);
            command.Parameters.AddWithValue("@name", name);
            command.Parameters.AddWithValue("@version", version);
            string id;
            string hash;
            string manifest;
            using (var row = command.ExecuteReader())
            {
                if (!row.Read())
                {
                    return null;
                }

                (id, hash, manifest) = (row.GetString(0), row.GetString(1), row.GetString(2));
            }

            using var list = connection.CreateCommand();
            list.CommandText = "SELECT path, sha256, size_bytes FROM step_type_files WHERE step_type_version_id = @id ORDER BY path;";
            list.Parameters.AddWithValue("@id", id);
            var files = new List<StepTypeFile>();
            using var rows = list.ExecuteReader();
            while (rows.Read())
            {
                files.Add(new StepTypeFile(rows.GetString(0), rows.GetString(1), rows.GetInt64(2)));
            }

            return new StepTypeListing(name, version, hash, manifest, files);
        }
    }

    /// <inheritdoc />
    public (Stream Content, StepTypeFile File)? Open(string environmentId, string name, string version, string path)
    {
        var file = Listing(environmentId, name, version)?.Files.FirstOrDefault(f => f.Path == path);
        if (file is null || !File.Exists(BlobPath(file.Sha256)))
        {
            return null;
        }

        return (new FileStream(BlobPath(file.Sha256), FileMode.Open, FileAccess.Read, FileShare.Read), file);
    }

    private void WriteBlob(string sha256, byte[] bytes)
    {
        var path = BlobPath(sha256);
        // A blob is kept only when its bytes still hash to its name: a damaged one is written again.
        if (File.Exists(path) && new FileInfo(path).Length == bytes.LongLength)
        {
            using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(existing)) == sha256)
            {
                return;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".new";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }

    private static string Text(JsonObject manifest, string key) =>
        manifest[key] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0
            ? text
            : throw new ArgumentException($"the manifest has no {key}", nameof(manifest));

    private object? Scalar(SqliteTransaction tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command.ExecuteScalar() is { } result and not DBNull ? result : null;
    }

    private void Execute(SqliteTransaction tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }
}
