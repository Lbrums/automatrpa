using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AutomatRpa.Core.Vault;

/// <summary>The cryptographic format <c>arp-vault/1</c> (ADR-012, decision 1): AES-256-GCM blobs laid out as
/// nonce (12 bytes) | tag (16 bytes) | ciphertext, and RSA-OAEP (SHA-256) wraps of a master key whose plaintext
/// carries the vault id and the master key id. Every field of associated data is length-prefixed, so no two
/// different field lists encode to the same bytes.</summary>
internal static class VaultEnvelope
{
    public const string Format = "arp-vault/1";
    public const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    /// <summary>A new random AES-256 key in a pinned array, zeroed by the caller with
    /// <see cref="CryptographicOperations.ZeroMemory"/> (ADR-012, decision 7).</summary>
    public static byte[] NewKey()
    {
        var key = GC.AllocateUninitializedArray<byte>(KeySize, pinned: true);
        RandomNumberGenerator.Fill(key);
        return key;
    }

    /// <summary>The associated data of a blob: the format, then each field, all length-prefixed.</summary>
    public static byte[] AssociatedData(params string[] fields)
    {
        using var buffer = new MemoryStream();
        Write(buffer, Format);
        foreach (var field in fields)
        {
            Write(buffer, field);
        }

        return buffer.ToArray();

        static void Write(MemoryStream buffer, string field)
        {
            var bytes = Encoding.UTF8.GetBytes(field);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            buffer.Write(length);
            buffer.Write(bytes);
        }
    }

    public static byte[] Seal(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var blob = new byte[NonceSize + TagSize + plaintext.Length];
        var nonce = blob.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(nonce, plaintext, blob.AsSpan(NonceSize + TagSize), blob.AsSpan(NonceSize, TagSize), associatedData);
        return blob;
    }

    /// <summary>Decrypts a blob into a pinned array the caller zeroes.</summary>
    /// <exception cref="VaultException">The blob was changed, belongs to another place or another key.</exception>
    public static byte[] Open(ReadOnlySpan<byte> key, ReadOnlySpan<byte> blob, ReadOnlySpan<byte> associatedData)
    {
        if (blob.Length < NonceSize + TagSize)
        {
            throw new VaultException("a vault blob is shorter than its header");
        }

        var plaintext = GC.AllocateUninitializedArray<byte>(blob.Length - NonceSize - TagSize, pinned: true);
        try
        {
            using var gcm = new AesGcm(key, TagSize);
            gcm.Decrypt(blob[..NonceSize], blob[(NonceSize + TagSize)..], blob.Slice(NonceSize, TagSize), plaintext, associatedData);
            return plaintext;
        }
        catch (AuthenticationTagMismatchException e)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new VaultException("a vault blob failed its integrity check", e);
        }
    }

    /// <summary>Wraps a master key for an RSA public key (a protector or the recovery key).</summary>
    public static byte[] Wrap(ReadOnlySpan<byte> publicKey, string vaultId, string masterKeyId, ReadOnlySpan<byte> masterKey)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(publicKey, out _);
        var header = AssociatedData(vaultId, masterKeyId);
        var plaintext = GC.AllocateUninitializedArray<byte>(header.Length + masterKey.Length, pinned: true);
        try
        {
            header.CopyTo(plaintext, 0);
            masterKey.CopyTo(plaintext.AsSpan(header.Length));
            return rsa.Encrypt(plaintext, RSAEncryptionPadding.OaepSHA256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Unwraps a master key with an RSA private key and checks that it belongs to this vault and is the
    /// expected master key (ADR-012, decision 2: RSA-OAEP in .NET takes no label).</summary>
    /// <exception cref="VaultException">The key does not open the wrap, or the wrap is for another vault or
    /// another master key.</exception>
    public static byte[] Unwrap(RSA privateKey, ReadOnlySpan<byte> wrapped, string vaultId, string masterKeyId)
    {
        byte[] plaintext;
        try
        {
            plaintext = privateKey.Decrypt(wrapped.ToArray(), RSAEncryptionPadding.OaepSHA256);
        }
        catch (CryptographicException e)
        {
            throw new VaultException("the key does not open the master key", e);
        }

        try
        {
            var header = AssociatedData(vaultId, masterKeyId);
            if (plaintext.Length != header.Length + KeySize || !CryptographicOperations.FixedTimeEquals(plaintext.AsSpan(0, header.Length), header))
            {
                throw new VaultException("the master key belongs to another vault or is another master key");
            }

            var key = GC.AllocateUninitializedArray<byte>(KeySize, pinned: true);
            plaintext.AsSpan(header.Length).CopyTo(key);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}

/// <summary>A vault operation that cannot complete. The message never holds a secret value.</summary>
public sealed class VaultException : Exception
{
    /// <summary>A vault error without detail.</summary>
    public VaultException()
    {
    }

    /// <summary>A vault error with its reason.</summary>
    public VaultException(string message)
        : base(message)
    {
    }

    /// <summary>A vault error with its reason and the error that caused it.</summary>
    public VaultException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
