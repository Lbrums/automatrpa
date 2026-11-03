using System.Security.Cryptography;

namespace Poc.Vault;

/// <summary>Recovery key (ADR-012): an RSA-3072 key pair created at setup. The public key stays in the vault
/// and wraps each master key's recovery copy; the private key leaves the server once, as an encrypted PKCS#8
/// file (PBES2: PBKDF2-HMAC-SHA256, 600 000 iterations, AES-256-CBC), and is kept offline by the
/// organization. The passphrase arrives by hidden input or stdin, never as an argument (RF-018).</summary>
public static class Recovery
{
    public const int Iterations = 600_000;
    static readonly RSAEncryptionPadding Padding = RSAEncryptionPadding.OaepSHA256;

    public static (byte[] spki, byte[] encryptedPkcs8) CreateKeyPair(ReadOnlySpan<char> passphrase)
    {
        if (passphrase.Length < 16) throw new ArgumentException("recovery passphrase must have at least 16 characters");
        using var rsa = RSA.Create(3072);
        var pbe = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, Iterations);
        return (rsa.ExportSubjectPublicKeyInfo(), rsa.ExportEncryptedPkcs8PrivateKey(passphrase, pbe));
    }

    public static string Pem(byte[] encryptedPkcs8) => new string(PemEncoding.Write("ENCRYPTED PRIVATE KEY", encryptedPkcs8)) + "\n";

    public static RSA OpenPrivate(string pemFile, ReadOnlySpan<char> passphrase)
    {
        var rsa = RSA.Create();
        rsa.ImportFromEncryptedPem(File.ReadAllText(pemFile), passphrase);
        return rsa;
    }

    public static byte[] WrapForRecovery(byte[] recoverySpki, string vaultId, string mkId, byte[] mk)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(recoverySpki, out _);
        var plain = Vault.MkPlain(vaultId, mkId, mk);
        try { return rsa.Encrypt(plain, Padding); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static byte[] UnwrapFromRecovery(RSA recoveryPrivate, byte[] blob, string vaultId, string mkId) =>
        Vault.ParseMkPlain(recoveryPrivate.Decrypt(blob, Padding), vaultId, mkId);
}
