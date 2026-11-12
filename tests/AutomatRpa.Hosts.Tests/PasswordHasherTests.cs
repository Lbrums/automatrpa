using AutomatRpa.Core.Identity;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The password hash of local users (RF-019; Data model, <c>users.password_hash</c>).</summary>
public class PasswordHasherTests
{
    [Fact]
    public void RF_019_a_hash_is_salted_self_describing_and_verifies_only_its_password()
    {
        var first = PasswordHasher.Hash("fake-password-0001");
        var second = PasswordHasher.Hash("fake-password-0001");

        Assert.NotEqual(first, second);
        Assert.StartsWith("pbkdf2-sha256$600000$", first, StringComparison.Ordinal);
        Assert.DoesNotContain("fake-password-0001", first, StringComparison.Ordinal);
        Assert.True(PasswordHasher.Verify(first, "fake-password-0001"));
        Assert.True(PasswordHasher.Verify(second, "fake-password-0001"));
        Assert.False(PasswordHasher.Verify(first, "fake-password-0002"));
        Assert.False(PasswordHasher.NeedsRehash(first));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plain")]
    [InlineData("bcrypt$10$c2FsdA==$aGFzaA==")]
    [InlineData("pbkdf2-sha256$0$c2FsdA==$aGFzaA==")]
    [InlineData("pbkdf2-sha256$600000$not base64$aGFzaA==")]
    [InlineData("pbkdf2-sha256$600000$c2FsdA==$")]
    public void RF_019_a_hash_this_version_does_not_understand_never_verifies(string? stored)
    {
        Assert.False(PasswordHasher.Verify(stored, "fake-password-0001"));
        Assert.True(PasswordHasher.NeedsRehash(stored));
    }

    [Fact]
    public void RF_019_a_weaker_work_factor_still_verifies_and_asks_for_a_new_hash()
    {
        var salt = Convert.ToBase64String(new byte[16]);
        var hash = Convert.ToBase64String(System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
            "fake-password-0001", new byte[16], 1000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32));
        var stored = $"pbkdf2-sha256$1000${salt}${hash}";

        Assert.True(PasswordHasher.Verify(stored, "fake-password-0001"));
        Assert.True(PasswordHasher.NeedsRehash(stored));
    }

    [Fact]
    public void RF_019_a_password_outside_the_length_limits_is_refused()
    {
        Assert.Throws<ArgumentException>(() => PasswordHasher.Hash("short"));
        Assert.Throws<ArgumentException>(() => PasswordHasher.Hash(new string('a', 257)));
        Assert.False(PasswordHasher.Verify(PasswordHasher.Hash("fake-password-0001"), new string('a', 257)));
    }
}
