using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Poc.Signing;

public sealed class PackageException(string reason, string detail) : Exception($"{reason}: {detail}")
{
    public string Reason { get; } = reason;
    public string Detail { get; } = detail;
}

public sealed record ManifestFile(string Path, string Sha256, long Size);
public sealed record StepTypeRef(string Id, string Version, string Contract, string Path);
public sealed record Manifest(
    string Format, string PackageId, string OriginInstallationId, string OriginName, string ExportedBy, string ExportedAtUtc,
    string FlowId, string FlowVersion, string FlowPath, IReadOnlyList<StepTypeRef> StepTypes,
    IReadOnlyList<Installation.Library> Libraries, IReadOnlyList<string> Credentials, IReadOnlyList<string> Connections,
    IReadOnlyList<ManifestFile> Files, string ContentHash)
{
    public const string FormatV1 = "automatrpa/promotion/v1";

    /// <summary>CA-027.4 content hash: SHA-256 over "sha256hex  path\n" lines sorted by path (ordinal), i.e.
    /// what `sha256sum` prints, so an external tool can recompute it.</summary>
    public static string ComputeContentHash(IEnumerable<ManifestFile> files)
    {
        var sb = new StringBuilder();
        foreach (var f in files.OrderBy(f => f.Path, StringComparer.Ordinal)) sb.Append(f.Sha256).Append("  ").Append(f.Path).Append('\n');
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public byte[] ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("format", Format);
            w.WriteString("packageId", PackageId);
            w.WriteStartObject("origin"); w.WriteString("installationId", OriginInstallationId); w.WriteString("name", OriginName); w.WriteEndObject();
            w.WriteString("exportedBy", ExportedBy);
            w.WriteString("exportedAtUtc", ExportedAtUtc);
            w.WriteStartObject("flow"); w.WriteString("id", FlowId); w.WriteString("version", FlowVersion); w.WriteString("path", FlowPath); w.WriteEndObject();
            w.WriteStartArray("stepTypes");
            foreach (var s in StepTypes) { w.WriteStartObject(); w.WriteString("id", s.Id); w.WriteString("version", s.Version); w.WriteString("contract", s.Contract); w.WriteString("path", s.Path); w.WriteEndObject(); }
            w.WriteEndArray();
            w.WriteStartArray("libraries");
            foreach (var l in Libraries) { w.WriteStartObject(); w.WriteString("name", l.Name); w.WriteString("version", l.Version); w.WriteString("sha256", l.Sha256); w.WriteEndObject(); }
            w.WriteEndArray();
            w.WriteStartArray("credentials"); foreach (var c in Credentials) w.WriteStringValue(c); w.WriteEndArray();
            w.WriteStartArray("connections"); foreach (var c in Connections) w.WriteStringValue(c); w.WriteEndArray();
            w.WriteStartArray("files");
            foreach (var f in Files) { w.WriteStartObject(); w.WriteString("path", f.Path); w.WriteString("sha256", f.Sha256); w.WriteNumber("size", f.Size); w.WriteEndObject(); }
            w.WriteEndArray();
            w.WriteString("contentHash", ContentHash);
            w.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    /// <summary>Strict parse of the signed payload: only known members, no duplicates, valid paths, hex hashes.</summary>
    public static Manifest Parse(byte[] json, ImportLimits limits)
    {
        using var doc = StrictJson.Parse(json);
        var r = doc.RootElement;
        StrictJson.OnlyMembers(r, "format", "packageId", "origin", "exportedBy", "exportedAtUtc", "flow", "stepTypes", "libraries", "credentials", "connections", "files", "contentHash");
        if (StrictJson.Str(r, "format") != FormatV1) throw new FormatException("format: unsupported version");
        var packageId = StrictJson.Str(r, "packageId");
        if (!Guid.TryParseExact(packageId, "D", out _)) throw new FormatException("packageId: uuid expected");
        var origin = StrictJson.Obj(r, "origin"); StrictJson.OnlyMembers(origin, "installationId", "name");
        var flow = StrictJson.Obj(r, "flow"); StrictJson.OnlyMembers(flow, "id", "version", "path");
        var steps = StrictJson.Arr(r, "stepTypes").EnumerateArray().Select(s =>
        {
            StrictJson.OnlyMembers(s, "id", "version", "contract", "path");
            return new StepTypeRef(StrictJson.Str(s, "id", 128), StrictJson.Str(s, "version", 64), StrictJson.Str(s, "contract", 128), Paths.Check(StrictJson.Str(s, "path"), limits));
        }).ToList();
        var libs = StrictJson.Arr(r, "libraries").EnumerateArray().Select(l =>
        {
            StrictJson.OnlyMembers(l, "name", "version", "sha256");
            return new Installation.Library(StrictJson.Str(l, "name", 128), StrictJson.Str(l, "version", 64), Hex(StrictJson.Str(l, "sha256")));
        }).ToList();
        List<string> Names(string n) => StrictJson.Arr(r, n).EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : throw new FormatException($"{n}: strings expected")).ToList();
        var filesArr = StrictJson.Arr(r, "files");
        if (filesArr.GetArrayLength() > limits.MaxFiles) throw new FormatException("files: over the limit");
        var files = filesArr.EnumerateArray().Select(f =>
        {
            StrictJson.OnlyMembers(f, "path", "sha256", "size");
            return new ManifestFile(Paths.Check(StrictJson.Str(f, "path"), limits), Hex(StrictJson.Str(f, "sha256")), StrictJson.Long(f, "size"));
        }).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files) if (!seen.Add(f.Path) || Paths.IsReserved(f.Path)) throw new FormatException($"files: duplicate or reserved path {f.Path}");
        return new Manifest(FormatV1, packageId, StrictJson.Str(origin, "installationId"), StrictJson.Str(origin, "name"),
            StrictJson.Str(r, "exportedBy"), StrictJson.Str(r, "exportedAtUtc"),
            StrictJson.Str(flow, "id", 128), StrictJson.Str(flow, "version", 64), Paths.Check(StrictJson.Str(flow, "path"), limits),
            steps, libs, Names("credentials"), Names("connections"), files, StrictJson.Str(r, "contentHash"));

        static string Hex(string s) => s.Length == 64 && s.All(char.IsAsciiHexDigitLower) ? s : throw new FormatException("sha256: 64 lowercase hex digits expected");
    }
}

