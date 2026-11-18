using System.Globalization;
using System.Security.Cryptography;

namespace AutomatRpa.Core.Identity;

/// <summary>The password hash of local users (RF-019: "an algorithm made for passwords"; Data model,
/// <c>users.password_hash</c>, a self-describing string). PBKDF2-HMAC-SHA256 from the standard library, with the
/// same work factor ADR-012 took for the recovery passphrase (600 000 iterations, Q-12.5), so no dependency is
/// added. The string is <c>pbkdf2-sha256$&lt;iterations&gt;$&lt;salt&gt;$&lt;hash&gt;</c>, salt and hash in
/// base64: a later change of algorithm or work factor is seen per user and applied at the next login.</summary>
public static class PasswordHasher
{
    /// <summary>The algorithm name at the start of every hash string.</summary>
    public const string Algorithm = "pbkdf2-sha256";

    /// <summary>Iterations of new hashes.</summary>
    public const int Iterations = 600_000;

    /// <summary>Shortest password a local user may have.</summary>
    public const int MinimumLength = 12;

    /// <summary>Longest password accepted, so a huge input cannot be used to burn CPU.</summary>
    public const int MaximumLength = 256;

    private const int SaltSize = 16;
    private const int HashSize = 32;

    /// <summary>Why <paramref name="password"/> is not acceptable, or null when it is.</summary>
    public static string? Problem(ReadOnlySpan<char> password) =>
        password.Length < MinimumLength ? $"the password needs at least {MinimumLength} characters"
        : password.Length > MaximumLength ? $"the password has at most {MaximumLength} characters"
        : null;

    /// <summary>Hashes <paramref name="password"/> with a new random salt.</summary>
    /// <exception cref="ArgumentException">The password is too short or too long.</exception>
    public static string Hash(ReadOnlySpan<char> password)
    {
        if (Problem(password) is { } problem)
        {
            throw new ArgumentException(problem, nameof(password));
        }

        Span<byte> salt = stackalloc byte[SaltSize];
        RandomNumberGenerator.Fill(salt);
        Span<byte> hash = stackalloc byte[HashSize];
        Rfc2898DeriveBytes.Pbkdf2(password, salt, hash, Iterations, HashAlgorithmName.SHA256);
        return string.Create(CultureInfo.InvariantCulture, $"{Algorithm}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    /// <summary>Whether <paramref name="password"/> is the one of <paramref name="stored"/>. A string this
    /// version does not understand never verifies. The comparison takes the same time whatever differs.</summary>
    public static bool Verify(string? stored, ReadOnlySpan<char> password)
    {
        if (password.Length > MaximumLength || !TryParse(stored, out var iterations, out var salt, out var expected))
        {
            return false;
        }

        Span<byte> actual = stackalloc byte[expected.Length];
        Rfc2898DeriveBytes.Pbkdf2(password, salt, actual, iterations, HashAlgorithmName.SHA256);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>Whether <paramref name="stored"/> was made with an older algorithm or work factor, or is not a
    /// hash of this version at all, and should be replaced at the next successful login.</summary>
    public static bool NeedsRehash(string? stored) => !TryParse(stored, out var iterations, out _, out _) || iterations != Iterations;

    private static bool TryParse(string? stored, out int iterations, out byte[] salt, out byte[] hash)
    {
        (iterations, salt, hash) = (0, [], []);
        var parts = stored?.Split('$');
        if (parts is not { Length: 4 } || parts[0] != Algorithm
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out iterations) || iterations is < 1 or > 10_000_000)
        {
            return false;
        }

        try
        {
            salt = Convert.FromBase64String(parts[2]);
            hash = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        return salt.Length > 0 && hash.Length is > 0 and <= 64;
    }
}
