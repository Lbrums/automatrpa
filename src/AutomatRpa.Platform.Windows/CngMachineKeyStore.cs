using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using AutomatRpa.Abstractions.Keys;

namespace AutomatRpa.Platform.Windows;

/// <summary>The agent's credential key as a CNG key of this server (DEC-94, rule 2; T-01): ECDSA P-256 in the
/// Microsoft Software Key Storage Provider, not exportable, and with a DACL that gives full control only to the
/// account the process runs as (the agent's service account) and SYSTEM, as ADR-010 and ADR-012 do for the core's
/// keys. The key is in that account's own key store, not the machine's (DEC-119): a virtual service account may
/// not create machine keys, and the agent makes a new key in the service at every renewal. An administrator is not
/// in the DACL; one can still take over the account's profile, which only the audit of the server shows.</summary>
public sealed class CngMachineKeyStore : IMachineKeyStore
{
    // NCRYPT_SECURITY_DESCR_PROPERTY with DACL_SECURITY_INFORMATION.
    private const string SecurityDescriptorProperty = "Security Descr";
    private const CngPropertyOptions DaclSecurityInformation = (CngPropertyOptions)0x4;

    /// <summary>How long the self-signed certificate is valid. The credential's validity is the core's (90 days by
    /// default, DEC-94 rule 4); the certificate only needs to outlast it.</summary>
    public static TimeSpan CertificateValidity { get; } = TimeSpan.FromDays(400);

    /// <inheritdoc />
    public X509Certificate2 Create(string name, string subject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
        {
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
            KeyCreationOptions = CngKeyCreationOptions.None,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing,
        });
        try
        {
            key.SetProperty(new CngProperty(SecurityDescriptorProperty, Dacl(), DaclSecurityInformation));
            using var ecdsa = new ECDsaCng(key);
            var request = new CertificateRequest(new X500DistinguishedName("CN=" + subject.Replace(",", " ", StringComparison.Ordinal)), ecdsa, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], critical: false));
            var now = DateTimeOffset.UtcNow;
            using var created = request.CreateSelfSigned(now.AddMinutes(-5), now + CertificateValidity);
            return Open(name, created.RawData) ?? throw new CryptographicException("the new key does not match its certificate");
        }
        catch
        {
            key.Delete();
            throw;
        }
    }

    /// <inheritdoc />
    public X509Certificate2? Open(string name, byte[] certificate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(certificate);
        if (!CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.UserKey))
        {
            return null;
        }

        using var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.UserKey);
        using var ecdsa = new ECDsaCng(key);
        using var publicOnly = X509CertificateLoader.LoadCertificate(certificate);
        try
        {
            return publicOnly.CopyWithPrivateKey(ecdsa);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Delete(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.UserKey))
        {
            using var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.UserKey);
            key.Delete();
        }
    }

    /// <summary>Protected DACL: full control for SYSTEM and for the account this process runs as.</summary>
    private static byte[] Dacl()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sddl = $"D:P(A;;GA;;;SY)(A;;GA;;;{identity.User!.Value})";
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }
}
