using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Poc.Signing;

public interface ISigningKey : IDisposable
{
    string KeyId { get; }
    byte[] Spki { get; }
    byte[] Sign(byte[] data);
}

public static class KeyIds
{
    /// <summary>Key id = "sha256:" + hex SHA-256 of the DER SubjectPublicKeyInfo (same as `openssl pkey -pubin -outform DER | sha256sum`).</summary>
    public static string Of(byte[] spki) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(spki));

    /// <summary>Readable fingerprint for the out-of-band check: 16 groups of 4 hex digits.</summary>
    public static string Display(string keyId)
    {
        var hex = keyId["sha256:".Length..].ToUpperInvariant();
        return string.Join(' ', Enumerable.Range(0, hex.Length / 4).Select(i => hex.Substring(i * 4, 4)));
    }

    public static string Normalize(string typed)
    {
        var t = typed.Trim();
        if (t.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) t = t[7..];
        // Spaces (the display groups) are ignored; anything else that is not hex fails the comparison.
        return new string(t.Where(c => c != ' ').Select(char.ToLowerInvariant).ToArray());
    }

    public static string Pem(byte[] spki) => new string(PemEncoding.Write("PUBLIC KEY", spki)) + "\n";
}

/// <summary>Linux stand-in for the CNG key (ADR-010 "Validação"): a PKCS#8 file with 0600 permissions in a
/// throwaway directory. Test only; never the product's key storage.</summary>
public sealed class SoftwareFileKey : ISigningKey
{
    readonly ECDsa _ec;
    SoftwareFileKey(ECDsa ec) { _ec = ec; Spki = ec.ExportSubjectPublicKeyInfo(); KeyId = KeyIds.Of(Spki); }
    public string KeyId { get; }
    public byte[] Spki { get; }
    public byte[] Sign(byte[] data) => _ec.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    public void Dispose() => _ec.Dispose();

    public static SoftwareFileKey Create(string path)
    {
        var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        File.WriteAllBytes(path, ec.ExportPkcs8PrivateKey());
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return new SoftwareFileKey(ec);
    }

    public static SoftwareFileKey Open(string path)
    {
        var ec = ECDsa.Create();
        ec.ImportPkcs8PrivateKey(File.ReadAllBytes(path), out _);
        return new SoftwareFileKey(ec);
    }

    public static SoftwareFileKey Ephemeral() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));
}

/// <summary>ADR-010 option I: a persisted CNG machine key, not exportable, whose DACL grants use only to the
/// core's service account (plus SYSTEM). The provider is the software KSP by default, or the TPM
/// ("Microsoft Platform Crypto Provider") or an HSM vendor's KSP, chosen at creation.</summary>
public sealed class CngMachineKey : ISigningKey
{
    public const string SoftwareProvider = "Microsoft Software Key Storage Provider";
    public const string PlatformProvider = "Microsoft Platform Crypto Provider";
    const CngPropertyOptions DaclSecurityInformation = (CngPropertyOptions)4;

    readonly CngKey _key;
    readonly ECDsaCng _ec;
    CngMachineKey(CngKey key) { _key = key; _ec = new ECDsaCng(key); Spki = _ec.ExportSubjectPublicKeyInfo(); KeyId = KeyIds.Of(Spki); }
    public string KeyId { get; }
    public byte[] Spki { get; }
    public byte[] Sign(byte[] data) => _ec.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    public CngKey Key => _key;
    public void Dispose() { _ec.Dispose(); _key.Dispose(); }

    /// <summary>SDDL: protected DACL with SYSTEM full control and the service account read (= use). Optional
    /// extra rights ("SD" = delete) for the service or an ACE for Administrators, to find out who can delete a
    /// retired key. Only the DACL is applied (DACL_SECURITY_INFORMATION).</summary>
    public static string Sddl(string serviceAccount, string serviceRights, string adminRights = "")
    {
        var sid = new NTAccount(serviceAccount).Translate(typeof(SecurityIdentifier)).Value;
        var admin = adminRights.Length > 0 ? $"(A;;{adminRights};;;BA)" : "";
        return $"O:BAG:SYD:P(A;;GA;;;SY)(A;;{serviceRights};;;{sid}){admin}";
    }

