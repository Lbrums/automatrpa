using System.Diagnostics.CodeAnalysis;

namespace AutomatRpa.Abstractions;

/// <summary>The text an administrator copies from the core's server to an agent's server to enroll it (DEC-94,
/// rule 1): the one-time code, <c>@</c>, and the fingerprint of the core's TLS key in the form of
/// <see cref="CertificateFingerprints"/>, such as <c>ABCD-EFGH-...@sha256:0f1e...</c>. The agent pins that
/// fingerprint before it sends the code. The token is a secret until it is used.</summary>
public static class EnrollmentTokens
{
    private const string Prefix = "sha256:";

    /// <summary>The token of <paramref name="code"/> for a core whose key has <paramref name="coreFingerprint"/>.</summary>
    public static string Format(string code, string coreFingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(coreFingerprint);
        if (!IsFingerprint(coreFingerprint))
        {
            throw new ArgumentException("not a key fingerprint", nameof(coreFingerprint));
        }

        return code + "@" + coreFingerprint;
    }

    /// <summary>Reads a token. Spaces around it are ignored; the fingerprint must be <c>sha256:</c> and 64
    /// lowercase hex digits, as <see cref="CertificateFingerprints.Of"/> writes it.</summary>
    public static bool TryParse(string? token, [NotNullWhen(true)] out string? code, [NotNullWhen(true)] out string? coreFingerprint)
    {
        code = null;
        coreFingerprint = null;
        var text = token?.Trim() ?? string.Empty;
        var at = text.LastIndexOf('@');
        if (at <= 0 || !IsFingerprint(text[(at + 1)..]))
        {
            return false;
        }

        code = text[..at];
        coreFingerprint = text[(at + 1)..];
        return true;
    }

    private static bool IsFingerprint(string text) =>
        text.Length == Prefix.Length + 64 && text.StartsWith(Prefix, StringComparison.Ordinal) && text[Prefix.Length..].All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
}
