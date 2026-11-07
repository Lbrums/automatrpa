using System.Security.Cryptography.X509Certificates;

namespace AutomatRpa.Abstractions.Keys;

/// <summary>Keys that never leave this server (DEC-94, rule 2; T-01): the agent's credential. On Windows it is a
/// non-exportable CNG machine key in the platform module (AP-08). The certificate that carries the public key is
/// self-signed and is not a secret: the caller keeps its bytes and binds them to the key again with
/// <see cref="Open"/>.</summary>
public interface IMachineKeyStore
{
    /// <summary>Creates a new ECDSA P-256 key named <paramref name="name"/> and a self-signed certificate for it.</summary>
    /// <param name="name">The key's name in the store; it must not exist yet.</param>
    /// <param name="subject">The certificate's common name, such as the agent's name.</param>
    /// <returns>The certificate with its private key.</returns>
    X509Certificate2 Create(string name, string subject);

    /// <summary>The certificate <paramref name="certificate"/> bound to the stored key <paramref name="name"/>.</summary>
    /// <returns>Null when the key does not exist or does not match the certificate.</returns>
    X509Certificate2? Open(string name, byte[] certificate);

    /// <summary>Deletes the key; nothing happens when it does not exist.</summary>
    void Delete(string name);
}
