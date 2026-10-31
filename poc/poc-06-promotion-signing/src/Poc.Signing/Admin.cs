using System.Security.Cryptography;
using System.Text.Json;

namespace Poc.Signing;

/// <summary>The local-CLI operations ADR-010 adds to RF-018: create and rotate the promotion key, export its
/// public key, pin, list and remove origins. Every one is audited (RF-020).</summary>
public static class Admin
{
    public const string OriginKeyFormat = "automatrpa/origin-key/v1";
    /// <summary>"file" is the Linux test stand-in; "cng" uses the software KSP, "tpm" the platform provider;
    /// any other value is taken as the name of an HSM vendor's KSP.</summary>
    public static string ProviderName(string provider) => provider switch
    {
        "cng" => CngMachineKey.SoftwareProvider,
        "tpm" => CngMachineKey.PlatformProvider,
        _ => provider,
    };

    public static ISigningKey CreateKey(Installation inst, string provider, string serviceAccount, string serviceRights = "GR", string adminRights = "")
    {
        if (inst.C.Mode == "production") throw new PackageException("key-refused", "a production installation does not sign packages");
        var name = $"AutomatRPA-Promotion-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        ISigningKey key = provider == "file"
            ? SoftwareFileKey.Create(Path.Combine(Directory.CreateDirectory(Path.Combine(inst.Dir, "keys")).FullName, name + ".p8"))
            : CngMachineKey.Create(name, ProviderName(provider), serviceAccount, serviceRights, adminRights);
        inst.C.Key = new Installation.ActiveKey(provider, name, key.KeyId, Convert.ToBase64String(key.Spki), DateTime.UtcNow);
        inst.Save();
        inst.Audit("promotion-key-created", new { provider = ProviderName(provider), keyName = name, keyId = key.KeyId, serviceAccount, serviceRights, adminRights });
        return key;
    }

    public static ISigningKey OpenKey(Installation inst)
    {
        var k = inst.C.Key ?? throw new PackageException("no-key", "no promotion key; run 'key create'");
        return k.Provider == "file" ? SoftwareFileKey.Open(Path.Combine(inst.Dir, "keys", k.Name + ".p8")) : CngMachineKey.Open(k.Name, ProviderName(k.Provider));
    }

    /// <summary>New key, old one retired and deleted; packages signed before keep their signature (the
    /// production side decides when to remove the old public key).</summary>
    public static (ISigningKey key, string oldDeletion) RotateKey(Installation inst, string serviceAccount, string serviceRights = "GR", string adminRights = "")
    {
        var old = inst.C.Key ?? throw new PackageException("no-key", "no promotion key");
        var key = CreateKey(inst, old.Provider, serviceAccount, serviceRights, adminRights);
        inst.C.RetiredKeys.Add(old);
        string deletion;
        try
        {
            if (old.Provider == "file") File.Delete(Path.Combine(inst.Dir, "keys", old.Name + ".p8"));
            else CngMachineKey.Delete(old.Name, ProviderName(old.Provider));
            deletion = "deleted";
        }
        catch (Exception e) { deletion = $"not deleted: {e.GetType().Name}: {e.Message.Trim()}"; }
        inst.Save();
        inst.Audit("promotion-key-rotated", new { oldKeyId = old.KeyId, newKeyId = key.KeyId, oldKey = deletion });
        return (key, deletion);
    }

    /// <summary>Deletes the retired keys still present (after a rotation whose caller could not delete them).</summary>
    public static List<object> DeleteRetired(Installation inst)
    {
        var res = new List<object>();
        foreach (var k in inst.C.RetiredKeys.ToList())
        {
            string r;
            try
            {
                if (k.Provider == "file") File.Delete(Path.Combine(inst.Dir, "keys", k.Name + ".p8"));
                else CngMachineKey.Delete(k.Name, ProviderName(k.Provider));
                r = "deleted";
            }
            // "Keyset does not exist" also means "no access" for a key the caller may not open.
            catch (Exception e) { r = $"not deleted: {e.GetType().Name}: {e.Message.Trim()}"; }
            res.Add(new { k.KeyId, k.Name, result = r });
            inst.Audit("promotion-key-delete-retired", new { k.KeyId, result = r });
        }
        return res;
    }

