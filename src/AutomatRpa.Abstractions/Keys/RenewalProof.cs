using System.Text;

namespace AutomatRpa.Abstractions.Keys;

/// <summary>What an agent's new key signs when it renews its credential (DEC-94, rule 5): the context, the agent
/// id and the fingerprint of the current credential, separated by a zero byte. The core and the agent build it the
/// same way; the signature is ECDSA P-256 with SHA-256 in IEEE P1363 format, or RSA-PSS with SHA-256.</summary>
public static class RenewalProof
{
    /// <summary>The prefix that binds the signature to this use and version.</summary>
    public const string Context = "automatrpa-renew-v1";

    /// <summary>The bytes the new key signs.</summary>
    public static byte[] Data(string agentId, string currentFingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentFingerprint);
        return Encoding.UTF8.GetBytes($"{Context}\0{agentId}\0{currentFingerprint}");
    }
}
