using System.Security.Cryptography;
using System.Text;
using AutomatRpa.Core.Configuration;

namespace AutomatRpa.Core.Vault.Tests;

/// <summary>The people's second-factor secrets in the vault (RF-019, DEC-144): codes by RFC 6238 and a secret that
/// stays in the vault. The secrets are obviously fake.</summary>
public sealed class SecondFactorVaultTests : IDisposable
{
    private static readonly RecoveryKeyFile Recovery = RecoveryKey.Create("fake recovery passphrase 0003");
    private static readonly byte[] Seed = Encoding.ASCII.GetBytes("12345678901234567890");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-second-factor-").FullName;
    private readonly RSA protector = RSA.Create(2048);
    private readonly VaultStore vault;

    public SecondFactorVaultTests()
    {
        var path = Path.Combine(directory, VaultStore.FileName);
        VaultStore.Create(path, new ProtectorKey("test", "p", protector.ExportSubjectPublicKeyInfo()), Recovery.PublicKey, TimeProvider.System);
        vault = VaultStore.Open(path, new Keys(protector), TimeProvider.System);
        Factors = new SecondFactorVault(vault);
    }

    private SecondFactorVault Factors { get; }

    public void Dispose()
    {
        vault.Dispose();
        protector.Dispose();
        VaultPools.Clear(directory);
        Directory.Delete(directory, recursive: true);
    }

    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void RF_019_codes_follow_the_test_vectors_of_rfc_6238(long unixSeconds, string expected)
    {
        var step = SecondFactorVault.Step(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));

        Assert.Equal(expected, SecondFactorVault.Code(Seed, step, digits: 8));
        Assert.Equal(expected[2..], SecondFactorVault.Code(Seed, step));
    }

    [Fact]
    public void RF_019_a_code_matches_its_step_and_one_step_each_side()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1234567890);
        var step = SecondFactorVault.Step(at);
        Factors.Store("user-1", Seed);

        Assert.Equal(step, Factors.Match("user-1", SecondFactorVault.Code(Seed, step), at));
        Assert.Equal(step - 1, Factors.Match("user-1", SecondFactorVault.Code(Seed, step - 1), at));
        Assert.Equal(step + 1, Factors.Match("user-1", SecondFactorVault.Code(Seed, step + 1), at));
        Assert.Null(Factors.Match("user-1", SecondFactorVault.Code(Seed, step - 2), at));
        Assert.Null(Factors.Match("user-1", SecondFactorVault.Code(Seed, step + 2), at));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData("１２３４５６")]
    public void RF_019_a_code_that_is_not_six_ascii_digits_never_matches(string code)
    {
        Factors.Store("user-1", Seed);

        Assert.Null(Factors.Match("user-1", code, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void RF_019_a_person_without_a_secret_or_with_a_removed_one_matches_nothing()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1234567890);
        var code = SecondFactorVault.Code(Seed, SecondFactorVault.Step(at));

        Assert.Null(Factors.Match("user-1", code, at));
        Assert.False(Factors.Remove("user-1"));

        Factors.Store("user-1", Seed);
        Assert.Null(Factors.Match("user-2", code, at));
        Assert.True(Factors.Remove("user-1"));
        Assert.Null(Factors.Match("user-1", code, at));
    }

    [Fact]
    public void RF_019_the_secret_is_a_vault_value_of_its_own_kind_and_scope_and_has_at_least_128_bits()
    {
        Assert.Throws<ArgumentException>(() => Factors.Store("user-1", new byte[15]));
        Assert.Throws<ArgumentException>(() => Factors.Store(" ", Seed));

        Factors.Store("user-1", Seed);

        var stored = vault.Read(new SecretRef("second-factor:user-1", SecondFactorVault.Scope, SecondFactorVault.Kind));
        Assert.Equal(Seed, stored);
        // Bound to its kind and scope by the associated data: read as another kind, the value does not open.
        Assert.ThrowsAny<VaultException>(() => vault.Read(new SecretRef("second-factor:user-1", SecondFactorVault.Scope, "token")));
    }

    [Fact]
    public void RF_019_storing_again_replaces_the_secret()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1234567890);
        var step = SecondFactorVault.Step(at);
        var other = Encoding.ASCII.GetBytes("FAKE-OTHER-SECRET-0001");
        Factors.Store("user-1", Seed);

        Factors.Store("user-1", other);

        Assert.Null(Factors.Match("user-1", SecondFactorVault.Code(Seed, step), at));
        Assert.Equal(step, Factors.Match("user-1", SecondFactorVault.Code(other, step), at));
    }

    private sealed class Keys(RSA key) : IProtectorKeys
    {
        public RSA? Open(string kind, string keyName)
        {
            var copy = RSA.Create();
            copy.ImportParameters(key.ExportParameters(includePrivateParameters: true));
            return copy;
        }
    }
}