    /// <summary>The public key file handed to the production administrators. Needs no access to the private
    /// key: the SubjectPublicKeyInfo was recorded at creation.</summary>
    public static string ExportPublic(Installation inst, string outPath)
    {
        var k = inst.C.Key ?? throw new PackageException("no-key", "no promotion key");
        var spki = Convert.FromBase64String(k.SpkiBase64);
        var doc = new { format = OriginKeyFormat, installationId = inst.C.InstallationId, installationName = inst.C.Name, keyId = k.KeyId, publicKeyPem = KeyIds.Pem(spki) };
        File.WriteAllBytes(outPath, JsonSerializer.SerializeToUtf8Bytes(doc, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.ChangeExtension(outPath, ".pem"), KeyIds.Pem(spki));
        inst.Audit("promotion-key-exported", new { keyId = k.KeyId, file = Path.GetFileName(outPath) });
        return k.KeyId;
    }

    /// <summary>Pins an origin key. The administrator must type the fingerprint read from the origin's CLI
    /// through another channel; the CLI recomputes it from the key itself, not from the file's claim.</summary>
    public static Installation.Origin AddOrigin(Installation inst, string file, string name, string typedFingerprint)
    {
        if (inst.C.Mode != "production") throw new PackageException("origin-refused", "origins are pinned in a production installation");
        using var doc = StrictJson.Parse(File.ReadAllBytes(file));
        var r = doc.RootElement;
        StrictJson.OnlyMembers(r, "format", "installationId", "installationName", "keyId", "publicKeyPem");
        if (StrictJson.Str(r, "format") != OriginKeyFormat) throw new PackageException("origin-refused", "unknown key file format");
        var pem = PemEncoding.Find(StrictJson.Str(r, "publicKeyPem"));
        var text = StrictJson.Str(r, "publicKeyPem");
        if (text[pem.Label] != "PUBLIC KEY") throw new PackageException("origin-refused", "not a public key");
        var spki = Convert.FromBase64String(text[pem.Base64Data]);
        using (var ec = System.Security.Cryptography.ECDsa.Create())
        {
            ec.ImportSubjectPublicKeyInfo(spki, out var read);
            if (read != spki.Length || ec.KeySize != 256) throw new PackageException("origin-refused", "ECDSA P-256 public key expected");
        }
        var keyId = KeyIds.Of(spki);
        if (keyId != StrictJson.Str(r, "keyId")) throw new PackageException("origin-refused", "key id in the file does not match the key");
        if (KeyIds.Normalize(typedFingerprint) != keyId["sha256:".Length..])
        {
            inst.Audit("origin-add-refused", new { name, keyId, reason = "fingerprint-mismatch" });
            throw new PackageException("fingerprint-mismatch", "the typed fingerprint does not match the key; nothing was pinned");
        }
        if (inst.FindKey(keyId) is not null) throw new PackageException("origin-refused", "key already pinned");
        var installationId = StrictJson.Str(r, "installationId");
        var origin = inst.C.Origins.FirstOrDefault(o => o.InstallationId == installationId);
        if (origin is null) { origin = new Installation.Origin(name, installationId, []); inst.C.Origins.Add(origin); }
        else if (origin.Name != name) throw new PackageException("origin-refused", $"installation already pinned as '{origin.Name}'");
        origin.Keys.Add(new Installation.OriginKey(keyId, Convert.ToBase64String(spki), "active", DateTime.UtcNow, null));
        inst.Save();
        inst.Audit("origin-key-added", new { origin = name, installationId, keyId, originName = StrictJson.Str(r, "installationName") });
        return origin;
    }

    public static void RemoveKey(Installation inst, string keyId)
    {
        var found = inst.FindKey(keyId) ?? throw new PackageException("origin-refused", "key not pinned");
        var (o, k) = found;
        o.Keys[o.Keys.IndexOf(k)] = k with { Status = "removed", RemovedUtc = DateTime.UtcNow };
        inst.Save();
        inst.Audit("origin-key-removed", new { origin = o.Name, keyId });
    }
}
