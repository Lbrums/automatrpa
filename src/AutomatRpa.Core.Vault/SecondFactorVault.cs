using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AutomatRpa.Abstractions.Secrets;

namespace AutomatRpa.Core.Vault;

/// <summary>The people's second-factor secrets in the vault (RF-019, DEC-144; ADR-012): each is a value of kind
/// <c>second_factor</c>, under a vault-internal id and the installation scope instead of an environment, and the
/// codes are checked here, so the secret is decrypted only to compute them and zeroed at once. Codes follow RFC 6238
/// with the defaults of the common authenticators: HMAC-SHA-1, 30 s steps, 6 digits.</summary>
public sealed class SecondFactorVault(VaultStore vault) : ISecondFactorSecrets
{
    /// <summary>The kind of the vault values (<c>secret_values.kind</c>).</summary>
    public const string Kind = "second_factor";

    /// <summary>The scope of the values, in the place of an environment: the person's factor is the installation's.</summary>
    public const string Scope = "installation";

    /// <summary>The length of a step, in seconds.</summary>
    public const int StepSeconds = 30;

    /// <summary>The digits of a code.</summary>
    public const int Digits = 6;

    private readonly VaultStore vault = vault ?? throw new ArgumentNullException(nameof(vault));

    /// <inheritdoc />
    public void Store(string userId, ReadOnlySpan<byte> secret)
    {
        if (secret.Length < 16)
        {
            throw new ArgumentException("a second-factor secret has at least 128 bits", nameof(secret));
        }

        vault.Put(Ref(userId), secret);
    }

    /// <inheritdoc />
    public long? Match(string userId, string code, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Length != Digits || !code.All(char.IsAsciiDigit))
        {
            return null;
        }

        byte[] secret;
        try
        {
            secret = vault.Read(Ref(userId));
        }
        catch (VaultException)
        {
            return null;
        }

        try
        {
            var step = Step(at);
            long? matched = null;
            // One step each side for the clocks of the phone and the server; every step is computed, so the time
            // does not say which one matched.
            for (var candidate = step - 1; candidate <= step + 1; candidate++)
            {
                if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, candidate)), Encoding.ASCII.GetBytes(code)))
                {
                    matched ??= candidate;
                }
            }

            return matched;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <inheritdoc />
    public bool Remove(string userId) => vault.Delete(Ref(userId).SecretId);

    /// <summary>The RFC 6238 step of <paramref name="at"/>.</summary>
    public static long Step(DateTimeOffset at) => at.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>The code of <paramref name="secret"/> at <paramref name="step"/> (RFC 4226, section 5.3).</summary>
    public static string Code(ReadOnlySpan<byte> secret, long step, int digits = Digits)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[20];
        // RFC 6238 with SHA-1 is what the common authenticators compute; as a keyed MAC, HMAC-SHA-1 has no known
        // weakness that the collisions of SHA-1 open (RFC 6194, section 3.3).
#pragma warning disable CA5350
        HMACSHA1.HashData(secret, counter, hash);
#pragma warning restore CA5350
        var offset = hash[^1] & 0x0f;
        var value = (BinaryPrimitives.ReadInt32BigEndian(hash[offset..]) & 0x7fffffff) % (int)Math.Pow(10, digits);
        hash.Clear();
        return value.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    private static SecretRef Ref(string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        return new SecretRef($"second-factor:{userId}", Scope, Kind);
    }
}
