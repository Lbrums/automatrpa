using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AutomatRpa.Platform.Windows;

namespace AutomatRpa.Core.Host.Setup;

/// <summary>Where the core keeps its TLS certificate and private key (RF-018, RNF-002). The key reaches the core
/// over the local administration channel (ADR-013) and never leaves this server again: on Windows the PKCS#12 is
/// kept under DPAPI in the scope of the core's service account, so only that account opens it; on Linux, a
/// development platform only (DEC-45), it is a file readable by the core's account alone.</summary>
public sealed class CoreCertificateStore(string dataDirectory) : ICoreCertificateStore
{
    private const string Purpose = "automatrpa core tls certificate v1";

    /// <summary>How long a self-signed certificate made by the core is valid.</summary>
    public static TimeSpan SelfSignedValidity { get; } = TimeSpan.FromDays(397);

    private string Folder => Path.Combine(dataDirectory, "tls");

    private string FilePath => Path.Combine(Folder, OperatingSystem.IsWindows() ? "core.pfx.dpapi" : "core.pfx");

    private string PublicPath => Path.Combine(Folder, "core.cer");

    /// <summary>The stored certificate without its private key (DER), for what only needs the public key, such as
    /// the fingerprint in the status; null when none is stored. Reading it never opens the private key.</summary>
    public X509Certificate2? LoadPublic()
    {
        if (File.Exists(PublicPath))
        {
            return X509CertificateLoader.LoadCertificate(File.ReadAllBytes(PublicPath));
        }

        // Stored by a version that kept no public copy: take it from the key file once.
        using var full = Load();
        return full is null ? null : X509CertificateLoader.LoadCertificate(full.RawData);
    }

    /// <summary>The stored certificate with its private key, or null when none is stored. The caller disposes it.</summary>
    public X509Certificate2? Load()
    {
        if (!File.Exists(FilePath))
        {
            return null;
        }

        var stored = File.ReadAllBytes(FilePath);
        var pkcs12 = OperatingSystem.IsWindows() ? UserProtectedData.Unprotect(stored, Purpose) : stored;
        try
        {
            return X509CertificateLoader.LoadPkcs12(pkcs12, null, OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.DefaultKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs12);
        }
    }

    /// <summary>Stores <paramref name="certificate"/>, which must carry an exportable private key, replacing the
    /// previous one in one step.</summary>
    public void Save(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (!certificate.HasPrivateKey)
        {
            throw new ArgumentException("the certificate has no private key", nameof(certificate));
        }

        var pkcs12 = certificate.Export(X509ContentType.Pkcs12);
        try
        {
            var stored = OperatingSystem.IsWindows() ? UserProtectedData.Protect(pkcs12, Purpose) : pkcs12;
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(Folder);
            }
            else
            {
                Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var temporary = FilePath + ".new";
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var file = new FileStream(temporary, options))
            {
                file.Write(stored);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, FilePath, overwrite: true);
            File.WriteAllBytes(PublicPath + ".new", certificate.RawData);
            File.Move(PublicPath + ".new", PublicPath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs12);
        }
    }

    /// <summary>Reads a PKCS#12 an administrator gave, with its private key exportable so it can be stored.</summary>
    /// <exception cref="ArgumentException">Not a PKCS#12, a wrong password, no private key, or outside its validity.</exception>
    public static X509Certificate2 FromPkcs12(ReadOnlySpan<byte> data, string? password, DateTimeOffset now)
    {
        X509Certificate2 certificate;
        try
        {
            // On Windows the key goes into the user key set of the account that runs the core, whatever the file says:
            // a PFX exported from the machine store (Export-PfxCertificate) asks for the machine key set, which the
            // core's virtual service account may not write (NTE_PERM, finding V-3).
            certificate = X509CertificateLoader.LoadPkcs12(data, string.IsNullOrEmpty(password) ? null : password,
                X509KeyStorageFlags.Exportable | (OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet));
        }
        catch (CryptographicException e)
        {
            // The system's reason goes with it: on Windows the key is also imported into the service account's key
            // store, which can fail for other reasons than the password (finding V-3).
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"the TLS certificate is not a PKCS#12 file that opens with this password ({e.Message.TrimEnd('.', ' ', '\r', '\n')}, 0x{e.HResult:x8})"),
                nameof(data), e);
        }

        string? problem = !certificate.HasPrivateKey ? "the TLS certificate file has no private key"
            : now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime() ? "the TLS certificate is outside its validity period"
            : null;
        if (problem is not null)
        {
            certificate.Dispose();
            throw new ArgumentException(problem, nameof(data));
        }

        return certificate;
    }

    /// <summary>Creates an ECDSA P-256 key and a self-signed server certificate for <paramref name="names"/>
    /// (DNS names and IP addresses). Agents pin the key (DEC-94); browsers warn until the organization trusts
    /// the certificate or replaces it with one of its own.</summary>
    /// <exception cref="ArgumentException">No name, or a name that is neither a DNS name nor an IP address.</exception>
    public static X509Certificate2 SelfSigned(IReadOnlyCollection<string> names, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count == 0)
        {
            throw new ArgumentException("a self-signed TLS certificate needs at least one name", nameof(names));
        }

        var alternative = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name, out var address))
            {
                alternative.AddIpAddress(address);
            }
            else if (Uri.CheckHostName(name) == UriHostNameType.Dns && name.Length <= 253)
            {
                alternative.AddDnsName(name);
            }
            else
            {
                throw new ArgumentException($"'{name}' is neither a DNS name nor an IP address", nameof(names));
            }
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(new X500DistinguishedName("CN=" + names.First().Replace(",", " ", StringComparison.Ordinal)), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        request.CertificateExtensions.Add(alternative.Build());
        using var created = request.CreateSelfSigned(now.AddMinutes(-5), now + SelfSignedValidity);
        var pkcs12 = created.Export(X509ContentType.Pkcs12);
        try
        {
            return FromPkcs12(pkcs12, null, now);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs12);
        }
    }
}
