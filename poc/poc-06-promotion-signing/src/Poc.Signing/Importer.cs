using System.Buffers.Binary;
using System.Text;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Poc.Signing;

/// <summary>ADR-010 decision item 5: the package is untrusted until verified, in this order:
/// (1) limits and entry names, (2) envelope signature with a pinned active key and the expected payloadType,
/// (3) only then the manifest, every file against it, nothing extra, (4) the RF-027 checks. Any failure refuses
/// the whole package with a reason, written to the audit trail (CA-027.2). A known package id creates no version.</summary>
public static class Importer
{
    public sealed record Result(bool Accepted, string Reason, string Detail, bool VersionCreated, string? PackageId, string? ContentHash, string? SignedBy, string? Origin, string ZipSha256, Dictionary<string, double> PhaseMs);

    public static Result Import(Installation inst, string zipPath)
    {
        var phases = new Dictionary<string, double>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string zipSha = "";
        Manifest? m = null;
        string? signer = null, originName = null;
        try
        {
            if (inst.C.Mode != "production") throw new PackageException("import-refused", "only a production installation imports packages");
            var limits = inst.C.Limits;
            var len = new FileInfo(zipPath).Length;
            if (len > limits.MaxPackageBytes) throw new PackageException("too-large", $"{len} bytes > {limits.MaxPackageBytes}");
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            zipSha = Convert.ToHexStringLower(SHA256.HashData(fs));
            phases["zipHash"] = Lap(sw);

            // (1) Structure before ZipArchive builds its entry list: one EOCD at the very end, no ZIP64, no
            // multi-disk, no prepended or trailing data, entry count within the limit.
            PrecheckEocd(fs, len, limits);
            fs.Position = 0;
            ZipArchive zip;
            try { zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true); }
            catch (InvalidDataException e) { throw new PackageException("malformed-zip", e.Message); }
            using var _ = zip;
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            var folded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long declared = 0;
            foreach (var e in zip.Entries)
            {
                if (e.FullName.EndsWith('/')) throw new PackageException("bad-entry-name", $"{Paths.Show(e.FullName)}: directory entry");
                Paths.Check(e.FullName, limits);
                var mode = (e.ExternalAttributes >> 16) & 0xF000;
                if (mode == 0xA000) throw new PackageException("link-entry", $"{Paths.Show(e.FullName)}: symbolic link");
                if (mode != 0 && mode != 0x8000) throw new PackageException("link-entry", $"{Paths.Show(e.FullName)}: not a regular file");
                if (!folded.Add(e.FullName)) throw new PackageException("duplicate-entry", $"{Paths.Show(e.FullName)} (names compared without case, as on Windows)");
                entries[e.FullName] = e;
                declared += e.Length;
                if (declared > limits.MaxUncompressedBytes) throw new PackageException("content-too-large", $"uncompressed size over {limits.MaxUncompressedBytes}");
            }
            if (!entries.TryGetValue(Paths.SignatureEntry, out var sigEntry)) throw new PackageException("missing-signature", Paths.SignatureEntry);
            if (!entries.TryGetValue(Paths.ManifestEntry, out var manEntry)) throw new PackageException("bad-manifest", $"{Paths.ManifestEntry} missing");
            phases["structure"] = Lap(sw);

            // (2) Signature. The algorithm and key come from the pinned origin, never from the envelope.
            Dsse.Envelope env;
            try { env = Dsse.Parse(ReadBounded(sigEntry, Dsse.MaxEnvelopeBytes)); }
            catch (FormatException e) { throw new PackageException("bad-envelope", e.Message); }
            catch (System.Text.Json.JsonException e) { throw new PackageException("bad-envelope", e.Message); }
            catch (DecoderFallbackException) { throw new PackageException("bad-envelope", "invalid UTF-8"); }
            if (env.PayloadType != Dsse.PayloadType) throw new PackageException("wrong-payload-type", Paths.Show(env.PayloadType));
            string? refusal = null;
            Installation.Origin? origin = null;
            foreach (var s in env.Signatures)
            {
                var found = inst.FindKey(s.KeyId);
                if (found is null) { refusal ??= "unknown-key"; continue; }
                var (o, k) = found.Value;
                if (k.Status != "active") { refusal = refusal == "bad-signature" ? refusal : "removed-key"; continue; }
                if (Dsse.Verify(Convert.FromBase64String(k.SpkiBase64), env.PayloadType, env.Payload, s.Sig)) { origin = o; signer = k.KeyId; break; }
                refusal = "bad-signature";
            }
            if (origin is null) throw new PackageException(refusal!, string.Join(", ", env.Signatures.Select(s => Paths.Show(s.KeyId))));
            originName = origin.Name;
            phases["signature"] = Lap(sw);

            // (3) The signed payload is the manifest; the readable copy in the ZIP must be byte-identical.
            var manBytes = ReadBounded(manEntry, limits.MaxManifestBytes);
            if (!manBytes.AsSpan().SequenceEqual(env.Payload)) throw new PackageException("manifest-mismatch", "manifest.json differs from the signed payload");
            try { m = Manifest.Parse(env.Payload, limits); }
            catch (FormatException e) { throw new PackageException("bad-manifest", e.Message); }
            catch (System.Text.Json.JsonException e) { throw new PackageException("bad-manifest", e.Message); }
            catch (DecoderFallbackException) { throw new PackageException("bad-manifest", "invalid UTF-8"); }
            if (m.OriginInstallationId != origin.InstallationId)
                throw new PackageException("origin-mismatch", $"manifest says installation {Paths.Show(m.OriginInstallationId)}, key belongs to origin '{origin.Name}'");
            var listed = m.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            foreach (var name in entries.Keys)
                if (!Paths.IsReserved(name) && !listed.ContainsKey(name)) throw new PackageException("unlisted-file", Paths.Show(name));
            foreach (var f in m.Files)
            {
                if (!entries.TryGetValue(f.Path, out var e)) throw new PackageException("missing-file", f.Path);
                if (e.Length != f.Size) throw new PackageException("file-hash-mismatch", $"{f.Path}: size {e.Length} != {f.Size}");
                if (HashBounded(e, f.Size) != f.Sha256) throw new PackageException("file-hash-mismatch", f.Path);
            }
            if (Manifest.ComputeContentHash(m.Files) != m.ContentHash) throw new PackageException("content-hash-mismatch", m.ContentHash);
            if (!listed.ContainsKey(m.FlowPath)) throw new PackageException("bad-manifest", $"flow file {m.FlowPath} not in the package");
            foreach (var st in m.StepTypes)
                if (!m.Files.Any(f => f.Path.StartsWith(st.Path + "/", StringComparison.Ordinal))) throw new PackageException("bad-manifest", $"step type {st.Id} has no files");
            phases["files"] = Lap(sw);

            // (4) RF-027: libraries with the same hash in the production catalog, credentials and connections
            // registered, contract supported.
            foreach (var l in m.Libraries)
            {
                var c = inst.C.Catalog.FirstOrDefault(x => x.Name == l.Name && x.Version == l.Version) ?? throw new PackageException("library-not-in-catalog", $"{l.Name}=={l.Version}");
                if (c.Sha256 != l.Sha256) throw new PackageException("library-hash-mismatch", $"{l.Name}=={l.Version}");
            }
            foreach (var c in m.Credentials) if (!inst.C.Credentials.Contains(c)) throw new PackageException("credential-not-registered", Paths.Show(c));
            foreach (var c in m.Connections) if (!inst.C.Connections.Contains(c)) throw new PackageException("connection-not-registered", Paths.Show(c));
            foreach (var st in m.StepTypes) if (!inst.C.StepContracts.Contains(st.Contract)) throw new PackageException("contract-unsupported", $"{st.Id}: {Paths.Show(st.Contract)}");

            // Repetition: the same package id (or the same content for the same flow version) creates no version.
            var byId = inst.C.Versions.FirstOrDefault(v => v.PackageId == m.PackageId);
            if (byId is not null)
            {
                if (byId.ContentHash != m.ContentHash) throw new PackageException("package-id-conflict", m.PackageId);
                return Done(true, "already-imported", $"{m.FlowId}@{m.FlowVersion}", false);
            }
            var sameVersion = inst.C.Versions.FirstOrDefault(v => v.FlowId == m.FlowId && v.FlowVersion == m.FlowVersion);
            if (sameVersion is not null)
            {
                if (sameVersion.ContentHash != m.ContentHash) throw new PackageException("version-conflict", $"{m.FlowId}@{m.FlowVersion} already imported with other content");
                return Done(true, "already-imported", $"{m.FlowId}@{m.FlowVersion} (same content, package {sameVersion.PackageId})", false);
            }
            inst.C.Versions.Add(new Installation.ImportedVersion(m.PackageId, m.FlowId, m.FlowVersion, m.ContentHash, origin.Name, signer!, DateTime.UtcNow));
            inst.Save();
            phases["checks"] = Lap(sw);
            return Done(true, "imported", $"{m.FlowId}@{m.FlowVersion} available, waiting for approval (DEC-27)", true);
        }
        catch (PackageException e) { return Done(false, e.Reason, e.Detail, false); }
        catch (InvalidDataException e) { return Done(false, "malformed-zip", e.Message, false); }
        catch (IOException e) { return Done(false, "malformed-zip", e.Message, false); }

