using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using AutomatRpa.Abstractions;
using AutomatRpa.Platform.Windows;

namespace AutomatRpa.Agent.Tests;

/// <summary>The agent's credential key on Windows (DEC-94, rule 2; T-01; AP-08; DEC-119): a CNG key of the agent's
/// own account that cannot be exported, whose DACL gives full control only to SYSTEM and the account the agent runs as, bound again to its
/// certificate after a restart and deleted when retired. Runs on Windows Server with an elevated account (CI).</summary>
public sealed class CngMachineKeyStoreTests
{
    [Fact]
    public void DEC_94_the_agent_key_is_a_key_of_its_account_that_cannot_be_exported_and_signs()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("CNG keys exist only on Windows");
            return;
        }

        var store = new CngMachineKeyStore();
        var name = "automatrpa-test-" + Guid.NewGuid().ToString("N");
        try
        {
            using var certificate = store.Create(name, "agent-test");
            Assert.True(certificate.HasPrivateKey);
            Assert.Equal("agent-test", certificate.GetNameInfo(X509NameType.SimpleName, false));
            using (var key = CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.UserKey))
            {
                Assert.False(key.IsMachineKey);
                Assert.Equal(CngExportPolicies.None, key.ExportPolicy);
                Assert.ThrowsAny<CryptographicException>(() => key.Export(CngKeyBlobFormat.Pkcs8PrivateBlob));
                var dacl = new RawSecurityDescriptor(key.GetProperty("Security Descr", (CngPropertyOptions)0x4).GetValue()!, 0).DiscretionaryAcl!;
                using var me = WindowsIdentity.GetCurrent();
                var allowed = new HashSet<SecurityIdentifier>();
                foreach (var ace in dacl.Cast<CommonAce>())
                {
                    allowed.Add(ace.SecurityIdentifier);
                }

                Assert.Equal(new HashSet<SecurityIdentifier> { new(WellKnownSidType.LocalSystemSid, null), me.User! }, allowed);
            }

            // After a restart the agent binds its saved certificate to the stored key again.
            using var reopened = store.Open(name, certificate.RawData);
            Assert.NotNull(reopened);
            Assert.Equal(CertificateFingerprints.Of(certificate), CertificateFingerprints.Of(reopened));
            using var signer = reopened.GetECDsaPrivateKey()!;
            using var verifier = reopened.GetECDsaPublicKey()!;
            Assert.True(verifier.VerifyData("data"u8, signer.SignData("data"u8, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256));

            store.Delete(name);
            Assert.Null(store.Open(name, certificate.RawData));
            store.Delete(name);
        }
        finally
        {
            store.Delete(name);
        }
    }
}
