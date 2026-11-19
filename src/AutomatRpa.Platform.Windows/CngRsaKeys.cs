using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace AutomatRpa.Platform.Windows;

/// <summary>The protector of the vault's master key as a CNG machine key (ADR-012, decision 2): RSA-3072 in the
/// Microsoft Software Key Storage Provider, not exportable, used only to unwrap, with a DACL that gives full
/// control only to the account the process runs as (the core's service account) and SYSTEM. An administrator is
/// not in the DACL; one can still take ownership, which only the audit of the server shows (T-14).</summary>
public static class CngRsaKeys
{
    /// <summary>The storage kind of these keys in the vault's <c>protectors</c>.</summary>
    public const string Kind = "cng";

    /// <summary>Key size of a new protector (ADR-012: RSA-3072 in the software provider).</summary>
    public const int KeySizeBits = 3072;

    // NCRYPT_SECURITY_DESCR_PROPERTY with DACL_SECURITY_INFORMATION.
    private const string SecurityDescriptorProperty = "Security Descr";
    private const CngPropertyOptions DaclSecurityInformation = (CngPropertyOptions)0x4;

    // NTE_EXISTS, or access denied for a key of that name made for another account (what the provider answers an
    // administrator on Windows Server 2022 and 2025 when the core's key is there).
    private const int NteExists = unchecked((int)0x8009000F);
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int NtePermission = unchecked((int)0x80090010);

    /// <summary>Creates the key <paramref name="name"/> for <paramref name="account"/> as
    /// <see cref="Create(string, SecurityIdentifier)"/> does, or leaves the key of that name as it is.</summary>
    /// <returns>Whether the key was created. Whether a key exists cannot be asked of a key the caller may not
    /// open (the provider then answers as if there were none), so creating it tells: the provider refuses a key of
    /// that name, as existing or with access denied. The installer runs elevated, so access denied means the
    /// key of another account is there.</returns>
    public static bool CreateUnlessExists(string name, SecurityIdentifier account)
    {
        try
        {
            Create(name, account);
            return true;
        }
        catch (CryptographicException e) when (e.HResult is NteExists or AccessDenied or NtePermission)
        {
            return false;
        }
    }

    /// <summary>Creates the key <paramref name="name"/> for the account this process runs as; it must not exist
    /// yet.</summary>
    /// <returns>Its public key, SubjectPublicKeyInfo (DER).</returns>
    public static byte[] Create(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return Create(name, identity.User!);
    }

    /// <summary>Creates the key <paramref name="name"/> with full control for SYSTEM and <paramref name="account"/>
    /// only. The elevated installer creates the core's key this way for the core's virtual service account, which
    /// may open a machine key but not create one (DEC-118, as the promotion key of ADR-010); the creator is not
    /// in the DACL and cannot open the key afterwards.</summary>
    /// <returns>Its public key, SubjectPublicKeyInfo (DER).</returns>
    public static byte[] Create(string name, SecurityIdentifier account)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(account);
        var parameters = new CngKeyCreationParameters
        {
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
            KeyCreationOptions = CngKeyCreationOptions.MachineKey,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Decryption,
        };
        parameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(KeySizeBits), CngPropertyOptions.None));
        using var key = CngKey.Create(CngAlgorithm.Rsa, name, parameters);
        try
        {
            key.SetProperty(new CngProperty(SecurityDescriptorProperty, Dacl(account), DaclSecurityInformation));
            using var rsa = new RSACng(key);
            return rsa.ExportSubjectPublicKeyInfo();
        }
        catch
        {
            key.Delete();
            throw;
        }
    }

    /// <summary>The private key <paramref name="name"/>, or null when it does not exist or this account may not
    /// use it. The caller disposes it.</summary>
    public static RSA? Open(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        try
        {
            if (!CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.MachineKey))
            {
                return null;
            }

            using var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.MachineKey);
            return new RSACng(key);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Deletes the key; nothing happens when it does not exist.</summary>
    public static void Delete(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.MachineKey))
        {
            using var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.MachineKey);
            key.Delete();
        }
    }

    /// <summary>Protected DACL: full control for SYSTEM and for <paramref name="account"/>.</summary>
    private static byte[] Dacl(SecurityIdentifier account)
    {
        var descriptor = new RawSecurityDescriptor($"D:P(A;;GA;;;SY)(A;;GA;;;{account.Value})");
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }
}
