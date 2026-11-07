using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AutomatRpa.Abstractions;

/// <summary>The fingerprint that identifies a machine credential: <c>sha256:</c> and the lowercase hex of the
/// SHA-256 of the certificate's public key (SubjectPublicKeyInfo). It names the key, not the certificate, so a
/// renewed certificate with the same key keeps its identity (<c>agent_credentials.fingerprint</c>, T-01).</summary>
public static class CertificateFingerprints
{
    /// <summary>The fingerprint of <paramref name="certificate"/>'s public key.</summary>
    public static string Of(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
    }
}
