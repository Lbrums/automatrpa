using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Poc.Signing;

/// <summary>DSSE v1 envelope (https://github.com/secure-systems-lab/dsse): the signature covers
/// PAE(payloadType, payload), i.e. the exact payload bytes, so no JSON canonicalization is needed.</summary>
public static class Dsse
{
    public const string PayloadType = "application/vnd.automatrpa.promotion.v1+json";
    public const int MaxSignatures = 4;
    // Base64 of the largest manifest allowed (ImportLimits.MaxManifestBytes) plus room for signatures.
    public const int MaxEnvelopeBytes = 12 * 1024 * 1024;

    /// <summary>Pre-Authentication Encoding: "DSSEv1" SP LEN(type) SP type SP LEN(body) SP body, lengths in ASCII decimal bytes.</summary>
    public static byte[] Pae(string payloadType, ReadOnlySpan<byte> payload)
    {
        var type = Encoding.UTF8.GetBytes(payloadType);
        var head = Encoding.ASCII.GetBytes($"DSSEv1 {type.Length} ");
        var mid = Encoding.ASCII.GetBytes($" {payload.Length} ");
        var pae = new byte[head.Length + type.Length + mid.Length + payload.Length];
        head.CopyTo(pae, 0);
        type.CopyTo(pae, head.Length);
        mid.CopyTo(pae, head.Length + type.Length);
        payload.CopyTo(pae.AsSpan(head.Length + type.Length + mid.Length));
        return pae;
    }

    public static byte[] Sign(ISigningKey key, string payloadType, byte[] payload)
    {
        var sig = key.Sign(Pae(payloadType, payload));
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("payloadType", payloadType);
            w.WriteString("payload", Convert.ToBase64String(payload));
            w.WriteStartArray("signatures");
            w.WriteStartObject();
            w.WriteString("keyid", key.KeyId);
            w.WriteString("sig", Convert.ToBase64String(sig));
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    public sealed record Signature(string KeyId, byte[] Sig);
    public sealed record Envelope(string PayloadType, byte[] Payload, IReadOnlyList<Signature> Signatures);

    /// <summary>Strict parse: exactly the three DSSE members, no duplicates, standard base64, 1..4 signatures.</summary>
    public static Envelope Parse(ReadOnlySpan<byte> json)
    {
        using var doc = StrictJson.Parse(json);
        var root = doc.RootElement;
        StrictJson.OnlyMembers(root, "payloadType", "payload", "signatures");
        var type = StrictJson.Str(root, "payloadType");
        var payload = StrictJson.Base64(root, "payload");
        var sigs = new List<Signature>();
        var arr = StrictJson.Arr(root, "signatures");
        if (arr.GetArrayLength() is 0 or > MaxSignatures) throw new FormatException($"signatures: 1 to {MaxSignatures} expected");
        foreach (var s in arr.EnumerateArray())
        {
            StrictJson.OnlyMembers(s, "keyid", "sig");
            sigs.Add(new Signature(StrictJson.Str(s, "keyid"), StrictJson.Base64(s, "sig")));
        }
        return new Envelope(type, payload, sigs);
    }

    /// <summary>Verifies with a pinned public key. The algorithm comes from the key (its SubjectPublicKeyInfo), never from the envelope.</summary>
    public static bool Verify(byte[] spki, string payloadType, byte[] payload, byte[] sig)
    {
        using var ec = ECDsa.Create();
        ec.ImportSubjectPublicKeyInfo(spki, out _);
        if (ec.KeySize != 256) return false;   // v1 format: P-256 only
        return ec.VerifyData(Pae(payloadType, payload), sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }
}

/// <summary>JSON read with duplicate members refused (.NET 10 AllowDuplicateProperties = false): two parsers
/// must never disagree on what a signed document says.</summary>
public static class StrictJson
{
    static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 16, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false };

    public static JsonDocument Parse(ReadOnlySpan<byte> utf8)
    {
        // Strict UTF-8 (no BOM, no invalid sequences) before the JSON parser sees it.
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) throw new FormatException("BOM not allowed");
        new UTF8Encoding(false, true).GetCharCount(utf8);
        return JsonDocument.Parse(utf8.ToArray(), Options);
    }

    public static void OnlyMembers(JsonElement e, params string[] allowed)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new FormatException("object expected");
        foreach (var p in e.EnumerateObject())
            if (Array.IndexOf(allowed, p.Name) < 0) throw new FormatException($"unexpected member '{p.Name}'");
    }

    public static string Str(JsonElement e, string name, int max = 4096)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) throw new FormatException($"{name}: string expected");
        var s = v.GetString()!;
        if (s.Length == 0 || s.Length > max) throw new FormatException($"{name}: length");
        return s;
    }

    public static JsonElement Arr(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) throw new FormatException($"{name}: array expected");
        return v;
    }

    public static JsonElement Obj(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Object) throw new FormatException($"{name}: object expected");
        return v;
    }

    public static long Long(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var n) || n < 0) throw new FormatException($"{name}: integer expected");
        return n;
    }

    public static byte[] Base64(JsonElement e, string name)
    {
        var s = Str(e, name, Dsse.MaxEnvelopeBytes);
        // Standard alphabet with padding only; Convert.FromBase64String would also accept whitespace.
        if (s.Length % 4 != 0 || s.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '='))) throw new FormatException($"{name}: base64");
        return Convert.FromBase64String(s);
    }
}
