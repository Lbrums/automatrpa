using System.Security.Cryptography;
using AutomatRpa.Platform.Windows;

namespace AutomatRpa.Core.Host.Setup;

/// <summary>Where the installation's promotion signing key lives (ADR-010, decision 3). On Windows a
/// non-exportable CNG machine key of the platform module (AP-08), created by the elevated local CLI for the core's
/// service account. On Linux, a development platform only (DEC-45), an ECDSA key in a file readable by the core's
/// account alone, created by the core itself; it keeps the development and CI flows whole and is refused on
/// Windows.</summary>
public sealed class PromotionSigningKeys(string dataDirectory)
{
    /// <summary>The storage kind of the Linux development key.</summary>
    public const string DevelopmentKind = "dev-file";

    private string DevelopmentFile(string keyName) => Path.Combine(dataDirectory, "dev-keys", keyName + ".ec.pkcs8");

    /// <summary>A new key name, unique to this installation and time.</summary>
    public static string NewName(DateTimeOffset now) => "AutomatRPA-promotion-" + Guid.CreateVersion7(now).ToString("N");

    /// <summary>Creates the Linux development key <paramref name="keyName"/>.</summary>
    /// <returns>Its public key, SubjectPublicKeyInfo (DER).</returns>
    /// <exception cref="PlatformNotSupportedException">On Windows, where the local CLI creates the CNG key.</exception>
    public byte[] CreateDevelopment(string keyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("on Windows the local CLI creates the promotion key in the machine's key store");
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var file = DevelopmentFile(keyName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var bytes = key.ExportPkcs8PrivateKey();
        try
        {
            using var stream = new FileStream(file, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        return key.ExportSubjectPublicKeyInfo();
    }

    /// <summary>The key, or null when it does not exist or this account may not open it. The caller disposes it.</summary>
    public ECDsa? Open(string kind, string keyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        if (kind is "cng" or "tpm")
        {
            return OperatingSystem.IsWindows() ? CngEcdsaKeys.Open(keyName, kind) : null;
        }

        if (kind != DevelopmentKind || OperatingSystem.IsWindows() || !File.Exists(DevelopmentFile(keyName)))
        {
            return null;
        }

        var bytes = File.ReadAllBytes(DevelopmentFile(keyName));
        try
        {
            var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(bytes, out _);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Deletes a retired key; nothing happens when it does not exist.</summary>
    public void Delete(string kind, string keyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        if (kind is "cng" or "tpm")
        {
            if (OperatingSystem.IsWindows())
            {
                CngEcdsaKeys.Delete(keyName, kind);
            }
        }
        else if (kind == DevelopmentKind && !OperatingSystem.IsWindows() && File.Exists(DevelopmentFile(keyName)))
        {
            File.Delete(DevelopmentFile(keyName));
        }
    }
}
