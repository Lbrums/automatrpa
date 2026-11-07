using AutomatRpa.Abstractions;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>The enrollment token of DEC-94, rule 1: the one-time code and the fingerprint of the core's TLS key,
/// which the agent pins before it sends the code.</summary>
public class EnrollmentTokensTests
{
    private const string Key = "sha256:00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    [Fact]
    public void DEC_94_a_token_reads_back_as_its_code_and_core_key()
    {
        var token = EnrollmentTokens.Format("ABCD-EFGH-JKMN-PQRS", Key);

        Assert.Equal("ABCD-EFGH-JKMN-PQRS@" + Key, token);
        Assert.True(EnrollmentTokens.TryParse("  " + token + "\n", out var code, out var key));
        Assert.Equal(("ABCD-EFGH-JKMN-PQRS", Key), (code, key));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABCD-EFGH")]
    [InlineData("@" + Key)]
    [InlineData("ABCD@sha256:0011")]
    [InlineData("ABCD@SHA256:00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff")]
    [InlineData("ABCD@sha256:00112233445566778899AABBCCDDEEFF00112233445566778899aabbccddeeff")]
    [InlineData("ABCD@sha256:g0112233445566778899aabbccddeeff00112233445566778899aabbccddeeff")]
    public void DEC_94_a_token_without_a_code_or_a_well_formed_key_is_not_read(string? token)
    {
        Assert.False(EnrollmentTokens.TryParse(token, out var code, out var key));
        Assert.Equal((null, null), (code, key));
    }

    [Fact]
    public void DEC_94_a_token_needs_a_well_formed_key()
    {
        Assert.Throws<ArgumentException>(() => EnrollmentTokens.Format("ABCD", "sha1:00"));
    }
}
