using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace AutomatRpa.Core.Host.Api;

/// <summary>Marks a route of the public API as deprecated (RNF-011, CA-017.5; API specification, section 2.7;
/// provisional DEC-148). Until <paramref name="Sunset"/> the route keeps working and every response carries
/// <c>Deprecation</c> (RFC 9745), <c>Sunset</c> (RFC 8594) and a <c>Link</c> to the migration notes; from that date
/// on it answers 410 <c>route.retired</c> with the same headers, until a release removes it.</summary>
/// <param name="Deprecated">When the route was deprecated.</param>
/// <param name="Sunset">The published date after which the route stops working.</param>
/// <param name="Link">The documentation of the change, an absolute or a root-relative URL.</param>
public sealed record ApiDeprecation(DateTimeOffset Deprecated, DateTimeOffset Sunset, string Link)
{
    /// <summary>Adds the headers of <paramref name="deprecation"/> to the response and answers whether the route
    /// still works at <paramref name="now"/>.</summary>
    public static bool Announce(HttpContext http, ApiDeprecation deprecation, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(deprecation);
        var headers = http.Response.Headers;
        headers["Deprecation"] = "@" + deprecation.Deprecated.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        headers["Sunset"] = deprecation.Sunset.UtcDateTime.ToString("R", CultureInfo.InvariantCulture);
        headers.Append("Link", $"<{deprecation.Link}>; rel=\"deprecation\"; type=\"text/html\"");
        return now < deprecation.Sunset;
    }
}
