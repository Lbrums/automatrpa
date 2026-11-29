using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Persistence.Migrations;
using AutomatRpa.Core.Vault;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Setup;

/// <summary>What a backup is, as its summary and its restore report it.</summary>
/// <param name="BackupId">The backup's id.</param>
/// <param name="CreatedAt">When the core made it.</param>
/// <param name="InstallationId">The installation it is of.</param>
/// <param name="InstallationName">That installation's name.</param>
/// <param name="Size">The size of the file, in bytes.</param>
/// <param name="Sha256">The SHA-256 of the file, in lowercase hex.</param>
/// <param name="Files">How many files of the data folder it holds.</param>
public sealed record BackupInfo(string BackupId, DateTimeOffset CreatedAt, string InstallationId, string InstallationName, long Size, string Sha256, int Files);

/// <summary>A restore applied at the start of the core, for its audit record in the restored trail.</summary>
/// <param name="BackupId">The backup restored.</param>
/// <param name="InstallationId">Its installation.</param>
/// <param name="ActorId">The operating-system user who staged it (SID).</param>
/// <param name="ActorLabel">That user's name.</param>
public sealed record AppliedRestore(string BackupId, string InstallationId, string? ActorId, string ActorLabel);

/// <summary>A backup refused at restore: damaged, changed, of a newer core, or not opened by the recovered key.</summary>
public sealed class BackupRefusedException(string message) : Exception(message);

/// <summary>Backup and restore of the installation (RF-018, RNF-015, CA-018.4; provisional DEC-145). A backup is one
/// ZIP: <c>platform.db</c> first, copied with SQLite's online backup, then <c>vault.db</c>, the run stores
/// (<c>runs/</c>, each <c>run.db</c> by the online backup as well) and the content-addressed blobs (<c>blobs/</c>), in
/// that order (Data model, section 8.3), and a manifest listing every file with its size and SHA-256. The manifest
/// carries the vault's recovery copy of its active master key and is sealed (HMAC-SHA256) with a key derived from that
/// master key, so the backup is useless without the recovery key and its passphrase, and a change to any file is
/// found before anything is restored. The TLS certificate, the machine keys, the logs and the uploads are never in
/// it: they belong to the server.</summary>
/// <remarks>A restore runs in maintenance mode only (ADR-013, rule 7). It checks the backup and stages its files
/// under <c>restore/</c>, with the vault's master key wrapped for this server's protector (ADR-012, decision 6); the
/// next start of the core moves them into the data folder before it opens anything, one item at a time and
/// idempotently, so a start that stops half way finishes the move at the next one.</remarks>
public sealed class InstallationBackups(string dataDirectory, CoreSetup setup, HostProtectorKeys protectors, TimeProvider clock, string productVersion)
{
    /// <summary>The format of the backup's manifest.</summary>
    public const string Format = "automatrpa-backup/1";

    /// <summary>The manifest's entry in the ZIP.</summary>
    public const string ManifestEntry = "manifest.json";

    /// <summary>The seal's entry in the ZIP: the 32 bytes of the HMAC.</summary>
    public const string SealEntry = "manifest.seal";

    /// <summary>Largest backup a restore accepts, in bytes.</summary>
    public const long MaxBackupBytes = 1L << 40;

    private const int MaxManifestBytes = 64 * 1024 * 1024;
    private const string ReadyFile = "ready.json";
    private static readonly string[] Items = ["platform.db", VaultStore.FileName, "runs", "blobs"];
    private static readonly string[] SqliteSidecars = ["-wal", "-shm", "-journal"];

    private string RestoreFolder => Path.Combine(dataDirectory, "restore");

    private string StagedFolder => Path.Combine(RestoreFolder, "staged");

