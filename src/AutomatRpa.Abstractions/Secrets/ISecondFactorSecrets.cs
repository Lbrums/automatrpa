namespace AutomatRpa.Abstractions.Secrets;

/// <summary>The secrets of the people's time-based second factor (RF-019, DEC-144), owned by the vault module: each is
/// sealed in the vault (ADR-012) and checked there, so the identity module never reads one back. The secret leaves
/// the core only once, when the person enables the second factor and copies it into an authenticator.</summary>
public interface ISecondFactorSecrets
{
    /// <summary>Keeps <paramref name="secret"/> for the person <paramref name="userId"/>, replacing any earlier one.
    /// The caller keeps ownership of the bytes and zeroes them.</summary>
    void Store(string userId, ReadOnlySpan<byte> secret);

    /// <summary>The time step (RFC 6238, 30 s) at which <paramref name="code"/> is the person's code, within one step
    /// of <paramref name="at"/>; null when it is no code of the person's secret, or the person has none.</summary>
    long? Match(string userId, string code, DateTimeOffset at);

    /// <summary>Forgets the person's secret (crypto-shredding). False when there was none.</summary>
    bool Remove(string userId);
}
