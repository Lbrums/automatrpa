using System.Security.Cryptography;
using AutomatRpa.Core.Vault;
using AutomatRpa.Platform.Windows;

namespace AutomatRpa.Core.Host.Setup;

/// <summary>The private keys that protect the vault's master key (ADR-012, decision 2), as the host gives them to
/// the vault module. On Windows a non-exportable CNG machine key of the platform module (AP-08). On Linux, which
/// is a development platform only (DEC-45), an RSA key in a file readable by the core's account alone: it keeps
/// the development and CI flows whole and is refused on Windows.</summary>
public sealed class HostProtectorKeys(string dataDirectory) : IProtectorKeys
{
    /// <summary>The storage kind of the Linux development key.</summary>
    public const string DevelopmentKind = "dev-file";

    private const int DevelopmentKeySizeBits = 3072;

    private string DevelopmentFile(string keyName) => Path.Combine(dataDirectory, "dev-keys", keyName + ".pkcs8");

    /// <summary>The protector key named <paramref name="keyName"/>. On Windows a key this account can open is
    /// used as it is: the installer creates it for the core's virtual service account, which cannot create a
    /// machine key itself (DEC-118); otherwise it is created, as when the core runs as an administrator.</summary>
    /// <exception cref="InvalidOperationException">On Windows the key exists and this account cannot open it.</exception>
    public ProtectorKey Create(string keyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        if (OperatingSystem.IsWindows())
        {
            using (var existing = CngRsaKeys.Open(keyName))
            {
                if (existing is not null)
                {
                    return new ProtectorKey(CngRsaKeys.Kind, keyName, existing.ExportSubjectPublicKeyInfo());
                }
            }

            try
            {
                return new ProtectorKey(CngRsaKeys.Kind, keyName, CngRsaKeys.Create(keyName));
            }
            catch (CryptographicException e)
            {
                // A virtual service account may not create a machine key (DEC-118), and one made for another
                // account cannot be opened here.
                throw new InvalidOperationException(
                    $"the vault's machine key '{keyName}' cannot be opened or created by the core's account: install the core with 'automatrpa install core', which creates it for the service ({e.Message})", e);
            }
        }

        using var rsa = RSA.Create(DevelopmentKeySizeBits);
        var file = DevelopmentFile(keyName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var bytes = rsa.ExportPkcs8PrivateKey();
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

        return new ProtectorKey(DevelopmentKind, keyName, rsa.ExportSubjectPublicKeyInfo());
    }

    /// <summary>The protector key named <paramref name="keyName"/> when it exists on this server, created
    /// otherwise: a restore onto the server that made the backup keeps its key (CA-018.4).</summary>
    public ProtectorKey Ensure(string keyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        if (!OperatingSystem.IsWindows())
        {
            using var existing = Open(DevelopmentKind, keyName);
            if (existing is not null)
            {
                return new ProtectorKey(DevelopmentKind, keyName, existing.ExportSubjectPublicKeyInfo());
            }
        }

        return Create(keyName);
    }

    /// <summary>Deletes a protector key; nothing happens when it does not exist.</summary>
    public void Delete(string kind, string keyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        if (kind == CngRsaKeys.Kind && OperatingSystem.IsWindows())
        {
            CngRsaKeys.Delete(keyName);
        }
        else if (kind == DevelopmentKind && !OperatingSystem.IsWindows() && File.Exists(DevelopmentFile(keyName)))
        {
            File.Delete(DevelopmentFile(keyName));
        }
    }

    /// <inheritdoc />
    public RSA? Open(string kind, string keyName)
    {
        if (kind == CngRsaKeys.Kind && OperatingSystem.IsWindows())
        {
            return CngRsaKeys.Open(keyName);
        }

        if (kind != DevelopmentKind || OperatingSystem.IsWindows() || !File.Exists(DevelopmentFile(keyName)))
        {
            return null;
        }

        var bytes = File.ReadAllBytes(DevelopmentFile(keyName));
        try
        {
            var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(bytes, out _);
            return rsa;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
