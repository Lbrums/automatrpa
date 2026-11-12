using System.Text;

namespace AutomatRpa.Platform.Windows;

/// <summary>DPAPI in the scope of the account that runs this process, for a secret a service keeps for itself on
/// its own server: the private key of the core's TLS certificate, which reaches the core over the local
/// administration channel (ADR-013) and which only the core's service account opens afterwards. Never the machine
/// scope, which opens for every local account, the slots included (ADR-012).</summary>
public static class UserProtectedData
{
    /// <summary>Protects <paramref name="data"/>, bound to <paramref name="purpose"/>: a blob moved to another
    /// purpose does not open.</summary>
    public static byte[] Protect(byte[] data, string purpose)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        return SlotPasswordStore.DpapiCall(data, Encoding.UTF8.GetBytes(purpose), protect: true);
    }

    /// <summary>Opens a blob of <see cref="Protect"/>. The caller zeroes the result.</summary>
    /// <exception cref="System.Security.Cryptography.CryptographicException">Another account, another server,
    /// another purpose, or not a blob.</exception>
    public static byte[] Unprotect(byte[] blob, string purpose)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        return SlotPasswordStore.DpapiCall(blob, Encoding.UTF8.GetBytes(purpose), protect: false);
    }
}
