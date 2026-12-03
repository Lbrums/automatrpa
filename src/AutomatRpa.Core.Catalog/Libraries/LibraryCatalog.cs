using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Catalog;
using AutomatRpa.Abstractions.StepTypes;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Catalog.Libraries;

/// <summary>A package an administrator homologates (RF-024): a wheel, an interpreter archive or a browser build,
/// already on a local file. The catalog reads it, hashes it and copies it into the content-addressed store.</summary>
/// <param name="Kind"><c>library</c>, <c>python</c> or <c>browser</c>.</param>
/// <param name="FileName">The file name, as the administrator gave it.</param>
/// <param name="Path">Where its bytes are now.</param>
/// <param name="SourceKind"><c>repository</c> or <c>local_package</c>.</param>
/// <param name="Source">The repository address or the local file name.</param>
/// <param name="Name">The name; required for interpreters and browsers, checked against a wheel's metadata.</param>
/// <param name="Version">The exact version; same rule as <paramref name="Name"/>.</param>
/// <param name="License">The SPDX license; required when a wheel's metadata has none.</param>
/// <param name="ExpectedSha256">The hash the repository or the administrator announced; the bytes must match.</param>
public sealed record CatalogPackage(
    string Kind, string FileName, string Path, string SourceKind, string? Source,
    string? Name = null, string? Version = null, string? License = null, string? ExpectedSha256 = null);

/// <summary>One entry of the catalog.</summary>
public sealed record CatalogEntry(
    string Id, string Kind, string Name, string Version, string Sha256, string? License, string SourceKind, string? Source,
    string ApprovedBy, DateTimeOffset ApprovedAt, IReadOnlyList<string> DependsOn, IReadOnlyList<CatalogVulnerability> Vulnerabilities);

/// <summary>A known vulnerability of an entry, from the configurable base (P-03, DEC-53).</summary>
public sealed record CatalogVulnerability(string AdvisoryId, string Severity, string? Summary, string Source, DateTimeOffset FoundAt);

/// <summary>A change to the catalog that cannot be made; <see cref="Missing"/> lists what it lacks.</summary>
public sealed class CatalogRefusedException : Exception
{
    /// <summary>A refusal with what is missing.</summary>
    public CatalogRefusedException(string message, IReadOnlyList<string> missing)
        : base(message) => Missing = missing;

    /// <summary>A refusal.</summary>
    public CatalogRefusedException(string message)
        : this(message, []) { }

    /// <summary>A refusal.</summary>
    public CatalogRefusedException()
        : this("the catalog change was refused") { }

    /// <summary>A refusal with its cause.</summary>
    public CatalogRefusedException(string message, Exception inner)
        : base(message, inner) => Missing = [];

    /// <summary>What the change lacks: dependencies, or nothing.</summary>
    public IReadOnlyList<string> Missing { get; }
}

/// <summary>The catalog of homologated libraries, interpreters and browsers of the installation (RF-024, DEC-23;
/// Data model, section 6.4: <c>catalog_entries</c>, <c>catalog_dependencies</c>, <c>catalog_vulnerabilities</c>).
/// It is changed only through the local administration channel (CA-024.1); the public API reads it. Every
/// change is audited in its own transaction (CA-024.6). Files live in the content-addressed store
/// <c>blobs/sha256/&lt;ab&gt;/&lt;hash&gt;</c> of the data folder, shared with the step type files.</summary>
public sealed class LibraryCatalog(SqliteConnection connection, string dataDirectory, IAuditTrail audit, TimeProvider clock)
{
    /// <summary>The kinds of entries.</summary>
    public static readonly IReadOnlyList<string> Kinds = ["library", "python", "browser"];

    /// <summary>Largest file of one entry, in bytes (a browser build is the largest).</summary>
    public const long MaxFileBytes = 1024L * 1024 * 1024;

    /// <summary>Most packages in one operation.</summary>
    public const int MaxPackages = 500;

