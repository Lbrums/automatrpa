using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.StepTypes;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Catalog;

/// <summary>A step type of an environment with its versions.</summary>
public sealed record StepTypeInfo(string Id, string EnvironmentId, string Name, string Origin, string? Description, DateTimeOffset CreatedAt, IReadOnlyList<StepTypeVersionSummary> Versions);

/// <summary>One version in a step type's list.</summary>
public sealed record StepTypeVersionSummary(string Id, string Version, string ContentHash, string CreatedBy, DateTimeOffset CreatedAt);

/// <summary>One step type version with its manifest and files.</summary>
public sealed record StepTypeVersionInfo(string Id, string StepTypeId, string Name, string EnvironmentId, string Version, string Manifest, string ContentHash,
    string CreatedBy, DateTimeOffset CreatedAt, IReadOnlyList<StepTypeFile> Files);

/// <summary>The step type versions of the catalog with their files (RF-004, RF-024; Data model, section 6.4):
/// <c>step_types</c>, <c>step_type_versions</c> and <c>step_type_files</c>, and the bytes in the content-addressed
/// store <c>blobs/sha256/&lt;ab&gt;/&lt;hash&gt;</c> of the data folder (Q-DM.8). Versions are immutable: publishing
/// the same version with the same content does nothing, with another content it is refused. With the library
/// catalog, a version whose dependencies or interpreter are not homologated is refused with the list of what is
/// missing (CA-024.2), and the entries it depends on are recorded in <c>step_type_libraries</c>, so they cannot be
/// removed while it exists.</summary>
public sealed class StepTypeStore(SqliteConnection connection, string dataDirectory, IAuditTrail audit, TimeProvider clock, Libraries.LibraryCatalog? libraries = null) : IStepTypeFiles, IStepTypeLibraries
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

    /// <summary>The step types of an environment, by name, with their versions oldest first.</summary>
    public IReadOnlyList<StepTypeInfo> Types(string environmentId) => QueryTypes("t.environment_id = @value", environmentId);

    /// <summary>One step type, or null.</summary>
    public StepTypeInfo? Type(string stepTypeId) => QueryTypes("t.id = @value", stepTypeId).SingleOrDefault();

    /// <summary>One step type version with its manifest and files, or null.</summary>
    public StepTypeVersionInfo? Version(string versionId)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT v.id, v.step_type_id, t.name, t.environment_id, v.version, v.manifest, v.content_hash, v.created_by, v.created_at
                FROM step_type_versions v JOIN step_types t ON t.id = v.step_type_id WHERE v.id = @id;
                """;
            command.Parameters.AddWithValue("@id", versionId);
            using var row = command.ExecuteReader();
            if (!row.Read())
            {
                return null;
            }

            var version = new StepTypeVersionInfo(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5), row.GetString(6),
                row.GetString(7), DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(8)), []);
            row.Close();
            var listing = Listing(version.EnvironmentId, version.Name, version.Version);
            return version with { Files = listing?.Files ?? [] };
        }
    }

    private List<StepTypeInfo> QueryTypes(string where, string value)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT t.id, t.environment_id, t.name, t.origin, t.description, t.created_at, v.id, v.version, v.content_hash, v.created_by, v.created_at
                FROM step_types t LEFT JOIN step_type_versions v ON v.step_type_id = t.id WHERE {where} ORDER BY t.name, v.created_at, v.id;
                """;
            command.Parameters.AddWithValue("@value", value);
            using var rows = command.ExecuteReader();
            var types = new List<StepTypeInfo>();
            while (rows.Read())
            {
                if (types.Count == 0 || types[^1].Id != rows.GetString(0))
                {
                    types.Add(new StepTypeInfo(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4),
                        DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(5)), new List<StepTypeVersionSummary>()));
                }

                if (!rows.IsDBNull(6))
                {
                    ((List<StepTypeVersionSummary>)types[^1].Versions).Add(new StepTypeVersionSummary(rows.GetString(6), rows.GetString(7), rows.GetString(8), rows.GetString(9),
                        DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(10))));
                }
            }

            return [.. types.Select(t => t with { Versions = [.. t.Versions] })];
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<StepTypeLibrary>? Libraries(string environmentId, string name, string version)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            using var find = connection.CreateCommand();
            find.CommandText = """
                SELECT v.id FROM step_type_versions v JOIN step_types t ON t.id = v.step_type_id
                WHERE t.environment_id = @environment AND t.name = @name AND v.version = @version;
                """;
            find.Parameters.AddWithValue("@environment", environmentId);
            find.Parameters.AddWithValue("@name", name);
            find.Parameters.AddWithValue("@version", version);
            if (find.ExecuteScalar() is not string versionId)
            {
                return null;
            }

            if (libraries is null)
            {
                return [];
            }

            // The entries the version names and everything they depend on (CA-024.7): the interpreter first, then
            // the browsers, then the libraries by name, so every agent builds the same environment (RF-013).
            using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE closure (id) AS (
                    SELECT catalog_entry_id FROM step_type_libraries WHERE step_type_version_id = @version
                    UNION SELECT d.depends_on_entry_id FROM catalog_dependencies d JOIN closure c ON c.id = d.entry_id)
                SELECT e.kind, e.name, e.version, e.sha256 FROM catalog_entries e JOIN closure c ON c.id = e.id
                WHERE e.kind IN ('python', 'browser', 'library') ORDER BY e.kind = 'library', e.kind, e.name, e.version;
                """;
            command.Parameters.AddWithValue("@version", versionId);
            var found = new List<StepTypeLibrary>();
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                var sha256 = rows.GetString(3);
                var blob = new FileInfo(libraries.BlobPath(sha256));
                found.Add(new StepTypeLibrary(rows.GetString(0), rows.GetString(1), rows.GetString(2), sha256, blob.Exists ? blob.Length : 0));
            }

            return found;
        }
    }

    /// <inheritdoc />
    /// <exception cref="InvalidDataException">The stored bytes no longer match the hash.</exception>
    public (Stream Content, StepTypeLibrary Library)? OpenLibrary(string environmentId, string name, string version, string sha256)
    {
        var library = Libraries(environmentId, name, version)?.FirstOrDefault(l => l.Sha256 == sha256);
        if (library is null || libraries is null)
        {
            return null;
        }

        try
        {
            return libraries.Open(sha256) is { } stream ? (stream, library) : null;
        }
        catch (Libraries.CatalogRefusedException damaged)
        {
            throw new InvalidDataException(damaged.Message, damaged);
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
