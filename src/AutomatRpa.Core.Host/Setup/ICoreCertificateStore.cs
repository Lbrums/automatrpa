using System.Security.Cryptography.X509Certificates;

namespace AutomatRpa.Core.Host.Setup;

/// <summary>Storage of the core's TLS identity (RNF-002, provisional DEC-102). The Windows implementation
/// currently uses user-scope DPAPI. A future implementation may retain only a reference to a non-exportable
/// machine CNG key: callers must not assume that private-key bytes can be exported or access storage files.</summary>
public interface ICoreCertificateStore
{
    /// <summary>Loads a fresh disposable public certificate without opening the private key, or null before
    /// setup. The caller owns the returned certificate.</summary>
    X509Certificate2? LoadPublic();

    /// <summary>Loads a fresh disposable certificate with its private key, or null before setup. The caller
    /// owns the returned certificate; the key need not be exportable.</summary>
    X509Certificate2? Load();

    /// <summary>Installs the TLS identity, replacing the previous one atomically. The store does not take
    /// ownership of the argument. A provider imports or references the key according to its own capabilities;
    /// callers never export it on the provider's behalf.</summary>
    void Save(X509Certificate2 certificate);
}
