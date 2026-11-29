extern alias CoreHost;

using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using CoreHost::AutomatRpa.Core.Host.Api;

namespace AutomatRpa.Hosts.Tests;

/// <summary>Deprecated routes (RNF-011, CA-017.5; API specification, section 2.7; provisional DEC-148), on two
/// test-only routes: no route of the product is deprecated in the v1.</summary>
public sealed partial class PublicApiTests
{
    private static readonly DateTimeOffset Deprecated = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static void DeprecatedRoutes(Microsoft.AspNetCore.Routing.RouteGroupBuilder api)
    {
        api.MapGet("/test/deprecated", () => Results.Json(new { works = true }))
            .WithMetadata(new ApiDeprecation(Deprecated, new DateTimeOffset(2999, 1, 1, 0, 0, 0, TimeSpan.Zero), "/docs/api/migrations#test"));
        api.MapGet("/test/retired", () => Results.Json(new { works = true }))
            .WithMetadata(new ApiDeprecation(Deprecated, new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero), "/docs/api/migrations#test"));
    }

    [Fact]
    public async Task CA_017_5_a_deprecated_route_keeps_working_until_its_published_date_and_warns_the_client()
    {
        await Start(routes: DeprecatedRoutes);
        await Login();

        var (status, body, response) = await Send(HttpMethod.Get, "test/deprecated");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True((bool)body!["works"]!);
        Assert.Equal("@" + Deprecated.ToUnixTimeSeconds(), Assert.Single(response.Headers.GetValues("Deprecation")));
        Assert.Equal("Tue, 01 Jan 2999 00:00:00 GMT", Assert.Single(response.Headers.GetValues("Sunset")));
        Assert.Equal("</docs/api/migrations#test>; rel=\"deprecation\"; type=\"text/html\"", Assert.Single(response.Headers.GetValues("Link")));

        // Past its published date it is gone, and still says why.
        var (retired, problem, gone) = await Send(HttpMethod.Get, "test/retired");
        Assert.Equal(HttpStatusCode.Gone, retired);
        Assert.Equal("route.retired", (string?)problem!["code"]);
        Assert.Equal("Wed, 01 Jul 2026 00:00:00 GMT", Assert.Single(gone.Headers.GetValues("Sunset")));

        // A route that is not deprecated says nothing of it.
        var (_, _, plain) = await Send(HttpMethod.Get, "session");
        Assert.False(plain.Headers.Contains("Deprecation"));
        Assert.False(plain.Headers.Contains("Sunset"));
    }
}
