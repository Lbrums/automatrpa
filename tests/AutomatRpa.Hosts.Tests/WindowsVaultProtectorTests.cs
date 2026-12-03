extern alias CoreHost;

using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AutomatRpa.Abstractions;
using AutomatRpa.Core.Vault;
using AutomatRpa.Platform.Windows;
using CoreHost::AutomatRpa.Core.Host.Setup;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The Windows protections the core's setup relies on, with the real key stores (ADR-012, decision 2;
/// PoC-08 cases V1, V5 and V10 with the CNG protector, as permanent tests): the vault's master key under a
/// non-exportable CNG machine key, and the TLS key under DPAPI in the scope of the account that runs the core.
/// Windows only: on Linux the product uses the development file protector, covered by <see cref="CoreSetupTests"/>.</summary>
public sealed class WindowsVaultProtectorTests : IDisposable
{
    private static readonly RecoveryKeyFile Recovery = RecoveryKey.Create("fake recovery passphrase win");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-win-vault-").FullName;
    private readonly string keyName = "AutomatRpa-test-protector-" + Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            CngRsaKeys.Delete(keyName);
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void ADR_012_the_vault_opens_only_with_its_cng_machine_key_and_survives_a_rotation()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the CNG key storage provider is Windows only");
            return;
        }

        var keys = new HostProtectorKeys(directory);
        var protector = keys.Create(keyName);
        Assert.Equal((CngRsaKeys.Kind, keyName), (protector.Kind, protector.KeyName));
        var path = Path.Combine(directory, VaultStore.FileName);
        VaultStore.Create(path, protector, Recovery.PublicKey, TimeProvider.System);
        var secret = new SecretRef("secret-1", "env-prod", "password");
        var value = Encoding.UTF8.GetBytes("""{"password":"fake-value-0001"}""");

        using (var vault = VaultStore.Open(path, keys, TimeProvider.System))
        {
            vault.Put(secret, value);
            Assert.Equal(value, vault.Read(secret));
            vault.RotateMasterKey();
            Assert.Equal(value, vault.Read(secret));
        }

        // A new process opens it again with the same key (PoC-08, V5d).
        using (var reopened = VaultStore.Open(path, keys, TimeProvider.System))
        {
            Assert.Equal(value, reopened.Read(secret));
        }

        // Without the key nothing opens: the file alone is not enough (CA-011.2).
        keys.Delete(protector.Kind, protector.KeyName);
        Assert.Null(keys.Open(protector.Kind, protector.KeyName));
        Assert.Throws<VaultException>(() => VaultStore.Open(path, keys, TimeProvider.System));
    }

    [Fact]
    public void ADR_012_the_protector_key_is_rsa_3072_and_cannot_be_exported()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the CNG key storage provider is Windows only");
            return;
        }

        ProtectorKeyIsNotExportable();
    }

    [SupportedOSPlatform("windows")]
    private void ProtectorKeyIsNotExportable()
    {
        var publicKey = CngRsaKeys.Create(keyName);

        using var key = CngRsaKeys.Open(keyName);
        Assert.NotNull(key);
        Assert.Equal(CngRsaKeys.KeySizeBits, key.KeySize);
        Assert.Equal(publicKey, key.ExportSubjectPublicKeyInfo());
        Assert.ThrowsAny<CryptographicException>(() => key.ExportPkcs8PrivateKey());
        Assert.ThrowsAny<CryptographicException>(() => key.ExportParameters(includePrivateParameters: true));
        Assert.ThrowsAny<CryptographicException>(() => CngRsaKeys.Create(keyName));
        Assert.Null(CngRsaKeys.Open(keyName + "-missing"));
    }

    [Fact]
    public void RNF_003_a_blob_protected_for_the_account_opens_only_with_its_purpose()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("DPAPI is Windows only");
            return;
        }

        BlobOpensOnlyWithItsPurpose();
    }

    [SupportedOSPlatform("windows")]
    private static void BlobOpensOnlyWithItsPurpose()
    {
        var data = Encoding.UTF8.GetBytes("fake private key material 0001");

        var blob = UserProtectedData.Protect(data, "purpose-a");

        Assert.True(blob.AsSpan().IndexOf(data) < 0);
        Assert.Equal(data, UserProtectedData.Unprotect(blob, "purpose-a"));
        Assert.ThrowsAny<CryptographicException>(() => UserProtectedData.Unprotect(blob, "purpose-b"));
        blob[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => UserProtectedData.Unprotect(blob, "purpose-a"));
    }

    [Fact]
    public void RNF_002_the_stored_tls_certificate_keeps_its_key_and_the_file_never_holds_it_in_clear()
    {
        var store = new CoreCertificateStore(directory);
        Assert.Null(store.Load());
        using var certificate = CoreCertificateStore.SelfSigned(["core.fake.example", "127.0.0.1"], DateTimeOffset.UtcNow);

        store.Save(certificate);

        using var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.True(loaded.HasPrivateKey);
        Assert.Equal(CertificateFingerprints.Of(certificate), CertificateFingerprints.Of(loaded));
        using var key = loaded.GetECDsaPrivateKey()!;
        byte[] message = [1, 2, 3];
        var signature = key.SignData(message, HashAlgorithmName.SHA256);
        using var publicKey = certificate.GetECDsaPublicKey()!;
        Assert.True(publicKey.VerifyData(message, signature, HashAlgorithmName.SHA256));
        // The key file, and a public copy that the status reads without opening the key.
        var file = Assert.Single(Directory.GetFiles(Path.Combine(directory, "tls")), f => !f.EndsWith(".cer", StringComparison.Ordinal));
        using (var publicCopy = store.LoadPublic())
        {
            Assert.NotNull(publicCopy);
            Assert.False(publicCopy.HasPrivateKey);
            Assert.Equal(CertificateFingerprints.Of(certificate), CertificateFingerprints.Of(publicCopy));
        }

        if (OperatingSystem.IsWindows())
        {
            // Under DPAPI the file is not a PKCS#12 anyone else can load.
            Assert.EndsWith(".dpapi", file, StringComparison.Ordinal);
            Assert.ThrowsAny<CryptographicException>(() => X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(file), null));
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    [Fact]
    public void RNF_002_a_pfx_exported_from_the_machine_store_is_read_into_the_user_key_set_of_the_cores_account()
    {
        // Finding V-3 of the Windows validation: Export-PfxCertificate marks the key of a machine-store certificate
        // for the machine key set, which the core's virtual service account may not write (NTE_PERM).
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the machine key set is a Windows key store");
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var name = "AutomatRpa-test-tls-" + Guid.NewGuid().ToString("N");
        using var machineKey = CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
        {
            KeyCreationOptions = CngKeyCreationOptions.MachineKey,
            ExportPolicy = CngExportPolicies.AllowExport | CngExportPolicies.AllowPlaintextExport,
        });
        try
        {
            using var signer = new ECDsaCng(machineKey);
            var request = new CertificateRequest("CN=core.fake.example", signer, HashAlgorithmName.SHA256);
            using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));
            var pfx = certificate.Export(X509ContentType.Pkcs12, "fake pfx password");

            using var loaded = CoreCertificateStore.FromPkcs12(pfx, "fake pfx password", now);

            using var key = Assert.IsType<ECDsaCng>(loaded.GetECDsaPrivateKey());
            Assert.False(key.Key.IsMachineKey);
            var store = new CoreCertificateStore(directory);
            store.Save(loaded);
            using var stored = store.Load();
            using var storedKey = Assert.IsType<ECDsaCng>(stored!.GetECDsaPrivateKey());
            Assert.False(storedKey.Key.IsMachineKey);
        }
        finally
        {
            machineKey.Delete();
        }
    }
}
