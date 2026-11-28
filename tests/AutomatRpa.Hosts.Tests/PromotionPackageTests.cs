using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Promotion;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The verification of a signed promotion package (ADR-010, decision 5; RF-027): a package changed in any
/// way after it was signed, signed by a key that is not pinned or was removed, or naming another origin, is refused
/// whole with a stable code (CA-027.2). The fixtures use a throwaway key made by the test.</summary>
public sealed class PromotionPackageTests
{
    private const string Origin = "00000000-0000-7000-8000-00000000fa1e";
    private const string FlowPath = "flow/fake_flow/1.flow.yaml";

    private static readonly byte[] FlowBytes = Encoding.UTF8.GetBytes("schema: automatrpa/flow/v1\nid: fake_flow\nsteps: []\n");

    private readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private Func<string, PinnedKey?> Pinned(bool active = true, string origin = Origin)
    {
        var spki = key.ExportSubjectPublicKeyInfo();
        var id = PromotionPackage.KeyId(spki);
        return keyId => keyId == id ? new PinnedKey(id, spki, origin, active) : null;
    }

    private byte[] Package(Action<JsonObject>? edit = null, params PackageFile[] more)
    {
        var manifest = new JsonObject
        {
            ["formatVersion"] = 1,
            ["packageId"] = "00000000-0000-7000-8000-000000000001",
            ["origin"] = new JsonObject { ["installationId"] = Origin, ["name"] = "Fake Dev" },
            ["flow"] = new JsonObject { ["key"] = "fake_flow", ["version"] = 1, ["path"] = FlowPath },
        };
        edit?.Invoke(manifest);
        return PromotionPackage.Write(manifest, [new PackageFile(FlowPath, FlowBytes), .. more], key).Zip;
    }

    private static string? Code(byte[] zip, Func<string, PinnedKey?> keys, PackageLimits? limits = null) =>
        PromotionPackage.Verify(zip, keys, limits ?? PackageLimits.Default).Refusal?.Code;

