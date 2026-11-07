using System.Security.Cryptography;

namespace AutomatRpa.Core.Vault;

/// <summary>A new recovery key pair: the public key the vault keeps, and the private key as an encrypted PKCS#8
/// file the administrator keeps off the server (ADR-012, decision 3).</summary>
/// <param name="PublicKey">SubjectPublicKeyInfo (DER).</param>
/// <param name="EncryptedPrivateKey">Encrypted PKCS#8 (DER): PBKDF2-HMAC-SHA256 with 600 000 iterations and
/// AES-256-CBC (Q-12.5).</param>
public sealed record RecoveryKeyFile(byte[] PublicKey, byte[] EncryptedPrivateKey);

/// <summary>The recovery key pair of the vault (ADR-012, decision 3; Q-12.4, Q-12.5). The passphrase reaches only
/// the administrator's CLI, by hidden input or standard input (RF-018), never the core.</summary>
public static class RecoveryKey
{
    /// <summary>Shortest passphrase accepted (Q-12.4).</summary>
    public const int MinimumPassphraseLength = 16;

    /// <summary>PBKDF2 iterations (Q-12.5).</summary>
    public const int Iterations = 600_000;

    private const int KeySizeBits = 3072;

    /// <summary>Creates an RSA-3072 recovery key pair.</summary>
    /// <exception cref="ArgumentException">The passphrase is shorter than 16 characters.</exception>
    public static RecoveryKeyFile Create(ReadOnlySpan<char> passphrase)
    {
        CheckPassphrase(passphrase);
        using var rsa = RSA.Create(KeySizeBits);
        var encrypted = rsa.ExportEncryptedPkcs8PrivateKey(passphrase,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, Iterations));
        return new RecoveryKeyFile(rsa.ExportSubjectPublicKeyInfo(), encrypted);
    }

    /// <summary>Opens the private key of a recovery file. The caller disposes it.</summary>
    /// <exception cref="VaultException">Wrong passphrase or not a recovery file.</exception>
    public static RSA Open(ReadOnlySpan<byte> encryptedPrivateKey, ReadOnlySpan<char> passphrase)
    {
        CheckPassphrase(passphrase);
        var rsa = RSA.Create();
        try
        {
            rsa.ImportEncryptedPkcs8PrivateKey(passphrase, encryptedPrivateKey, out _);
            return rsa;
        }
        catch (CryptographicException e)
        {
            rsa.Dispose();
            throw new VaultException("the recovery file does not open with this passphrase", e);
        }
    }

    private static void CheckPassphrase(ReadOnlySpan<char> passphrase)
    {
        if (passphrase.Length < MinimumPassphraseLength)
        {
            throw new ArgumentException($"the recovery passphrase needs at least {MinimumPassphraseLength} characters", nameof(passphrase));
        }
    }
}