    /// <summary>The interpreter version the closure is checked for while the catalog has no interpreter: the one of
    /// the standard step types (DEC-110).</summary>
    public const string DefaultPythonVersion = "3.12";

    /// <summary>A new, empty folder of the data folder for the files of one upload; the caller deletes it.</summary>
    public string NewUploadFolder()
    {
        var folder = System.IO.Path.Combine(dataDirectory, "uploads", "catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Where the bytes of an entry are.</summary>
    public string BlobPath(string sha256) => System.IO.Path.Combine(dataDirectory, "blobs", "sha256", sha256[..2], sha256);

    /// <summary>Homologates packages in one operation, with their resolved closure (CA-024.7): every dependency of
    /// a wheel that applies on a Windows x64 CPython of a cataloged interpreter version must be in the same
    /// operation or already in the catalog. An entry already present with the same bytes is kept as it is; with
    /// other bytes, or bytes that do not match the announced hash, the whole operation is refused (CA-024.4).</summary>
    /// <returns>The entries the operation leaves in the catalog, new or already there.</returns>
    /// <exception cref="ArgumentException">A bad package description.</exception>
    /// <exception cref="CatalogRefusedException">A hash, a dependency or an existing entry refuses it.</exception>
    public IReadOnlyList<CatalogEntry> Approve(IReadOnlyList<CatalogPackage> packages, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(actor);
        if (packages.Count is 0 or > MaxPackages)
        {
            throw new ArgumentException($"an operation has 1 to {MaxPackages} packages", nameof(packages));
        }

        var read = packages.Select(Read).ToList();
        var duplicate = read.GroupBy(p => (p.Kind, p.Name, p.Normalized)).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new ArgumentException($"{duplicate.Key.Name} {duplicate.Key.Normalized} appears twice in the operation", nameof(packages));
        }

        lock (PlatformDatabase.Gate(connection))
        {
            var catalog = Entries();
            var kept = new List<string>();
            foreach (var package in read)
            {
                var existing = catalog.FirstOrDefault(e => e.Kind == package.Kind && e.Name == package.Name && SameVersion(e.Version, package.Normalized));
                if (existing is null)
                {
                    continue;
                }

                if (existing.Sha256 != package.Sha256)
                {
                    throw new CatalogRefusedException($"{package.Name} {package.Version} is in the catalog with another hash ({existing.Sha256}): a version never changes", [$"{package.Name}=={package.Version}"]);
                }

                kept.Add(existing.Id);
            }

            // The closure, for every interpreter version the agents may run (the cataloged ones and the new ones).
            var pythons = catalog.Where(e => e.Kind == "python").Select(e => e.Version)
                .Concat(read.Where(p => p.Kind == "python").Select(p => p.Version)).Distinct(StringComparer.Ordinal).ToList();
            if (pythons.Count == 0)
            {
                pythons.Add(DefaultPythonVersion);
            }

            // A wheel the agents' interpreters cannot import would only fail later, inside the step (finding V-7).
            var unfit = read.Where(p => p.Kind == "library" && !kept.Contains(p.Id)).SelectMany(p => pythons.Where(v => !WheelTags.Fits(p.FileName, v))
                .Select(v => $"{p.FileName} (CPython {v} on Windows x64)")).ToList();
            if (unfit.Count > 0)
            {
                throw new CatalogRefusedException("the operation has wheels the agents' interpreters cannot import: take the build for each cataloged CPython on Windows x64, or a pure wheel", unfit);
            }

            var libraries = catalog.Where(e => e.Kind == "library").Select(e => (e.Id, e.Name, e.Version, New: false))
                .Concat(read.Where(p => p.Kind == "library").Select(p => (Id: p.Id, p.Name, p.Version, New: true))).ToList();
            var missing = new SortedSet<string>(StringComparer.Ordinal);
            var edges = new List<(string From, string To)>();
            foreach (var package in read.Where(p => p.Kind == "library"))
            {
                foreach (var requirement in package.Requires)
                {
                    if (!pythons.Any(v => requirement.AppliesTo(Requirement.WindowsEnvironment(v))))
                    {
                        continue;
                    }

                    var match = libraries.Where(l => l.Name == requirement.Name && Satisfies(l.Version, requirement.Specifiers))
                        .OrderByDescending(l => l.New).ThenByDescending(l => PythonVersion.TryParse(l.Version)).FirstOrDefault();
                    if (match.Id is null)
                    {
                        missing.Add($"{requirement.Name}{requirement.Specifiers} (required by {package.Name} {package.Version})");
                    }
                    else
                    {
                        edges.Add((package.Id, match.Id));
                    }
                }
            }

            if (missing.Count > 0)
            {
                throw new CatalogRefusedException("the operation lacks dependencies: include them in the same operation", [.. missing]);
            }

            // The bytes first: a blob without a row is harmless, a row without its blob is not.
            var fresh = read.Where(p => !kept.Contains(p.Id) && !catalog.Any(e => e.Kind == p.Kind && e.Name == p.Name && SameVersion(e.Version, p.Normalized))).ToList();
            foreach (var package in fresh)
            {
                CopyBlob(package.Path, package.Sha256);
            }

            using var tx = PlatformDatabase.BeginShared(connection);
            var now = clock.GetUtcNow();
            foreach (var package in fresh)
            {
                Execute(tx, """
                    INSERT INTO catalog_entries (id, kind, name, version, sha256, license, source_kind, source, approved_by_os_user, approved_at)
                    VALUES (@id, @kind, @name, @version, @sha, @license, @sourceKind, @source, @by, @at);
                    """, ("@id", package.Id), ("@kind", package.Kind), ("@name", package.Name), ("@version", package.Version), ("@sha", package.Sha256),
                    ("@license", (object?)package.License ?? DBNull.Value), ("@sourceKind", package.SourceKind), ("@source", (object?)package.Source ?? DBNull.Value),
                    ("@by", actor.Label), ("@at", now.ToUnixTimeMilliseconds()));
            }

            foreach (var (from, to) in edges.Distinct().Where(e => fresh.Any(p => p.Id == e.From)))
            {
                Execute(tx, "INSERT OR IGNORE INTO catalog_dependencies (entry_id, depends_on_entry_id) VALUES (@from, @to);", ("@from", from), ("@to", to));
            }

            foreach (var package in fresh)
            {
                audit.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "catalog.add", "catalog_entry", package.Id, $"{package.Kind} {package.Name} {package.Version}", null, actor.Source, "allowed", null,
                    new JsonObject
                    {
                        ["kind"] = package.Kind,
                        ["name"] = package.Name,
                        ["version"] = package.Version,
                        ["sha256"] = package.Sha256,
                        ["license"] = package.License,
                        ["source_kind"] = package.SourceKind,
                        ["source"] = package.Source,
                        ["depends_on"] = new JsonArray([.. edges.Where(e => e.From == package.Id).Select(e => (JsonNode)JsonValue.Create(e.To))]),
                    }.ToJsonString()));
            }

            tx.Commit();
            var after = Entries();
            return [.. read.Select(p => after.First(e => e.Kind == p.Kind && e.Name == p.Name && SameVersion(e.Version, p.Normalized)))];
        }
    }

    /// <summary>Removes an entry. Refused while a published step type version or another entry depends on it.</summary>
    /// <returns>False when no such entry exists.</returns>
    /// <exception cref="CatalogRefusedException">Something depends on it; <see cref="CatalogRefusedException.Missing"/>
    /// lists what.</exception>
    public bool Remove(string kind, string name, string version, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        lock (PlatformDatabase.Gate(connection))
        {
            var entry = Entries().FirstOrDefault(e => e.Kind == kind && e.Name == Normalize(kind, name) && SameVersion(e.Version, version));
            if (entry is null)
            {
                return false;
            }

            var users = new List<string>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT t.name || ' ' || v.version FROM step_type_libraries l JOIN step_type_versions v ON v.id = l.step_type_version_id
                    JOIN step_types t ON t.id = v.step_type_id WHERE l.catalog_entry_id = @id
                    UNION SELECT e.name || ' ' || e.version FROM catalog_dependencies d JOIN catalog_entries e ON e.id = d.entry_id WHERE d.depends_on_entry_id = @id
                    ORDER BY 1;
                    """;
                command.Parameters.AddWithValue("@id", entry.Id);
                using var rows = command.ExecuteReader();
                while (rows.Read())
                {
                    users.Add(rows.GetString(0));
                }
            }

            if (users.Count > 0)
            {
                throw new CatalogRefusedException($"{entry.Name} {entry.Version} is in use: step types and libraries depend on it", users);
            }

            using var tx = PlatformDatabase.BeginShared(connection);
            Execute(tx, "DELETE FROM catalog_entries WHERE id = @id;", ("@id", entry.Id));
            audit.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "catalog.remove", "catalog_entry", entry.Id, $"{entry.Kind} {entry.Name} {entry.Version}", null, actor.Source, "allowed", null,
                new JsonObject { ["kind"] = entry.Kind, ["name"] = entry.Name, ["version"] = entry.Version, ["sha256"] = entry.Sha256 }.ToJsonString()));
            tx.Commit();
            return true;
        }
    }

    /// <summary>Imports advisories of the configurable vulnerability base, in the OSV format (P-03, DEC-53), and
    /// records those that affect a cataloged entry. Ecosystem <c>PyPI</c> matches libraries; any other names the
    /// browser or interpreter kind by its name.</summary>
    /// <returns>The advisories recorded now, as <c>advisory entry</c> pairs.</returns>
    /// <exception cref="ArgumentException">A document is not an OSV advisory.</exception>
    public IReadOnlyList<(string AdvisoryId, string EntryId)> ImportVulnerabilities(IReadOnlyList<string> advisories, string source, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(advisories);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(actor);
        var parsed = advisories.Select(OsvAdvisory.Parse).ToList();
        lock (PlatformDatabase.Gate(connection))
        {
            var entries = Entries();
            var found = new List<(string, string)>();
            using var tx = PlatformDatabase.BeginShared(connection);
            var now = clock.GetUtcNow();
            foreach (var advisory in parsed)
            {
                foreach (var entry in entries.Where(advisory.Affects))
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = tx;
                    command.CommandText = """
                        INSERT INTO catalog_vulnerabilities (id, entry_id, advisory_id, severity, summary, source, found_at)
                        VALUES (@id, @entry, @advisory, @severity, @summary, @source, @at) ON CONFLICT (entry_id, advisory_id) DO NOTHING;
                        """;
                    command.Parameters.AddWithValue("@id", Guid.CreateVersion7(now).ToString());
                    command.Parameters.AddWithValue("@entry", entry.Id);
                    command.Parameters.AddWithValue("@advisory", advisory.Id);
                    command.Parameters.AddWithValue("@severity", advisory.Severity);
                    command.Parameters.AddWithValue("@summary", (object?)advisory.Summary ?? DBNull.Value);
                    command.Parameters.AddWithValue("@source", source);
                    command.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
                    if (command.ExecuteNonQuery() > 0)
                    {
                        found.Add((advisory.Id, entry.Id));
                    }
                }
            }

            audit.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "catalog.vulnerabilities_import", "catalog", null, source, null, actor.Source, "allowed", null,
                new JsonObject { ["advisories"] = parsed.Count, ["matches"] = found.Count, ["source"] = source }.ToJsonString()));
            tx.Commit();
            return found;
        }
    }

    /// <summary>Every entry, by kind, name and version.</summary>
    public IReadOnlyList<CatalogEntry> Entries()
    {
        lock (PlatformDatabase.Gate(connection))
        {
            var dependencies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            using (var command = connection.CreateCommand())
            {
                command.Transaction = PlatformDatabase.CurrentTransaction(connection);
                command.CommandText = "SELECT entry_id, depends_on_entry_id FROM catalog_dependencies ORDER BY 1, 2;";
                using var rows = command.ExecuteReader();
                while (rows.Read())
                {
                    (dependencies.TryGetValue(rows.GetString(0), out var list) ? list : dependencies[rows.GetString(0)] = []).Add(rows.GetString(1));
                }
            }

            var vulnerabilities = new Dictionary<string, List<CatalogVulnerability>>(StringComparer.Ordinal);
            using (var command = connection.CreateCommand())
            {
                command.Transaction = PlatformDatabase.CurrentTransaction(connection);
                command.CommandText = "SELECT entry_id, advisory_id, severity, summary, source, found_at FROM catalog_vulnerabilities ORDER BY entry_id, advisory_id;";
                using var rows = command.ExecuteReader();
                while (rows.Read())
                {
                    (vulnerabilities.TryGetValue(rows.GetString(0), out var list) ? list : vulnerabilities[rows.GetString(0)] = [])
                        .Add(new CatalogVulnerability(rows.GetString(1), rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3), rows.GetString(4), DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(5))));
                }
            }

            var entries = new List<CatalogEntry>();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = PlatformDatabase.CurrentTransaction(connection);
                command.CommandText = "SELECT id, kind, name, version, sha256, license, source_kind, source, approved_by_os_user, approved_at FROM catalog_entries ORDER BY kind, name, version;";
                using var rows = command.ExecuteReader();
                while (rows.Read())
                {
                    var id = rows.GetString(0);
                    entries.Add(new CatalogEntry(id, rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4),
                        rows.IsDBNull(5) ? null : rows.GetString(5), rows.GetString(6), rows.IsDBNull(7) ? null : rows.GetString(7),
                        rows.GetString(8), DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(9)),
                        dependencies.TryGetValue(id, out var depends) ? depends : [], vulnerabilities.TryGetValue(id, out var known) ? known : []));
                }
            }

            return entries;
        }
    }

    /// <summary>The libraries as a requirements file with hashes, which <c>pip install --require-hashes</c> and the
    /// local SDK read (RF-024: developers reproduce the environment; RF-005).</summary>
    public string Export()
    {
        var text = new StringBuilder();
        text.Append("# AutomatRPA homologated library catalog (RF-024). Generated; do not edit.\n");
        foreach (var entry in Entries())
        {
            if (entry.Kind == "library")
            {
                text.Append(CultureInfo.InvariantCulture, $"{entry.Name}=={entry.Version} --hash=sha256:{entry.Sha256}\n");
            }
            else
            {
                text.Append(CultureInfo.InvariantCulture, $"# {entry.Kind} {entry.Name} {entry.Version} sha256:{entry.Sha256}\n");
            }
        }

        return text.ToString();
    }

    /// <summary>What a step type manifest needs that the catalog lacks (CA-024.2): its <c>dependencies</c> by exact
    /// version (libraries, and browsers of kind <c>browser</c>, CA-013.4), and its Python interpreter once the catalog holds any interpreter (until then the agents run the
    /// interpreter they are given, P-12). Empty when the catalog has everything.</summary>
    /// <returns>The missing items and the entry ids the manifest depends on.</returns>
    public (IReadOnlyList<string> Missing, IReadOnlyList<string> EntryIds) Check(JsonObject manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var entries = Entries();
        var missing = new List<string>();
        var ids = new List<string>();
        foreach (var dependency in (manifest["dependencies"] as JsonArray ?? []).OfType<JsonObject>())
        {
            // A browser is named with kind browser (RF-013, CA-013.4); a step runs no browser outside the catalog.
            var kind = (string?)dependency["kind"] == "browser" ? "browser" : "library";
            var name = Normalize(kind, (string?)dependency["name"] ?? string.Empty);
            var version = (string?)dependency["version"] ?? string.Empty;
            var entry = entries.FirstOrDefault(e => e.Kind == kind && e.Name == name && SameVersion(e.Version, version));
            if (entry is null)
            {
                missing.Add(kind == "browser" ? $"browser {name} {version}" : $"{name}=={version}");
            }
            else
            {
                ids.Add(entry.Id);
            }
        }

        var runtime = manifest["runtime"] as JsonObject;
        if ((string?)runtime?["language"] == "python" && entries.Any(e => e.Kind == "python"))
        {
            var wanted = (string?)runtime["version"] ?? string.Empty;
            var interpreter = Interpreter(entries, wanted);
            if (interpreter is null)
            {
                missing.Add($"python {wanted}");
            }
            else
            {
                ids.Add(interpreter.Id);
            }
        }

        return (missing, ids);
    }

    /// <summary>The newest cataloged interpreter whose version starts with <paramref name="wanted"/>
    /// (<c>3.12</c> matches <c>3.12.8</c>), or null.</summary>
    public static CatalogEntry? Interpreter(IEnumerable<CatalogEntry> entries, string wanted)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var prefix = (wanted ?? string.Empty).Split('.');
        return entries.Where(e => e.Kind == "python")
            .Where(e => e.Version.Split('.').Take(prefix.Length).SequenceEqual(prefix, StringComparer.Ordinal))
            .OrderByDescending(e => PythonVersion.TryParse(e.Version)).FirstOrDefault();
    }

    /// <summary>Opens the bytes of an entry, checking them against its hash (CA-024.4): a damaged file is never
    /// served.</summary>
    /// <returns>The file, or null when the entry or its bytes are gone.</returns>
    /// <exception cref="CatalogRefusedException">The bytes do not match the hash.</exception>
    public FileStream? Open(string sha256)
    {
        ArgumentNullException.ThrowIfNull(sha256);
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigitLower) || !Entries().Any(e => e.Sha256 == sha256))
        {
            return null;
        }

        var path = BlobPath(sha256);
        if (!File.Exists(path))
        {
            return null;
        }

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexStringLower(SHA256.HashData(stream)) != sha256)
        {
            stream.Dispose();
            throw new CatalogRefusedException($"the stored file of {sha256} does not match its hash: it is not served");
        }

        stream.Position = 0;
        return stream;
    }

    private sealed record ReadPackage(string Id, string Kind, string Name, string Version, string Normalized, string Sha256, string? License,
        string SourceKind, string? Source, string Path, IReadOnlyList<Requirement> Requires, string FileName);

    private ReadPackage Read(CatalogPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (!Kinds.Contains(package.Kind))
        {
            throw new ArgumentException($"the kind is one of {string.Join(", ", Kinds)}", nameof(package));
        }

        if (package.SourceKind is not ("repository" or "local_package"))
        {
            throw new ArgumentException("the source is repository or local_package", nameof(package));
        }

        var info = new FileInfo(package.Path);
        if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
        {
            throw new ArgumentException($"'{package.FileName}' is empty, missing or larger than {MaxFileBytes} bytes", nameof(package));
        }

        string sha;
        using (var stream = info.OpenRead())
        {
            sha = Convert.ToHexStringLower(SHA256.HashData(stream));
        }

        if (package.ExpectedSha256 is { Length: > 0 } expected && !string.Equals(expected, sha, StringComparison.OrdinalIgnoreCase))
        {
            throw new CatalogRefusedException($"'{package.FileName}' has the hash {sha}, not the announced {expected.ToLowerInvariant()}: refused", [package.FileName]);
        }

        string name;
        string version;
        string? license = package.License;
        IReadOnlyList<Requirement> requires = [];
        if (package.Kind == "library")
        {
            if (!package.FileName.EndsWith(".whl", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"'{package.FileName}' is not a wheel: libraries are homologated as wheels", nameof(package));
            }

            WheelMetadata metadata;
            try
            {
                using var stream = info.OpenRead();
                metadata = WheelMetadata.Read(stream);
            }
            catch (FormatException e)
            {
                throw new ArgumentException($"'{package.FileName}': {e.Message}", nameof(package), e);
            }

            if ((package.Name is { } given && Requirement.Normalize(given) != metadata.Name) || (package.Version is { } givenVersion && !SameVersion(givenVersion, metadata.Version)))
            {
                throw new ArgumentException($"'{package.FileName}' is {metadata.Name} {metadata.Version}, not what was given", nameof(package));
            }

            (name, version, requires) = (metadata.Name, metadata.Version, metadata.Requires);
            license ??= metadata.License;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(package.Name) || string.IsNullOrWhiteSpace(package.Version))
            {
                throw new ArgumentException($"an entry of kind {package.Kind} needs its name and version", nameof(package));
            }

            if (!package.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || package.Name.Length > 128
                || !package.Version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') || package.Version.Length > 64)
            {
                throw new ArgumentException("the name or the version has characters outside letters, digits and . - _ +", nameof(package));
            }

            if (package.Kind == "python" && !package.Version.Split('.').All(p => p.Length > 0 && p.All(char.IsAsciiDigit)))
            {
                throw new ArgumentException("an interpreter version is numbers separated by dots, such as 3.12.8", nameof(package));
            }

            (name, version) = (package.Name.ToLowerInvariant(), package.Version);
            ArchiveProblem(info, package.FileName);
        }

        if (string.IsNullOrWhiteSpace(license))
        {
            throw new ArgumentException($"'{package.FileName}' declares no license: give it (RF-024 records the license of every entry)", nameof(package));
        }

        var normalized = PythonVersion.TryParse(version)?.Normalized() ?? version;
        return new ReadPackage(Guid.CreateVersion7(clock.GetUtcNow()).ToString(), package.Kind, name, version, normalized, sha, license.Trim(),
            package.SourceKind, package.Source, package.Path, requires, package.FileName);
    }

    /// <summary>An interpreter or a browser is a ZIP the agent expands with the rules of a step type's files: an
    /// archive with an entry it would refuse, such as a name with backslashes, is refused here, when the catalog
    /// takes it, and not at each dispatch on every agent (RF-013, RF-024; finding V-8 of the Windows validation).
    /// </summary>
    private static void ArchiveProblem(FileInfo info, string fileName)
    {
        try
        {
            // The stream has its own using: when the archive is not a ZIP, its constructor throws and would leave the
            // file open (on Windows, then, nothing can delete it).
            using var stream = info.OpenRead();
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            var refused = zip.Entries.Where(e => !e.FullName.EndsWith('/'))
                .Select(e => (e.FullName, Problem: StepTypeContent.PathProblem(e.FullName)))
                .FirstOrDefault(e => e.Problem is not null);
            if (refused.Problem is not null)
            {
                throw new ArgumentException($"'{fileName}' has an entry the agents refuse, '{refused.FullName}': {refused.Problem}", nameof(info));
            }
        }
        catch (InvalidDataException e)
        {
            throw new ArgumentException($"'{fileName}' is not a ZIP archive", nameof(info), e);
        }
    }

    private static string Normalize(string kind, string name) => kind == "library" ? Requirement.Normalize(name) : name.ToLowerInvariant();

    private static bool SameVersion(string a, string b) =>
        a == b || (PythonVersion.TryParse(a) is { } x && PythonVersion.TryParse(b) is { } y && x.Normalized() == y.Normalized());

    private static bool Satisfies(string version, string specifiers)
    {
        try
        {
            return PythonVersion.TryParse(version)?.Satisfies(specifiers) ?? false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private void CopyBlob(string source, string sha256)
    {
        var path = BlobPath(sha256);
        if (File.Exists(path))
        {
            using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Convert.ToHexStringLower(SHA256.HashData(existing)) == sha256)
            {
                return;
            }
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".new";
        using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var to = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            from.CopyTo(to);
            to.Flush(flushToDisk: true);
        }

        // Hashed again after the copy: the file may have changed since it was read.
        using (var copied = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (Convert.ToHexStringLower(SHA256.HashData(copied)) != sha256)
            {
                copied.Dispose();
                File.Delete(temporary);
                throw new CatalogRefusedException("a package changed while it was being homologated: refused");
            }
        }

        File.Move(temporary, path, overwrite: true);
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