        Result Done(bool ok, string reason, string detail, bool created)
        {
            var r = new Result(ok, reason, detail, created, m?.PackageId, m?.ContentHash, signer, originName, zipSha, phases);
            inst.Audit(ok ? "package-import-accepted" : "package-import-refused", new { reason, detail, r.PackageId, r.ContentHash, signedBy = signer, origin = originName, zipSha256 = zipSha, versionCreated = created });
            return r;
        }
    }

    static double Lap(System.Diagnostics.Stopwatch sw) { var t = sw.Elapsed.TotalMilliseconds; sw.Restart(); return t; }

    static void PrecheckEocd(FileStream fs, long len, ImportLimits limits)
    {
        if (len < 22) throw new PackageException("malformed-zip", "too short");
        Span<byte> eocd = stackalloc byte[22];
        fs.Position = len - 22;
        fs.ReadExactly(eocd);
        // A comment is not allowed, so the record must be exactly the last 22 bytes.
        if (BinaryPrimitives.ReadUInt32LittleEndian(eocd) != 0x06054b50) throw new PackageException("malformed-zip", "end of central directory not at the end (comment, trailing data or not a ZIP)");
        var disk = BinaryPrimitives.ReadUInt16LittleEndian(eocd[4..]);
        var cdDisk = BinaryPrimitives.ReadUInt16LittleEndian(eocd[6..]);
        var onDisk = BinaryPrimitives.ReadUInt16LittleEndian(eocd[8..]);
        var total = BinaryPrimitives.ReadUInt16LittleEndian(eocd[10..]);
        var cdSize = BinaryPrimitives.ReadUInt32LittleEndian(eocd[12..]);
        var cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(eocd[16..]);
        if (disk != 0 || cdDisk != 0 || onDisk != total) throw new PackageException("malformed-zip", "multi-disk archive");
        if (total == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF) throw new PackageException("malformed-zip", "ZIP64 not accepted");
        if (total > limits.MaxFiles + 2) throw new PackageException("too-many-entries", $"{total} entries > {limits.MaxFiles} files + 2");
        if ((long)cdOffset + cdSize != len - 22) throw new PackageException("malformed-zip", "central directory does not end at the EOCD");
        // Rough bound: a central directory header is 46 bytes plus the name (<= MaxPathLength), no extra field needed.
        if (cdSize > (long)total * (46 + limits.MaxPathLength + 64)) throw new PackageException("malformed-zip", "central directory larger than its entries justify");
    }

    static byte[] ReadBounded(ZipArchiveEntry e, long max)
    {
        if (e.Length > max) throw new PackageException("content-too-large", $"{e.FullName}: {e.Length} > {max}");
        using var s = e.Open();
        using var ms = new MemoryStream((int)e.Length);
        var buf = new byte[81920];
        int n;
        while ((n = s.Read(buf)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > e.Length) throw new PackageException("malformed-zip", $"{e.FullName}: more data than declared");
        }
        return ms.ToArray();
    }

    static string HashBounded(ZipArchiveEntry e, long size)
    {
        using var s = e.Open();
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[81920];
        long read = 0;
        int n;
        while ((n = s.Read(buf)) > 0)
        {
            read += n;
            if (read > size) throw new PackageException("malformed-zip", $"{e.FullName}: more data than declared");
            h.AppendData(buf, 0, n);
        }
        if (read != size) throw new PackageException("file-hash-mismatch", $"{e.FullName}: {read} bytes read, {size} declared");
        return Convert.ToHexStringLower(h.GetHashAndReset());
    }
}
