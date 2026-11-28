using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace AutomatRpa.Platform.Windows;

/// <summary>The installation's promotion signing key as a CNG machine key (ADR-010, decision 3): ECDSA P-256, not
/// exportable, used only to sign, with a DACL that gives full control only to the core's service account and
/// SYSTEM, so the core can sign and delete a retired key and nobody can export it. The elevated local CLI creates
/// it for the core's virtual service account, which may open a machine key but not create one (DEC-118); the
/// creator is not in the DACL. The provider is the software one by default, or the TPM (Microsoft Platform Crypto
/// Provider).</summary>
public static class CngEcdsaKeys
{
    /// <summary>The storage kind of a key in the software provider.</summary>
    public const string SoftwareKind = "cng";

    /// <summary>The storage kind of a key in the TPM.</summary>
    public const string TpmKind = "tpm";

    // NCRYPT_SECURITY_DESCR_PROPERTY with DACL_SECURITY_INFORMATION.
    private const string SecurityDescriptorProperty = "Security Descr";
    private const CngPropertyOptions DaclSecurityInformation = (CngPropertyOptions)0x4;

    /// <summary>Creates the key <paramref name="name"/> with full control for SYSTEM and <paramref name="account"/>
    /// only; it must not exist yet.</summary>
    /// <param name="name">The key's name.</param>
    /// <param name="kind"><see cref="SoftwareKind"/> or <see cref="TpmKind"/>.</param>
    /// <param name="account">The core's service account.</param>
    /// <returns>Its public key, SubjectPublicKeyInfo (DER).</returns>
    public static byte[] Create(string name, string kind, SecurityIdentifier account)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(account);
        var parameters = new CngKeyCreationParameters
        {
            Provider = Provider(kind),
            KeyCreationOptions = CngKeyCreationOptions.MachineKey,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing,
        };
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256, name, parameters);
        try
        {
            key.SetProperty(new CngProperty(SecurityDescriptorProperty, Dacl(account), DaclSecurityInformation));
            using var ecdsa = new ECDsaCng(key);
            return ecdsa.ExportSubjectPublicKeyInfo();
        }
        catch
        {
            key.Delete();
            throw;
        }
    }

    /// <summary>The key <paramref name="name"/>, or null when it does not exist or this account may not use it (the
    /// provider tells the two apart only as "not found"). The caller disposes it.</summary>
    public static ECDsa? Open(string name, string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        try
        {
            var provider = Provider(kind);
            if (!CngKey.Exists(name, provider, CngKeyOpenOptions.MachineKey))
            {
                return null;
            }

            using var key = CngKey.Open(name, provider, CngKeyOpenOptions.MachineKey);
            return new ECDsaCng(key);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Deletes the key; nothing happens when it does not exist.</summary>
    public static void Delete(string name, string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var provider = Provider(kind);
        if (CngKey.Exists(name, provider, CngKeyOpenOptions.MachineKey))
        {
            using var key = CngKey.Open(name, provider, CngKeyOpenOptions.MachineKey);
            key.Delete();
        }
    }

    private static CngProvider Provider(string kind) => kind switch
    {
        SoftwareKind => CngProvider.MicrosoftSoftwareKeyStorageProvider,
        TpmKind => CngProvider.MicrosoftPlatformCryptoProvider,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "the key storage is cng or tpm"),
    };

    /// <summary>Protected DACL: full control for SYSTEM and for <paramref name="account"/>.</summary>
    private static byte[] Dacl(SecurityIdentifier account)
    {
        var descriptor = new RawSecurityDescriptor($"D:P(A;;GA;;;SY)(A;;GA;;;{account.Value})");
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }
}