    /// <summary>A new work folder of the core, for one backup or one upload.</summary>
    public string NewWorkFolder(string kind)
    {
        var folder = Path.Combine(dataDirectory, "uploads", kind + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Makes a backup into <paramref name="folder"/>, an empty work folder the caller deletes.</summary>
    /// <param name="folder">Where the ZIP is written.</param>
    /// <param name="openVault">The core's open vault, or null to open it for the backup (maintenance mode).</param>
    /// <returns>The ZIP's path and its summary.</returns>
    /// <exception cref="InvalidOperationException">The installation is not set up.</exception>
    public (string Path, BackupInfo Info) Create(string folder, VaultStore? openVault)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var installation = setup.Current() ?? throw new InvalidOperationException("the installation is not set up: there is nothing to back up");
        var createdAt = clock.GetUtcNow();
        var backupId = Guid.CreateVersion7(createdAt).ToString();
        var zipPath = Path.Combine(folder, "backup.zip");
        var temporary = Path.Combine(folder, "snapshot.db");
        var files = new JsonArray();
        int schemaVersion;
        VaultRecoveryInfo recovery;
        byte[] manifest;
        using (var zipFile = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        using (var archive = new ZipArchive(zipFile, ZipArchiveMode.Create))
        {
            // 1. platform.db first (Data model, section 8.3): what it references exists in the stores copied after.
            using (var source = SqliteConnectionTo(Path.Combine(dataDirectory, "platform.db")))
            {
                schemaVersion = Migrator.CurrentVersion(source);
                using var target = SqliteConnectionTo(temporary, create: true);
                source.BackupDatabase(target);
            }

            Add(archive, "platform.db", temporary, files);
            File.Delete(temporary);

            // 2. The vault, whose values stay encrypted.
            VaultStore.Snapshot(setup.VaultPath, temporary);
            recovery = VaultStore.RecoveryInfo(temporary);
            Add(archive, VaultStore.FileName, temporary, files);
            File.Delete(temporary);

            // 3. The run stores, then the blobs.
            foreach (var (path, entry) in Tree("runs"))
            {
                if (SqliteSidecars.Any(s => entry.EndsWith(Persistence.RunStore.FileName + s, StringComparison.Ordinal)))
                {
                    continue;
                }

                try
                {
                    if (Path.GetFileName(path) == Persistence.RunStore.FileName)
                    {
                        using (var source = SqliteConnectionTo(path))
                        using (var target = SqliteConnectionTo(temporary, create: true))
                        {
                            source.BackupDatabase(target);
                        }

                        Add(archive, entry, temporary, files);
                        File.Delete(temporary);
                    }
                    else
                    {
                        Add(archive, entry, path, files);
                    }
                }
                catch (Exception gone) when (gone is FileNotFoundException or DirectoryNotFoundException || (gone is SqliteException && !File.Exists(path)))
                {
                    // Purged while the backup ran (RF-010): the platform database copied before already says so.
                }
            }

            foreach (var (path, entry) in Tree("blobs"))
            {
                try
                {
                    Add(archive, entry, path, files);
                }
                catch (Exception gone) when (gone is FileNotFoundException or DirectoryNotFoundException)
                {
                    // A blob no flow version references any more, removed while the backup ran.
                }
            }

            manifest = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["format"] = Format,
                ["backupId"] = backupId,
                ["createdAt"] = createdAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                ["productVersion"] = productVersion,
                ["installation"] = new JsonObject { ["id"] = installation.Id, ["name"] = installation.Name, ["mode"] = installation.Mode },
                ["schemaVersion"] = schemaVersion,
                ["vault"] = new JsonObject
                {
                    ["id"] = recovery.VaultId,
                    ["masterKeyId"] = recovery.MasterKeyId,
                    ["recoveryCopy"] = Convert.ToBase64String(recovery.RecoveryCopy),
                },
                ["files"] = files,
            }.ToJsonString());
            byte[] seal;
            if (openVault is not null)
            {
                seal = openVault.SealBackup(manifest, recovery.MasterKeyId);
            }
            else
            {
                using var vault = VaultStore.Open(setup.VaultPath, protectors, clock);
                seal = vault.SealBackup(manifest, recovery.MasterKeyId);
            }

            Write(archive, ManifestEntry, manifest);
            Write(archive, SealEntry, seal);
        }

        using var written = File.OpenRead(zipPath);
        var hash = Convert.ToHexStringLower(SHA256.HashData(written));
        return (zipPath, new BackupInfo(backupId, createdAt, installation.Id, installation.Name, written.Length, hash, files.Count));
    }