    /// <summary>The package's entries rewritten in order, each through <paramref name="change"/> (null drops it),
    /// with <paramref name="extra"/> added before the signature.</summary>
    private static byte[] Rewrite(byte[] zip, Func<string, byte[], byte[]?> change, params (string Name, byte[] Content)[] extra)
    {
        var entries = new List<(string, byte[])>();
        using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
        {
            foreach (var entry in archive.Entries)
            {
                using var stream = entry.Open();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                if (change(entry.FullName, buffer.ToArray()) is { } changed)
                {
                    entries.Add((entry.FullName, changed));
                }
            }
        }

        var signature = entries.FindIndex(e => e.Item1 == PromotionPackage.EnvelopeName);
        entries.InsertRange(signature < 0 ? entries.Count : signature, extra.Select(e => (e.Name, e.Content)));
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
                stream.Write(content);
            }
        }

        return output.ToArray();
    }

    private static JsonObject Envelope(byte[] zip) => JsonNode.Parse(Entry(zip, PromotionPackage.EnvelopeName))!.AsObject();

    private static byte[] Entry(byte[] zip, string name)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        using var stream = archive.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static byte[] WithEnvelope(byte[] zip, Func<JsonObject, string> edit) =>
        Rewrite(zip, (name, content) => name == PromotionPackage.EnvelopeName ? Encoding.UTF8.GetBytes(edit(JsonNode.Parse(content)!.AsObject())) : content);

    [Fact]
    public void CA_027_2_an_intact_package_signed_by_an_active_pinned_key_verifies()
    {
        var zip = Package();
        var (package, refusal) = PromotionPackage.Verify(zip, Pinned(), PackageLimits.Default);
        Assert.Null(refusal);
        Assert.Equal(FlowBytes, package!.Files[FlowPath]);
        Assert.Equal(PromotionPackage.KeyId(key.ExportSubjectPublicKeyInfo()), package.KeyId);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(zip)), package.ZipSha256);
        Assert.Equal("fake_flow", (string?)package.Manifest["flow"]!["key"]);
        // The rewrite of the tests keeps an intact package valid, so each refusal below comes from its one change.
        Assert.Null(Code(Rewrite(zip, (_, content) => content), Pinned()));
    }

    [Fact]
    public void CA_027_2_a_changed_file_a_missing_file_or_an_extra_file_refuses_the_package()
    {
        var zip = Package();
        Assert.Equal("file-hash", Code(Rewrite(zip, (name, content) => name == FlowPath ? [.. content, (byte)'#'] : content), Pinned()));
        Assert.Equal("file-hash", Code(Rewrite(zip, (name, content) => name == FlowPath ? [.. content.Select(b => b == (byte)'[' ? (byte)'{' : b)] : content), Pinned()));
        Assert.Equal("file-missing", Code(Rewrite(zip, (name, content) => name == FlowPath ? null : content), Pinned()));
        Assert.Equal("file-extra", Code(Rewrite(zip, (_, content) => content, ("step-types/fake/1.0.0/files/run.py", "print('x')\n"u8.ToArray())), Pinned()));
    }

    [Fact]
    public void CA_027_2_a_manifest_changed_after_signing_or_a_changed_signature_refuses_the_package()
    {
        var zip = Package();
        // manifest.json edited: the signed payload is the manifest, and the one in the ZIP must be the same bytes.
        Assert.Equal("manifest-mismatch", Code(Rewrite(zip, (name, content) => name == PromotionPackage.ManifestName
            ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(content).Replace("fake_flow", "evil_flow", StringComparison.Ordinal)) : content), Pinned()));
        // The payload edited together with manifest.json, without a new signature.
        var forged = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Entry(zip, PromotionPackage.ManifestName)).Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal));
        var both = Rewrite(zip, (name, content) => name switch
        {
            PromotionPackage.ManifestName => forged,
            PromotionPackage.EnvelopeName => Encoding.UTF8.GetBytes(Envelope(zip).Also(e => e["payload"] = Convert.ToBase64String(forged)).ToJsonString()),
            _ => content,
        });
        Assert.Equal("bad-signature", Code(both, Pinned()));
        // A signature of other bytes, and a signature that is not one.
        var other = Convert.ToBase64String(key.SignData("other"u8, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        Assert.Equal("bad-signature", Code(WithEnvelope(zip, e => e.Also(x => x["signatures"]![0]!["sig"] = other).ToJsonString()), Pinned()));
        Assert.Equal("bad-signature", Code(WithEnvelope(zip, e => e.Also(x => x["signatures"]![0]!["sig"] = "AAAA").ToJsonString()), Pinned()));
    }

    [Fact]
    public void CA_027_2_a_package_of_a_key_not_pinned_removed_or_of_another_origin_is_refused()
    {
        var zip = Package();
        Assert.Equal("unknown-key", Code(zip, _ => null));
        Assert.Equal("removed-key", Code(zip, Pinned(active: false)));
        Assert.Equal("origin-mismatch", Code(zip, Pinned(origin: "00000000-0000-7000-8000-0000000000ff")));
        // Another key, pinned under the id of the signing key, does not verify it.
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = PromotionPackage.KeyId(key.ExportSubjectPublicKeyInfo());
        Assert.Equal("unknown-key", Code(zip, k => k == id ? new PinnedKey(id, stranger.ExportSubjectPublicKeyInfo(), Origin, true) : null));
        // A package signed by the stranger with the key id of the pinned one.
        var signedByStranger = PromotionPackage.Write(new JsonObject
        {
            ["formatVersion"] = 1,
            ["packageId"] = "00000000-0000-7000-8000-000000000002",
            ["origin"] = new JsonObject { ["installationId"] = Origin },
        }, [new PackageFile(FlowPath, FlowBytes)], stranger).Zip;
        Assert.Equal("bad-signature", Code(WithEnvelope(signedByStranger, e => e.Also(x => x["signatures"]![0]!["keyid"] = id).ToJsonString()), Pinned()));
    }

    [Fact]
    public void CA_027_2_an_envelope_that_is_not_strict_json_or_of_another_payload_type_is_refused()
    {
        var zip = Package();
        Assert.Equal("payload-type", Code(WithEnvelope(zip, e => e.Also(x => x["payloadType"] = "application/json").ToJsonString()), Pinned()));
        // A duplicate property, an extra property, a byte order mark, a second signature.
        Assert.Equal("malformed-json", Code(WithEnvelope(zip, e => e.ToJsonString().Replace("{\"payload\"", "{\"payloadType\":\"x\",\"payload\"", StringComparison.Ordinal)), Pinned()));
        Assert.Equal("malformed-json", Code(WithEnvelope(zip, e => e.Also(x => x["alg"] = "none").ToJsonString()), Pinned()));
        Assert.Equal("malformed-json", Code(WithEnvelope(zip, e => "\uFEFF" + e.ToJsonString()), Pinned()));
        Assert.Equal("malformed-json", Code(WithEnvelope(zip, e => e.Also(x => x["signatures"]!.AsArray().Add(x["signatures"]![0]!.DeepClone())).ToJsonString()), Pinned()));
        Assert.Equal("malformed-json", Code(WithEnvelope(zip, e => e.Also(x => x["payload"] = "not base64!").ToJsonString()), Pinned()));
        // A signed manifest of another format version.
        Assert.Equal("malformed-json", Code(Package(m => m["formatVersion"] = 2), Pinned()));
    }

    [Fact]
    public void CA_027_2_a_zip_with_a_bad_structure_an_unsafe_entry_name_or_over_the_limits_is_refused()
    {
        var zip = Package();
        Assert.Equal("structure", Code("not a zip"u8.ToArray(), Pinned()));
        Assert.Equal("structure", Code([.. zip, 0], Pinned()));
        Assert.Equal("structure", Code([.. "junk"u8, .. zip], Pinned()));
        Assert.Equal("structure", Code(Rewrite(zip, (name, content) => name == PromotionPackage.EnvelopeName ? null : content), Pinned()));
        foreach (var name in new[] { "../evil.txt", "flow/../../evil.txt", "/abs.txt", "C:/evil.txt", "flow\\evil.txt", "flow/CON", "flow/evil.", "flow//x" })
        {
            Assert.Equal("entry-name", Code(Rewrite(zip, (_, content) => content, (name, "x"u8.ToArray())), Pinned()));
        }

        Assert.Equal("entry-name", Code(Rewrite(zip, (_, content) => content, (FlowPath.ToUpperInvariant(), FlowBytes)), Pinned()));
        Assert.Equal("limits", Code(zip, Pinned(), PackageLimits.Default with { MaxPackageBytes = 100 }));
        Assert.Equal("limits", Code(zip, Pinned(), PackageLimits.Default with { MaxEntries = 2 }));
        Assert.Equal("limits", Code(zip, Pinned(), PackageLimits.Default with { MaxExpandedBytes = 10 }));
        Assert.Equal("limits", Code(zip, Pinned(), PackageLimits.Default with { MaxManifestBytes = 10 }));
    }

    [Fact]
    public void RF_027_the_package_writer_refuses_unsafe_or_repeated_names()
    {
        Assert.Throws<ArgumentException>(() => Package(null, new PackageFile("../evil", [1])));
        Assert.Throws<ArgumentException>(() => Package(null, new PackageFile(FlowPath, [1])));
        Assert.Throws<ArgumentException>(() => Package(null, new PackageFile(PromotionPackage.ManifestName, [1])));
        Assert.Throws<ArgumentException>(() => Package(m => m["files"] = new JsonArray()));
    }
}

/// <summary>A small helper to change a JSON node inline.</summary>
internal static class JsonTestExtensions
{
    public static T Also<T>(this T node, Action<T> change)
        where T : JsonNode
    {
        change(node);
        return node;
    }
}
