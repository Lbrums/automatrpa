extern alias CoreHost;

using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Promotion;
using AutomatRpa.Platform.Windows;
using CoreHost::AutomatRpa.Core.Host.Setup;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The promotion signing key in the Windows key store (ADR-010, decision 3): a CNG machine key, ECDSA
/// P-256, not exportable, that signs a package the verification accepts, opened only by the accounts in its DACL
/// and deleted when retired. Windows only: the test gives the key to its own account in place of the core's
/// service account; on Linux the product uses the development key, covered by <see cref="UserRoutesTests"/>.</summary>
public sealed class WindowsPromotionKeyTests : IDisposable
{
    private readonly string name = "AutomatRpa-test-promotion-" + Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            CngEcdsaKeys.Delete(name, CngEcdsaKeys.SoftwareKind);
        }
    }

    [Fact]
    public void ADR_010_the_cng_promotion_key_signs_a_verifiable_package_cannot_be_exported_and_is_deleted()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the CNG key storage provider is Windows only");
        }
        else
        {
            Run();
        }
    }

    [SupportedOSPlatform("windows")]
    private void Run()
    {
        var account = WindowsIdentity.GetCurrent().User!;
        var spki = CngEcdsaKeys.Create(name, CngEcdsaKeys.SoftwareKind, account);
        Assert.Throws<CryptographicException>(() => CngEcdsaKeys.Create(name, CngEcdsaKeys.SoftwareKind, account));
        Assert.Throws<ArgumentOutOfRangeException>(() => CngEcdsaKeys.Open(name, "hsm"));

        var keys = new PromotionSigningKeys(Path.GetTempPath());
        using (var key = keys.Open(CngEcdsaKeys.SoftwareKind, name))
        {
            Assert.NotNull(key);
            Assert.Equal(256, key.KeySize);
            Assert.Equal(spki, key.ExportSubjectPublicKeyInfo());
            Assert.ThrowsAny<CryptographicException>(() => key.ExportParameters(includePrivateParameters: true));
            Assert.ThrowsAny<CryptographicException>(() => key.ExportPkcs8PrivateKey());

            var origin = "00000000-0000-7000-8000-00000000fa1e";
            var (zip, _, keyId) = PromotionPackage.Write(new JsonObject
            {
                ["formatVersion"] = 1,
                ["packageId"] = "00000000-0000-7000-8000-000000000001",
                ["origin"] = new JsonObject { ["installationId"] = origin },
            }, [new PackageFile("flow/fake/1.flow.yaml", "id: fake\n"u8.ToArray())], key);
            var (package, refusal) = PromotionPackage.Verify(zip, k => k == keyId ? new PinnedKey(keyId, spki, origin, true) : null, PackageLimits.Default);
            Assert.Null(refusal);
            Assert.Equal(PromotionPackage.KeyId(spki), package!.KeyId);
        }

        Assert.Null(keys.Open(CngEcdsaKeys.SoftwareKind, "AutomatRpa-test-promotion-missing"));
        keys.Delete(CngEcdsaKeys.SoftwareKind, name);
        Assert.Null(CngEcdsaKeys.Open(name, CngEcdsaKeys.SoftwareKind));
        CngEcdsaKeys.Delete(name, CngEcdsaKeys.SoftwareKind);
    }
}