    /// <summary>Checks a backup with the master key the CLI recovered and stages it for the next start (CA-018.4).
    /// The caller runs it in maintenance mode, as an exclusive command.</summary>
    /// <param name="zipPath">The uploaded backup.</param>
    /// <param name="recovered">What the recovery key opened from the backup's recovery copy.</param>
    /// <param name="replace">Whether a set-up installation in this data folder may be replaced.</param>
    /// <param name="actor">Who restores, for the audit record of the restored trail.</param>
    /// <exception cref="BackupRefusedException">The backup is damaged, changed, of a newer core, or not opened by
    /// the key.</exception>
    /// <exception cref="InvalidOperationException">An installation is set up here and <paramref name="replace"/>
    /// is false.</exception>
    public BackupInfo Stage(string zipPath, ReadOnlySpan<byte> recovered, bool replace, AuditActor actor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentNullException.ThrowIfNull(actor);
        if (setup.Current() is { } current && !replace)
        {
            throw new InvalidOperationException(
                $"the installation '{current.Name}' ({current.Id}) is set up in this data folder: restoring replaces its data, so say it with --replace");
        }

        Delete(RestoreFolder);
        try
        {
            return StageChecked(zipPath, recovered, actor);
        }
        catch
        {
            Delete(RestoreFolder);
            throw;
        }
    }

    private BackupInfo StageChecked(string zipPath, ReadOnlySpan<byte> recovered, AuditActor actor)
    {
        long size;
        string sha256;
        using (var file = File.OpenRead(zipPath))
        {
            size = file.Length;
            sha256 = Convert.ToHexStringLower(SHA256.HashData(file));
        }

        ZipArchive archive;
        try
        {
            archive = ZipFile.OpenRead(zipPath);
        }
        catch (InvalidDataException)
        {
            throw new BackupRefusedException("the file is not a backup of AutomatRPA");
        }

        using (archive)
        {
            var manifestBytes = Read(archive, ManifestEntry, MaxManifestBytes) ?? throw new BackupRefusedException("the file is not a backup of AutomatRPA: it has no manifest");
            var seal = Read(archive, SealEntry, 64) ?? throw new BackupRefusedException("the backup has no seal");
            Manifest manifest;
            try
            {
                manifest = Manifest.Parse(manifestBytes);
            }
            catch (Exception bad) when (bad is JsonException or InvalidOperationException or FormatException or ArgumentException or KeyNotFoundException or NullReferenceException)
            {
                throw new BackupRefusedException("the backup's manifest is not valid");
            }

            if (manifest.Format != Format)
            {
                throw new BackupRefusedException($"the backup's format {manifest.Format} is not {Format}");
            }

            bool intact;
            try
            {
                intact = VaultStore.VerifyBackupSeal(recovered, manifest.VaultId, manifest.MasterKeyId, manifestBytes, seal);
            }
            catch (VaultException)
            {
                throw new BackupRefusedException("the recovered key is not the master key of this backup: use the recovery key of the installation that made it");
            }

            if (!intact)
            {
                throw new BackupRefusedException("the backup's manifest was changed after the core made it");
            }

            var latest = PlatformMigrations.All[^1].Version;
            if (manifest.SchemaVersion > latest)
            {
                throw new BackupRefusedException(string.Create(CultureInfo.InvariantCulture,
                    $"the backup was made by a newer core (schema version {manifest.SchemaVersion}, this core knows {latest}): install that version first"));
            }

            var expected = manifest.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            var listed = new HashSet<string>(StringComparer.Ordinal) { ManifestEntry, SealEntry };
            listed.UnionWith(expected.Keys);
            if (archive.Entries.Any(e => !listed.Contains(e.FullName)) || archive.Entries.Count != listed.Count)
            {
                throw new BackupRefusedException("the backup holds files its manifest does not list, or lacks some it lists");
            }

            // runs/ and blobs/ always, even empty: they replace the replaced installation's.
            Directory.CreateDirectory(Path.Combine(StagedFolder, "runs"));
            Directory.CreateDirectory(Path.Combine(StagedFolder, "blobs"));
            var root = Path.GetFullPath(StagedFolder) + Path.DirectorySeparatorChar;
            foreach (var entry in archive.Entries)
            {
                if (!expected.TryGetValue(entry.FullName, out var item))
                {
                    continue;
                }

                var target = Path.GetFullPath(Path.Combine(StagedFolder, item.Path.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(root, StringComparison.Ordinal))
                {
                    throw new BackupRefusedException($"the backup's file {item.Path} leaves the data folder");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = entry.Open();
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = input.Read(buffer)) > 0)
                {
                    total += read;
                    if (total > item.Size)
                    {
                        throw new BackupRefusedException($"the backup's file {item.Path} is damaged");
                    }

                    hash.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);
                }

                if (total != item.Size || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), item.Sha256, StringComparison.Ordinal))
                {
                    throw new BackupRefusedException($"the backup's file {item.Path} is damaged");
                }

