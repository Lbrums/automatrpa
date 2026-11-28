using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AutomatRpa.Core.Promotion;

/// <summary>A file of a promotion package, by its path inside the ZIP.</summary>
/// <param name="Path">Forward slashes, only <c>[A-Za-z0-9._-/]</c>.</param>
/// <param name="Content">The bytes.</param>
public sealed record PackageFile(string Path, byte[] Content);

/// <summary>Why a package was refused (ADR-010, decision 5; CA-027.2): a stable code, as in
/// <c>promotion_packages.refusal_reason</c>, and a message that names no secret.</summary>
/// <param name="Code">For example <c>bad-signature</c> or <c>file-hash</c>.</param>
/// <param name="Message">What failed, in English.</param>
public sealed record PackageRefusal(string Code, string Message);

/// <summary>A key that may have signed a package, as the importing installation knows it.</summary>
/// <param name="KeyId"><c>sha256:</c> and the hex of the SubjectPublicKeyInfo.</param>
/// <param name="PublicKey">The SubjectPublicKeyInfo (DER) of an ECDSA P-256 key.</param>
/// <param name="OriginInstallationId">The installation of the origin the key is pinned to.</param>
/// <param name="Active">False once the key was removed from the origin: its packages are refused.</param>
public sealed record PinnedKey(string KeyId, byte[] PublicKey, string OriginInstallationId, bool Active);

/// <summary>A package whose signature, manifest and files were all verified.</summary>
/// <param name="Manifest">The signed manifest, parsed.</param>
/// <param name="Files">Every file of the content, by path, each checked against the manifest.</param>
/// <param name="KeyId">The key that signed it.</param>
/// <param name="ZipSha256">The SHA-256 of the whole ZIP, for the record of the import.</param>
public sealed record VerifiedPackage(JsonObject Manifest, IReadOnlyDictionary<string, byte[]> Files, string KeyId, string ZipSha256);

/// <summary>The limits of an import (ADR-010, Q-10.7): checked before the ZIP is opened, and again while it is read.</summary>
/// <param name="MaxPackageBytes">The whole ZIP.</param>
/// <param name="MaxEntries">Files in it, manifest and envelope included.</param>
/// <param name="MaxExpandedBytes">The sum of the uncompressed sizes.</param>
/// <param name="MaxManifestBytes">The manifest and the envelope, each.</param>
public sealed record PackageLimits(long MaxPackageBytes, int MaxEntries, long MaxExpandedBytes, int MaxManifestBytes)
{
    /// <summary>100 MB per package (API specification, section 2.1), 10 000 files, 512 MB expanded, 4 MiB manifest.</summary>
    public static PackageLimits Default { get; } = new(100L * 1024 * 1024, 10_000, 512L * 1024 * 1024, 4 * 1024 * 1024);
}

/// <summary>The promotion package between separate installations (ADR-010, decisions 1, 2 and 5): a ZIP with
/// <c>manifest.json</c>, the content files and <c>signature.dsse.json</c>, a DSSE envelope over the exact bytes of
/// the manifest with the <c>payloadType</c> of format version 1, which means ECDSA P-256 with SHA-256; the
/// algorithm never comes from a field of the package. Import treats the package as untrusted until verified, in
/// the order of the ADR: structure and limits before the ZIP library opens it, the signature with a pinned active
/// key, the manifest read only from the signed payload and equal byte for byte to <c>manifest.json</c>, the origin
/// matching the key, and every file listed with its size and hash and nothing more. Any failure refuses the whole
/// package with a stable code.</summary>
public static partial class PromotionPackage
{
    /// <summary>The <c>payloadType</c> of format version 1.</summary>
    public const string PayloadType = "application/vnd.automatrpa.promotion.v1+json";

    /// <summary>The name of the manifest in the ZIP.</summary>
    public const string ManifestName = "manifest.json";

    /// <summary>The name of the envelope in the ZIP.</summary>
    public const string EnvelopeName = "signature.dsse.json";