    public static CngMachineKey Create(string name, string provider, string serviceAccount, string serviceRights = "GR", string adminRights = "")
    {
        var sd = new RawSecurityDescriptor(Sddl(serviceAccount, serviceRights, adminRights));
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        var p = new CngKeyCreationParameters
        {
            Provider = new CngProvider(provider),
            KeyCreationOptions = CngKeyCreationOptions.MachineKey,
            KeyUsage = CngKeyUsages.Signing,
        };
        // TPM keys are never exportable and the platform provider refuses the export-policy property.
        if (provider != PlatformProvider) p.ExportPolicy = CngExportPolicies.None;
        p.Parameters.Add(new CngProperty("Security Descr", bytes, DaclSecurityInformation));
        return new CngMachineKey(CngKey.Create(CngAlgorithm.ECDsaP256, name, p));
    }

    public static CngMachineKey Open(string name, string provider) =>
        new(CngKey.Open(name, new CngProvider(provider), CngKeyOpenOptions.MachineKey | CngKeyOpenOptions.Silent));

    public static void Delete(string name, string provider)
    {
        using var k = CngKey.Open(name, new CngProvider(provider), CngKeyOpenOptions.MachineKey | CngKeyOpenOptions.Silent);
        k.Delete();
    }

    /// <summary>Reads the key's DACL back as SDDL (needs READ_CONTROL, which the owner has).</summary>
    public string DaclSddl()
    {
        var prop = _key.GetProperty("Security Descr", DaclSecurityInformation);
        return new RawSecurityDescriptor(prop.GetValue()!, 0).GetSddlForm(AccessControlSections.Access | AccessControlSections.Owner);
    }

    /// <summary>Every way the base library offers to get the private key out; each must fail.</summary>
    public IEnumerable<(string how, string result)> TryExports()
    {
        foreach (var fmt in new[] { CngKeyBlobFormat.EccPrivateBlob, CngKeyBlobFormat.Pkcs8PrivateBlob, CngKeyBlobFormat.OpaqueTransportBlob })
            yield return ($"CngKey.Export({fmt.Format})", Try(() => _key.Export(fmt)));
        yield return ("ECDsaCng.ExportParameters(true)", Try(() => _ec.ExportParameters(true).D!));
        yield return ("ECDsa.ExportPkcs8PrivateKey()", Try(() => _ec.ExportPkcs8PrivateKey()));
        yield return ("ECDsa.ExportEncryptedPkcs8PrivateKey()", Try(() => _ec.ExportEncryptedPkcs8PrivateKey("fake-pass-poc06"u8, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000))));
        yield return ("ExportPolicy property", _key.ExportPolicy.ToString());
        // With full control on the key, can its holder relax the export policy of the persisted key?
        string relax;
        try
        {
            _key.SetProperty(new CngProperty("Export Policy", BitConverter.GetBytes((int)(CngExportPolicies.AllowExport | CngExportPolicies.AllowPlaintextExport)), CngPropertyOptions.Persist));
            relax = $"policy now {CngKey.Open(_key.KeyName, _key.Provider!, CngKeyOpenOptions.MachineKey).ExportPolicy}";
        }
        catch (Exception e) { relax = $"refused: {e.GetType().Name}: {e.Message.Trim()}"; }
        yield return ("SetProperty(Export Policy = AllowPlaintextExport)", relax);
        yield return ("CngKey.Export(PKCS8_PRIVATEKEY) after", Try(() => CngKey.Open(_key.KeyName, _key.Provider!, CngKeyOpenOptions.MachineKey).Export(CngKeyBlobFormat.Pkcs8PrivateBlob)));

        static string Try(Func<byte[]> f)
        {
            try { var b = f(); return $"EXPORTED {b.Length} bytes"; }
            catch (Exception e) { return $"refused: {e.GetType().Name}: {e.Message.Trim()}"; }
        }
    }
}

public static class Text
{
    public static readonly UTF8Encoding Utf8 = new(false, true);
}