                output.Flush(flushToDisk: true);
            }

            var stagedVault = Path.Combine(StagedFolder, VaultStore.FileName);
            var vault = VaultStore.RecoveryInfo(stagedVault);
            if (vault.VaultId != manifest.VaultId || vault.MasterKeyId != manifest.MasterKeyId)
            {
                throw new BackupRefusedException("the backup's vault is not the one its manifest names");
            }

            // ADR-012, decision 6: this server's protector, the others retired.
            var protector = protectors.Ensure(setup.ProtectorKeyName);
            var retired = VaultStore.RestoreWithRecoveredKey(stagedVault, recovered, protector, clock);
            var ready = new JsonObject
            {
                ["backupId"] = manifest.BackupId,
                ["installationId"] = manifest.InstallationId,
                ["actorId"] = actor.Id,
                ["actorLabel"] = actor.Label,
                ["retiredProtectors"] = new JsonArray([.. retired.Select(p => (JsonNode?)new JsonObject { ["kind"] = p.Kind, ["keyName"] = p.KeyName })]),
            };
            // Written last, through a rename: the next start applies only a restore staged whole.
            var readyPath = Path.Combine(RestoreFolder, ReadyFile);
            File.WriteAllText(readyPath + ".tmp", ready.ToJsonString());
            File.Move(readyPath + ".tmp", readyPath);
            return new BackupInfo(manifest.BackupId, manifest.CreatedAt, manifest.InstallationId, manifest.InstallationName, size, sha256, manifest.Files.Count);
        }
    }

    /// <summary>At the start of the core, before anything opens the data folder: moves a staged restore into place,
    /// one item at a time (a start that stops half way finishes at the next one), deletes the protector keys the
    /// restore retired, and drops a restore that was not staged whole.</summary>
    /// <returns>The restore applied, or null when none was staged.</returns>
    public static AppliedRestore? ApplyPending(string dataDirectory, HostProtectorKeys protectors, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(protectors);
        var folder = Path.Combine(dataDirectory, "restore");
        var readyPath = Path.Combine(folder, ReadyFile);
        if (!File.Exists(readyPath))
        {
            if (Directory.Exists(folder))
            {
                log?.Invoke("a restore that was not staged whole is dropped");
                Delete(folder);
            }

            return null;
        }

        var ready = JsonNode.Parse(File.ReadAllText(readyPath))!.AsObject();
        var staged = Path.Combine(folder, "staged");
        foreach (var item in Items)
        {
            var from = Path.Combine(staged, item);
            var to = Path.Combine(dataDirectory, item);
            if (File.Exists(from))
            {
                foreach (var suffix in new[] { string.Empty }.Concat(SqliteSidecars))
                {
                    File.Delete(to + suffix);
                }

                File.Move(from, to);
            }
            else if (Directory.Exists(from))
            {
                Delete(to);
                Directory.Move(from, to);
            }
        }

        var current = AutomatRpa.Abstractions.Keys.VaultKeyNames.Protector(dataDirectory);
        foreach (var node in ready["retiredProtectors"]!.AsArray())
        {
            var (kind, name) = ((string)node!["kind"]!, (string)node["keyName"]!);
            if (name == current)
            {
                continue;
            }

            try
            {
                protectors.Delete(kind, name);
            }
            catch (Exception notDeleted) when (notDeleted is CryptographicException or IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"the retired protector key {name} could not be deleted: {notDeleted.Message}");
            }
        }

        var applied = new AppliedRestore((string)ready["backupId"]!, (string)ready["installationId"]!, (string?)ready["actorId"], (string?)ready["actorLabel"] ?? "unknown");
        File.Delete(readyPath);
        Delete(folder);
        return applied;
    }

    private List<(string Path, string Entry)> Tree(string item)
    {
        var root = Path.Combine(dataDirectory, item);
        if (!Directory.Exists(root))
        {
            return [];
        }

        return Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint })
            .Select(p => (Path: p, Entry: item + "/" + Path.GetRelativePath(root, p).Replace(Path.DirectorySeparatorChar, '/')))
            .OrderBy(p => p.Entry, StringComparer.Ordinal)
            .ToList();
    }

    private static SqliteConnection SqliteConnectionTo(string path, bool create = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var busy = connection.CreateCommand();
        busy.CommandText = "PRAGMA busy_timeout = 10000;";
        busy.ExecuteNonQuery();
        return connection;
    }

    private static void Add(ZipArchive archive, string name, string source, JsonArray files)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        using var output = entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long size = 0;
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
            size += read;
        }

        files.Add(new JsonObject { ["path"] = name, ["size"] = size, ["sha256"] = Convert.ToHexStringLower(hash.GetHashAndReset()) });
    }

    private static void Write(ZipArchive archive, string name, byte[] content)
    {
        using var output = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
        output.Write(content);
    }

    private static byte[]? Read(ZipArchive archive, string name, int limit)
    {
        if (archive.GetEntry(name) is not { } entry)
        {
            return null;
        }

        if (entry.Length > limit)
        {
            throw new BackupRefusedException($"the backup's {name} is too large");
        }

        using var input = entry.Open();
        using var copy = new MemoryStream();
        input.CopyTo(copy);
        return copy.Length > limit ? throw new BackupRefusedException($"the backup's {name} is too large") : copy.ToArray();
    }

    private static void Delete(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private sealed record ManifestFile(string Path, long Size, string Sha256);

    private sealed record Manifest(string Format, string BackupId, DateTimeOffset CreatedAt, string InstallationId, string InstallationName, int SchemaVersion,
        string VaultId, string MasterKeyId, IReadOnlyList<ManifestFile> Files)
    {
        public static Manifest Parse(byte[] bytes)
        {
            var root = JsonNode.Parse(bytes)!.AsObject();
            var installation = root["installation"]!.AsObject();
            var vault = root["vault"]!.AsObject();
            var files = root["files"]!.AsArray().Select(f => new ManifestFile((string)f!["path"]!, (long)f["size"]!, (string)f["sha256"]!)).ToList();
            foreach (var file in files)
            {
                if (!SafePath(file.Path) || file.Size < 0)
                {
                    throw new BackupRefusedException($"the backup's file {file.Path} has a path outside the data folder's items");
                }
            }

            if (files.Select(f => f.Path).Distinct(StringComparer.Ordinal).Count() != files.Count
                || !files.Any(f => f.Path == "platform.db") || !files.Any(f => f.Path == VaultStore.FileName))
            {
                throw new BackupRefusedException("the backup's manifest lists a file twice, or lacks the platform database or the vault");
            }

            return new Manifest((string)root["format"]!, (string)root["backupId"]!,
                DateTimeOffset.Parse((string)root["createdAt"]!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                (string)installation["id"]!, (string)installation["name"]!, (int)root["schemaVersion"]!, (string)vault["id"]!, (string)vault["masterKeyId"]!, files);
        }

        /// <summary>platform.db, vault.db, or a relative path under runs/ or blobs/ with plain segments.</summary>
        private static bool SafePath(string path)
        {
            if (path is "platform.db" or VaultStore.FileName)
            {
                return true;
            }

            var segments = path.Split('/');
            return segments.Length >= 2 && segments[0] is "runs" or "blobs"
                && segments.All(s => s.Length > 0 && s is not "." and not ".." && !s.Any(c => char.IsControl(c) || c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'));
        }
    }
}