/// <summary>Entry-name rules, the same for the ZIP and the manifest: relative, '/'-separated, a conservative
/// ASCII alphabet, no '.'/'..'/empty segments, nothing Windows would rewrite or treat as a device.</summary>
public static class Paths
{
    public const string ManifestEntry = "manifest.json";
    public const string SignatureEntry = "signature.dsse.json";
    static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
        { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

    public static bool IsReserved(string p) => p.Equals(ManifestEntry, StringComparison.OrdinalIgnoreCase) || p.Equals(SignatureEntry, StringComparison.OrdinalIgnoreCase);

    public static string Check(string p, ImportLimits limits)
    {
        string? why = null;
        if (p.Length == 0 || p.Length > limits.MaxPathLength) why = "length";
        else if (p.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/'))) why = "character outside [A-Za-z0-9._-/]";
        else
            foreach (var seg in p.Split('/'))
            {
                if (seg.Length == 0) { why = "absolute path or empty segment"; break; }
                if (seg is "." or "..") { why = "dot segment"; break; }
                if (seg.EndsWith('.')) { why = "segment ending in '.'"; break; }
                var stem = seg.Split('.')[0];
                if (Devices.Contains(stem)) { why = "Windows device name"; break; }
            }
        return why is null ? p : throw new PackageException("bad-entry-name", $"{Show(p)}: {why}");
    }

    /// <summary>Renders an untrusted name for a message: printable ASCII only, truncated (T-09).</summary>
    public static string Show(string s) => new string(s.Take(120).Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
}

/// <summary>The source of an export: a directory with project.json (flow, step types, library, credential and
/// connection names) and the content files.</summary>
public sealed record ProjectSpec(ProjectSpec.FlowRef Flow, List<StepTypeRef> StepTypes, List<ProjectSpec.LibRef> Libraries, List<string> Credentials, List<string> Connections)
{
    public sealed record FlowRef(string Id, string Version, string Path);
    public sealed record LibRef(string Name, string Version);
    public static ProjectSpec Load(string dir) => JsonSerializer.Deserialize<ProjectSpec>(File.ReadAllBytes(Path.Combine(dir, "project.json")), Installation.Json)!;
}

public static class Exporter
{
    public sealed record Result(string PackageId, string ContentHash, int Files, long ContentBytes, string KeyId, double HashMs, double SignMs, double ZipMs);

    public static Result Export(Installation inst, ISigningKey key, string srcDir, string outZip, CompressionLevel level = CompressionLevel.Optimal)
    {
        if (inst.C.Mode == "production") throw new PackageException("export-refused", "a production installation does not export");
        var spec = ProjectSpec.Load(srcDir);
        var limits = inst.C.Limits;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var paths = Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(srcDir, f).Replace('\\', '/'))
            .Where(p => p != "project.json")
            .OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (paths.Count > limits.MaxFiles) throw new PackageException("too-many-entries", $"{paths.Count} files");
        var vault = inst.FakeVault();
        var needles = vault.Where(kv => kv.Value.Length >= 8)
            .SelectMany(kv => new[] { (kv.Key, Encoding.UTF8.GetBytes(kv.Value)), (kv.Key, Encoding.Unicode.GetBytes(kv.Value)) }).ToList();
        var files = new List<ManifestFile>();
        long total = 0;
        foreach (var p in paths)
        {
            Paths.Check(p, limits);
            if (Paths.IsReserved(p)) throw new PackageException("bad-entry-name", $"{p}: reserved name");
            var bytes = File.ReadAllBytes(Path.Combine(srcDir, p));
            // RF-011: no secret value may leave in a package. Message names the file and the credential, never the value.
            foreach (var (cred, needle) in needles)
                if (bytes.AsSpan().IndexOf(needle) >= 0) throw new PackageException("secret-in-content", $"{p} contains the value of credential '{cred}'");
            files.Add(new ManifestFile(p, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.LongLength));
            total += bytes.LongLength;
        }
        if (!paths.Contains(spec.Flow.Path)) throw new PackageException("bad-manifest", $"flow file {spec.Flow.Path} missing");
        var libs = spec.Libraries.Select(l => inst.C.Catalog.FirstOrDefault(c => c.Name == l.Name && c.Version == l.Version)
            ?? throw new PackageException("library-not-in-catalog", $"{l.Name}=={l.Version}")).ToList();
        foreach (var c in spec.Credentials) if (!inst.C.Credentials.Contains(c)) throw new PackageException("credential-not-registered", c);
        foreach (var c in spec.Connections) if (!inst.C.Connections.Contains(c)) throw new PackageException("connection-not-registered", c);
        var hashMs = sw.Elapsed.TotalMilliseconds;

        var manifest = new Manifest(Manifest.FormatV1, Guid.NewGuid().ToString(), inst.C.InstallationId, inst.C.Name, Environment.UserName,
            DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), spec.Flow.Id, spec.Flow.Version, spec.Flow.Path, spec.StepTypes, libs,
            spec.Credentials, spec.Connections, files, Manifest.ComputeContentHash(files));
        var manifestBytes = manifest.ToJson();
        sw.Restart();
        var envelope = Dsse.Sign(key, Dsse.PayloadType, manifestBytes);
        var signMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var tmp = outZip + ".tmp";
        using (var fs = File.Create(tmp))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Add(string name, byte[] data, CompressionLevel l) { using var s = zip.CreateEntry(name, l).Open(); s.Write(data); }
            Add(Paths.ManifestEntry, manifestBytes, CompressionLevel.Optimal);
            Add(Paths.SignatureEntry, envelope, CompressionLevel.Optimal);
            foreach (var f in files) Add(f.Path, File.ReadAllBytes(Path.Combine(srcDir, f.Path)), level);
        }
        File.Move(tmp, outZip, true);
        var zipMs = sw.Elapsed.TotalMilliseconds;
        inst.Audit("package-exported", new { manifest.PackageId, flow = $"{manifest.FlowId}@{manifest.FlowVersion}", manifest.ContentHash, keyId = key.KeyId, file = Path.GetFileName(outZip) });
        return new Result(manifest.PackageId, manifest.ContentHash, files.Count, total, key.KeyId, hashMs, signMs, zipMs);
    }
}
