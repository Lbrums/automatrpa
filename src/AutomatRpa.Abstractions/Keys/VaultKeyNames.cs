using System.Security.Cryptography;
using System.Text;

namespace AutomatRpa.Abstractions.Keys;

/// <summary>The name of the key that protects the vault's master key (ADR-012, decision 2), shared by the core,
/// which uses it, and the installer, which creates it on Windows for the core's service account (DEC-118).</summary>
public static class VaultKeyNames
{
    /// <summary>The protector key of the installation whose data is in <paramref name="dataDirectory"/>: one key per
    /// data folder, so two installations or test cores on one server never share or delete each other's key. The
    /// same folder gives the same name whatever its case or a trailing separator.</summary>
    public static string Protector(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var folder = Path.GetFullPath(dataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(folder));
        return "AutomatRpa-vault-protector-" + Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }
}
