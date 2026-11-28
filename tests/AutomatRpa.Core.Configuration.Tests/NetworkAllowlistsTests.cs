using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Persistence;

namespace AutomatRpa.Core.Configuration.Tests;

/// <summary>The allowed network destinations of each environment and their digest (RF-029, DEC-141): one exact list
/// named by its digest, replaced whole in the caller's shared transaction.</summary>
public sealed class NetworkAllowlistsTests
{
    [Theory]
    [InlineData("erp.fake.example", "erp.fake.example")]
    [InlineData("ERP.Fake.Example.", "erp.fake.example")]
    [InlineData("localhost", "localhost")]
    [InlineData("10.0.0.5", "10.0.0.5")]
    [InlineData("2001:DB8::0:1", "2001:db8::1")]
    [InlineData("*.fake.example", null)]
    [InlineData("https://fake.example", null)]
    [InlineData("10.0.0.0/8", null)]
    [InlineData("10.1", null)]
    [InlineData("010.000.000.005", null)]
    [InlineData("fe80::1%3", null)]
    [InlineData("-bad.fake.example", null)]
    [InlineData("bad-.fake.example", null)]
    [InlineData("a..b", null)]
    [InlineData(" fake.example", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void RF_029_a_host_is_a_dns_name_or_an_ip_address_in_one_canonical_form(string? host, string? expected) =>
        Assert.Equal(expected, NetworkAllowlistDigest.Normalize(host));

    [Fact]
    public void RF_029_a_host_name_is_at_most_253_characters_and_a_label_63()
    {
        Assert.Null(NetworkAllowlistDigest.Normalize(new string('a', 64) + ".example"));
        Assert.Null(NetworkAllowlistDigest.Normalize(string.Join('.', Enumerable.Repeat(new string('a', 63), 4)) + "x"));
        Assert.NotNull(NetworkAllowlistDigest.Normalize(new string('a', 63) + ".example"));
    }

    [Fact]
    public void RF_029_the_digest_names_the_destinations_whatever_their_order_case_or_description()
    {
        var digest = NetworkAllowlistDigest.Of([new AllowedDestination("b.fake.example", 443, "b"), new AllowedDestination("a.fake.example", 80)]);
        Assert.Equal(digest, NetworkAllowlistDigest.Of([("A.fake.example", 80), ("b.fake.example", 443), ("a.fake.example", 80)]));
        Assert.NotEqual(digest, NetworkAllowlistDigest.Of([("a.fake.example", 80), ("b.fake.example", 444)]));
        // The empty list: the SHA-256 of nothing.
        Assert.Equal("sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", NetworkAllowlistDigest.Of(Array.Empty<AllowedDestination>()));
        // One line "host:port\n" per destination.
        Assert.Equal("sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("a.fake.example:80\n"u8)), NetworkAllowlistDigest.Of([("a.fake.example", 80)]));
    }

    [Fact]
    public void CA_029_3_a_list_is_replaced_whole_only_in_the_shared_transaction_and_refused_when_it_cannot_be_stored()
    {
        using var db = new CalendarDatabase();
        var lists = new NetworkAllowlists(db.Connection, db.Clock);
        Assert.Equal(NetworkAllowlistDigest.Of(Array.Empty<AllowedDestination>()), lists.Allowed("env-prod").Digest);

        Assert.Throws<InvalidOperationException>(() => lists.Replace("env-prod", [new AllowedDestination("fake.example", 443)], "tester"));
        using (var transaction = PlatformDatabase.BeginShared(db.Connection))
        {
            Assert.Throws<ArgumentException>(() => lists.Replace("env-prod", [new AllowedDestination("Fake.example", 443)], "tester"));
            var (before, after) = lists.Replace("env-prod", [new AllowedDestination("z.fake.example", 443, "Z"), new AllowedDestination("10.0.0.5", 1433)], "tester");
            Assert.Empty(before.Destinations);
            Assert.Equal(["10.0.0.5:1433", "z.fake.example:443"], after.Destinations.Select(d => $"{d.Host}:{d.Port}"));
            transaction.Commit();
        }

        Assert.Equal("Z", lists.Allowed("env-prod").Destinations[1].Description);
        Assert.Empty(lists.Allowed("env-dev").Destinations);
        using (var transaction = PlatformDatabase.BeginShared(db.Connection))
        {
            var (before, after) = lists.Replace("env-prod", [], "tester");
            Assert.Equal((2, 0), (before.Destinations.Count, after.Destinations.Count));
            transaction.Commit();
        }

        Assert.Empty(lists.Allowed("env-prod").Destinations);
    }

    [Fact]
    public void RF_029_a_list_has_at_most_1000_destinations_each_once_with_a_valid_port_and_a_short_description()
    {
        Assert.Null(NetworkAllowlists.Problem([new AllowedDestination("fake.example", 1), new AllowedDestination("fake.example", 65535, new string('d', 200))]));
        Assert.NotNull(NetworkAllowlists.Problem([.. Enumerable.Range(1, NetworkAllowlists.MaxEntries + 1).Select(p => new AllowedDestination("fake.example", p))]));
        Assert.NotNull(NetworkAllowlists.Problem([new AllowedDestination("fake.example", 0)]));
        Assert.NotNull(NetworkAllowlists.Problem([new AllowedDestination("fake.example", 65536)]));
        Assert.NotNull(NetworkAllowlists.Problem([new AllowedDestination("fake.example", 443, new string('d', 201))]));
        Assert.NotNull(NetworkAllowlists.Problem([new AllowedDestination("fake.example", 443), new AllowedDestination("fake.example", 443, "again")]));
        Assert.NotNull(NetworkAllowlists.Problem([new AllowedDestination("*.fake.example", 443)]));
    }
}