    private const uint EndOfCentralDirectory = 0x06054b50;
    private const uint CentralDirectoryEntry = 0x02014b50;
    private const uint LocalFileHeader = 0x04034b50;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>The key id of a public key: <c>sha256:</c> and the lowercase hex of its SubjectPublicKeyInfo.</summary>
    public static string KeyId(byte[] subjectPublicKeyInfo)
    {
        ArgumentNullException.ThrowIfNull(subjectPublicKeyInfo);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(subjectPublicKeyInfo));
    }

    /// <summary>The DSSE pre-authentication encoding: <c>DSSEv1 SP LEN(type) SP type SP LEN(body) SP body</c>.</summary>
    public static byte[] PreAuthenticationEncoding(string payloadType, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payloadType);
        ArgumentNullException.ThrowIfNull(payload);
        var type = Encoding.UTF8.GetBytes(payloadType);
        var head = Encoding.ASCII.GetBytes($"DSSEv1 {type.Length} ");
        var middle = Encoding.ASCII.GetBytes($" {payload.Length} ");
        return [.. head, .. type, .. middle, .. payload];
    }

    /// <summary>Whether <paramref name="path"/> is a name a package may hold (ADR-010, decision 5.1); null when it
    /// is, else why not.</summary>
    public static string? PathProblem(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length is 0 or > 255 || !SafePath().IsMatch(path))
        {
            return "a name has 1 to 255 characters of A-Z, a-z, 0-9, '.', '_', '-' and '/'";
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith('.'))
            {
                return "a name has no empty, '.' or '..' segment and no segment ending with a dot";
            }

            var stem = segment.Split('.')[0];
            if (ReservedDeviceNames.Contains(stem))
            {
                return "a name has no Windows device name";
            }
        }

        return null;
    }

    /// <summary>Signs <paramref name="manifest"/> with <paramref name="key"/> and writes the package.</summary>
    /// <param name="manifest">The manifest; its <c>files</c> list is filled here from <paramref name="files"/>.</param>
    /// <param name="files">The content files.</param>
    /// <param name="key">The installation's ECDSA P-256 key.</param>
    /// <returns>The ZIP and the exact bytes of the manifest it signs.</returns>
    /// <exception cref="ArgumentException">A bad or repeated name, or a manifest that already lists files.</exception>
    public static (byte[] Zip, byte[] Manifest, string KeyId) Write(JsonObject manifest, IReadOnlyList<PackageFile> files, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(key);
        if (manifest.ContainsKey("files"))
        {
            throw new ArgumentException("the manifest's file list is written from the files", nameof(manifest));
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestName, EnvelopeName };
        var listed = new JsonArray();
        foreach (var file in files)
        {
            if (PathProblem(file.Path) is { } problem || !names.Add(file.Path))
            {
                throw new ArgumentException($"'{file.Path}': {PathProblem(file.Path) ?? "a name appears once"}", nameof(files));
            }

            listed.Add(new JsonObject { ["path"] = file.Path, ["size"] = file.Content.LongLength, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(file.Content)) });
        }

        manifest["files"] = listed;
        var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var keyId = KeyId(publicKey);
        var signature = key.SignData(PreAuthenticationEncoding(PayloadType, manifestBytes), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var envelope = new JsonObject
        {
            ["payload"] = Convert.ToBase64String(manifestBytes),
            ["payloadType"] = PayloadType,
            ["signatures"] = new JsonArray(new JsonObject { ["keyid"] = keyId, ["sig"] = Convert.ToBase64String(signature) }),
        };

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, ManifestName, manifestBytes);
            foreach (var file in files)
            {
                Add(zip, file.Path, file.Content);
            }

            Add(zip, EnvelopeName, Encoding.UTF8.GetBytes(envelope.ToJsonString()));
        }

        return (buffer.ToArray(), manifestBytes, keyId);
    }

    /// <summary>Verifies a package in the order of ADR-010, decision 5, steps 1 to 3. The RF-027 checks of the
    /// content (step 4) are the caller's.</summary>
    /// <param name="zip">The package as received.</param>
    /// <param name="keys">The pinned key of a key id, or null when it is not pinned.</param>
    /// <param name="limits">The limits of an import.</param>
    /// <returns>The verified package, or why it was refused.</returns>
    public static (VerifiedPackage? Package, PackageRefusal? Refusal) Verify(byte[] zip, Func<string, PinnedKey?> keys, PackageLimits limits)
    {
        ArgumentNullException.ThrowIfNull(zip);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(limits);
        var zipSha256 = Convert.ToHexStringLower(SHA256.HashData(zip));

        // 1. Structure and limits, from the bytes, before the ZIP library sees them.
        if (zip.LongLength > limits.MaxPackageBytes)
        {
            return Refuse("limits", "the package is larger than the limit");
        }

        if (Structure(zip, limits) is { } bad)
        {
            return (null, bad);
        }

        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
            long expanded = 0;
            foreach (var entry in archive.Entries)
            {
                var cap = entry.FullName is ManifestName or EnvelopeName ? limits.MaxManifestBytes : limits.MaxExpandedBytes - expanded;
                if (entry.Length > cap)
                {
                    return Refuse("limits", $"'{entry.FullName}' is larger than the limit");
                }

                using var stream = entry.Open();
                var data = ReadAtMost(stream, entry.Length);
                if (data is null)
                {
                    return Refuse("structure", $"'{entry.FullName}' is longer than its declared size");
                }

                expanded += data.LongLength;
                entries[entry.FullName] = data;
            }
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return Refuse("structure", "the ZIP cannot be read");
        }

        if (!entries.TryGetValue(EnvelopeName, out var envelopeBytes) || !entries.TryGetValue(ManifestName, out var manifestInZip))
        {
            return Refuse("structure", "the package has no manifest or no signature");
        }

        // 2. The envelope, strictly, and the signature with an active pinned key.
        if (Strict(envelopeBytes, ["payload", "payloadType", "signatures"]) is not { } envelope)
        {
            return Refuse("malformed-json", "the envelope is not strict JSON with only payload, payloadType and signatures");
        }

        if ((string?)envelope["payloadType"] != PayloadType)
        {
            return Refuse("payload-type", "the envelope's payloadType is not the one of format version 1");
        }

        if (envelope["signatures"] is not JsonArray { Count: 1 } signatures || signatures[0] is not JsonObject signed
            || signed.Count != 2 || (string?)signed["keyid"] is not { } keyId || (string?)signed["sig"] is not { } sigText
            || Base64(sigText) is not { } signature || (string?)envelope["payload"] is not { } payloadText || Base64(payloadText) is not { } payload)
        {
            return Refuse("malformed-json", "the envelope has one signature with keyid and sig, and a base64 payload");
        }

        if (keys(keyId) is not { } pinned)
        {
            return Refuse("unknown-key", "the package is signed by a key no origin of this installation has");
        }

        if (!pinned.Active)
        {
            return Refuse("removed-key", "the package is signed by a key removed from its origin");
        }

        if (KeyId(pinned.PublicKey) != keyId)
        {
            return Refuse("unknown-key", "the pinned key does not match its id");
        }

        using (var verifier = ECDsa.Create())
        {
            try
            {
                verifier.ImportSubjectPublicKeyInfo(pinned.PublicKey, out _);
            }
            catch (CryptographicException)
            {
                return Refuse("unknown-key", "the pinned key is not an ECDSA P-256 key");
            }

            if (verifier.KeySize != 256
                || !verifier.VerifyData(PreAuthenticationEncoding(PayloadType, payload), signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            {
                return Refuse("bad-signature", "the signature does not verify with the pinned key");
            }
        }

        // 3. The manifest, only from the signed payload; the one in the ZIP must be the same bytes.
        if (!payload.AsSpan().SequenceEqual(manifestInZip))
        {
            return Refuse("manifest-mismatch", "manifest.json is not the signed manifest");
        }

        if (Strict(payload, null) is not { } manifest || manifest["files"] is not JsonArray files || (int?)manifest["formatVersion"] != 1)
        {
            return Refuse("malformed-json", "the signed manifest is not strict JSON of format version 1 with a file list");
        }

        if ((string?)manifest["origin"]?["installationId"] != pinned.OriginInstallationId)
        {
            return Refuse("origin-mismatch", "the manifest names another installation than the origin of the key");
        }

        var content = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var item in files)
        {
            if (item is not JsonObject { Count: 3 } file || (string?)file["path"] is not { } path || file["size"] is not JsonValue sizeValue
                || !sizeValue.TryGetValue<long>(out var size) || (string?)file["sha256"] is not { Length: 64 } sha || PathProblem(path) is not null
                || path is ManifestName or EnvelopeName)
            {
                return Refuse("malformed-json", "each file of the manifest has a valid path, a size and a SHA-256");
            }

            if (!entries.TryGetValue(path, out var bytes) || content.ContainsKey(path))
            {
                return Refuse("file-missing", $"'{path}' is in the manifest and not in the package");
            }

            if (bytes.LongLength != size || Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha)
            {
                return Refuse("file-hash", $"'{path}' is not the file the manifest lists");
            }

            content[path] = bytes;
        }

        if (entries.Keys.FirstOrDefault(name => name is not (ManifestName or EnvelopeName) && !content.ContainsKey(name)) is { } extra)
        {
            return Refuse("file-extra", $"'{extra}' is in the package and not in the manifest");
        }

        return (new VerifiedPackage(manifest, content, keyId, zipSha256), null);
    }

    /// <summary>Checks the bytes of the ZIP (ADR-010, decision 5.1): the end-of-central-directory record exactly at
    /// the end, without comment or ZIP64; nothing before the first entry or between the entries and the directory;
    /// the number of entries, the expanded size and every name within the rules; no directory, link or duplicate.</summary>
    private static PackageRefusal? Structure(byte[] zip, PackageLimits limits)
    {
        if (zip.Length < 22 || BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(zip.Length - 22)) != EndOfCentralDirectory)
        {
            return new PackageRefusal("structure", "the ZIP's end record is not exactly at its end, or it has a comment");
        }

        var end = zip.AsSpan(zip.Length - 22);
        var disk = BinaryPrimitives.ReadUInt16LittleEndian(end[4..]);
        var directoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(end[6..]);
        var entriesOnDisk = BinaryPrimitives.ReadUInt16LittleEndian(end[8..]);
        var entries = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        var directorySize = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        var comment = BinaryPrimitives.ReadUInt16LittleEndian(end[20..]);
        if (comment != 0 || disk != 0 || directoryDisk != 0 || entriesOnDisk != entries || entries == 0xFFFF || directoryOffset == 0xFFFFFFFF || directorySize == 0xFFFFFFFF)
        {
            return new PackageRefusal("structure", "the ZIP has a comment, spans disks or uses ZIP64");
        }

        if (entries > limits.MaxEntries)
        {
            return new PackageRefusal("limits", "the package has more files than the limit");
        }

        if ((long)directoryOffset + directorySize != zip.Length - 22)
        {
            return new PackageRefusal("structure", "the ZIP has data between its entries and its end record");
        }

        if (zip.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(zip) != LocalFileHeader)
        {
            return new PackageRefusal("structure", "the ZIP has data before its first entry");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        long position = directoryOffset;
        long lastLocal = -1;
        for (var i = 0; i < entries; i++)
        {
            if (position + 46 > directoryOffset + directorySize || BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan((int)position)) != CentralDirectoryEntry)
            {
                return new PackageRefusal("structure", "the ZIP's central directory is malformed");
            }

            var record = zip.AsSpan((int)position);
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(record[8..]);
            var compressed = BinaryPrimitives.ReadUInt32LittleEndian(record[20..]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(record[24..]);
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(record[28..]);
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(record[30..]);
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(record[32..]);
            var external = BinaryPrimitives.ReadUInt32LittleEndian(record[38..]);
            var local = BinaryPrimitives.ReadUInt32LittleEndian(record[42..]);
            if (position + 46 + nameLength + extraLength + commentLength > directoryOffset + directorySize)
            {
                return new PackageRefusal("structure", "the ZIP's central directory is malformed");
            }

            if (compressed == 0xFFFFFFFF || size == 0xFFFFFFFF || local == 0xFFFFFFFF || (flags & 0x1) != 0 || commentLength != 0)
            {
                return new PackageRefusal("structure", "an entry is encrypted, has a comment or uses ZIP64");
            }

            if (local <= lastLocal || local >= directoryOffset)
            {
                return new PackageRefusal("structure", "the entries of the ZIP are out of order");
            }

            lastLocal = local;
            var name = Encoding.UTF8.GetString(record.Slice(46, nameLength));
            // A directory, or a Unix mode that is not a regular file (a link), is refused.
            var mode = external >> 16;
            if (name.EndsWith('/') || (mode != 0 && (mode & 0xF000) != 0x8000) || (external & 0x10) != 0)
            {
                return new PackageRefusal("entry-name", $"'{Printable(name)}' is a directory or a link");
            }

            if (PathProblem(name) is { } problem)
            {
                return new PackageRefusal("entry-name", $"'{Printable(name)}': {problem}");
            }

            if (!names.Add(name))
            {
                return new PackageRefusal("entry-name", $"'{name}' appears twice, compared without case");
            }

            expanded += size;
            if (expanded > limits.MaxExpandedBytes)
            {
                return new PackageRefusal("limits", "the package expands to more than the limit");
            }

            position += 46 + nameLength + extraLength + commentLength;
        }

        return position == directoryOffset + directorySize ? null : new PackageRefusal("structure", "the ZIP's central directory is malformed");
    }

    /// <summary>A JSON object read strictly: no BOM, no duplicate member and, with <paramref name="members"/>, no
    /// member other than those; null otherwise.</summary>
    private static JsonObject? Strict(byte[] bytes, string[]? members)
    {
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
            if (JsonNode.Parse(document.RootElement.GetRawText()) is not JsonObject json)
            {
                return null;
            }

            return members is null || json.All(m => members.Contains(m.Key)) ? json : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Base64 without whitespace or other characters, or null.</summary>
    private static byte[]? Base64(string text)
    {
        if (!StrictBase64().IsMatch(text))
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>At most <paramref name="declared"/> bytes of <paramref name="stream"/>; null when it has more.</summary>
    private static byte[]? ReadAtMost(Stream stream, long declared)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > declared)
            {
                return null;
            }
        }

        return buffer.Length == declared ? buffer.ToArray() : null;
    }

    private static void Add(ZipArchive zip, string name, byte[] content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var stream = entry.Open();
        stream.Write(content);
    }

    private static string Printable(string name) => new([.. name.Take(80).Select(c => char.IsControl(c) ? '?' : c)]);

    private static (VerifiedPackage?, PackageRefusal?) Refuse(string code, string message) => (null, new PackageRefusal(code, message));

    [GeneratedRegex("^[A-Za-z0-9._/-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafePath();

    [GeneratedRegex("^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$", RegexOptions.CultureInvariant)]
    private static partial Regex StrictBase64();
}
