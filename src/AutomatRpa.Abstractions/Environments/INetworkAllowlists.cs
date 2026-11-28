using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AutomatRpa.Abstractions.Environments;

/// <summary>One allowed network destination of an environment's attempts (RF-029, Data model
/// <c>network_allowlist</c>): a DNS name or an IP address, and a TCP port.</summary>
/// <param name="Host">A DNS name in lower case, or an IP address in its canonical text.</param>
/// <param name="Port">1 to 65535.</param>
/// <param name="Description">Why the destination is allowed, or null.</param>
public sealed record AllowedDestination(string Host, int Port, string? Description = null);

/// <summary>The allowed destinations of an environment with the digest that names them (RF-029, DEC-141).</summary>
/// <param name="Destinations">The destinations, ordered by host and port.</param>
/// <param name="Digest">The digest of <see cref="NetworkAllowlistDigest"/>.</param>
public sealed record NetworkAllowlistSnapshot(IReadOnlyList<AllowedDestination> Destinations, string Digest);

/// <summary>The allowed destinations of each environment, owned by the configuration module (RF-029).</summary>
public interface INetworkAllowlists
{
    /// <summary>The list of <paramref name="environmentId"/>; empty when nothing is allowed. Reads in the caller's
    /// shared transaction when one is open.</summary>
    NetworkAllowlistSnapshot Allowed(string environmentId);
}

/// <summary>The digest of an allowed list (DEC-141): <c>sha256:</c> and the hex of the SHA-256 of one line
/// <c>host:port</c> per destination, the host in lower case, ordinal order, each line ending in a line feed. The
/// core, the agent and the CLI compute it the same way, so the rule the CLI applied names the list it came
/// from, and the agent refuses attempts while the two differ (DEC-96, fail closed).</summary>
public static class NetworkAllowlistDigest
{
    /// <summary>The digest of <paramref name="destinations"/>; descriptions do not count.</summary>
    public static string Of(IEnumerable<(string Host, int Port)> destinations)
    {
        ArgumentNullException.ThrowIfNull(destinations);
        var lines = destinations.Select(d => string.Create(CultureInfo.InvariantCulture, $"{d.Host.ToLowerInvariant()}:{d.Port}\n"))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(lines))));
    }

    /// <summary>The digest of <paramref name="destinations"/>.</summary>
    public static string Of(IEnumerable<AllowedDestination> destinations) => Of(destinations.Select(d => (d.Host, d.Port)));

    /// <summary>The host as stored: an IP address in its canonical text, or a DNS name in lower case; null when it
    /// is neither (a wildcard, a URL, a range, a name longer than 253 characters or with a bad label).</summary>
    public static string? Normalize(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253 || host.Trim() != host)
        {
            return null;
        }

        if (host.Contains(':', StringComparison.Ordinal))
        {
            return IPAddress.TryParse(host, out var v6) && v6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !host.Contains('%', StringComparison.Ordinal)
                ? v6.ToString() : null;
        }

        if (host.All(c => char.IsAsciiDigit(c) || c == '.'))
        {
            // Only the dotted quad as written canonically: no short or octal forms.
            return IPAddress.TryParse(host, out var v4) && v4.ToString() == host ? host : null;
        }

        var name = host.TrimEnd('.').ToLowerInvariant();
        var labels = name.Split('.');
        return labels.Length >= 1 && labels.All(Label) ? name : null;

        static bool Label(string label) => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-'
            && label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
    }
}

/// <summary>An allowed destination as the slot rule takes it (RF-029, DEC-141): an address and the TCP ports the
/// slots may reach there.</summary>
/// <param name="Address">The address, resolved from the allowed host when it was a name.</param>
/// <param name="Ports">The allowed TCP ports, 1 to 65535.</param>
public sealed record SlotDestination(IPAddress Address, IReadOnlyCollection<int> Ports);
