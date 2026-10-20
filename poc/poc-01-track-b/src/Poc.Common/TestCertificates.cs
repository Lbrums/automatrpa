using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Automatos.Poc.Common;

// Generates a throw-away CA plus server and client certificates for mutual TLS
// (AP-03). Files are written to a run-time working directory outside the
// repository. Never use these for anything but tests.
public static class TestCertificates
{
    public const string CaFile = "ca.pfx";
    public const string ServerFile = "core.pfx";

    public static string ClientFile(string name) => $"{name}.pfx";

    public static void Generate(string dir, IEnumerable<string> clientNames, IEnumerable<string>? extraHosts = null)
    {
        Directory.CreateDirectory(dir);
        var now = DateTimeOffset.UtcNow.AddMinutes(-5);
        var until = now.AddDays(30);

        using var caKey = RSA.Create(2048);
        var caReq = new CertificateRequest("CN=AutomatOS PoC Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));
        using var ca = caReq.CreateSelfSigned(now, until);
        File.WriteAllBytes(Path.Combine(dir, CaFile), ca.Export(X509ContentType.Pkcs12));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName(Environment.MachineName);
        foreach (var h in extraHosts ?? [])
        {
            if (IPAddress.TryParse(h, out var ip)) san.AddIpAddress(ip); else san.AddDnsName(h);
        }
        Issue(dir, ServerFile, "CN=automatos-poc-core", ca, now, until, serverAuth: true, san.Build());

        foreach (var name in clientNames)
            Issue(dir, ClientFile(name), $"CN={name}", ca, now, until, serverAuth: false, null);
    }

    private static void Issue(string dir, string file, string subject, X509Certificate2 ca, DateTimeOffset from, DateTimeOffset until,
        bool serverAuth, X509Extension? san)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        var eku = new OidCollection { new Oid(serverAuth ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") };
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, false));
        if (san is not null) req.CertificateExtensions.Add(san);
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var issued = req.Create(ca, from, until, serial);
        using var withKey = issued.CopyWithPrivateKey(key);
        File.WriteAllBytes(Path.Combine(dir, file), withKey.Export(X509ContentType.Pkcs12));
    }

    // PKCS#12 import keeps the private key usable by SChannel on Windows,
    // which rejects ephemeral keys loaded from PEM.
    public static X509Certificate2 Load(string dir, string file) =>
        X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(dir, file), null);

    public static bool ValidatesAgainst(X509Certificate2? cert, X509Certificate2 ca)
    {
        if (cert is null) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(cert);
    }

    public static string CommonName(X509Certificate2 cert) => cert.GetNameInfo(X509NameType.SimpleName, false);
}
