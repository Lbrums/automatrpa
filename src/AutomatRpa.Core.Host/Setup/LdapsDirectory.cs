using System.Buffers.Binary;
using System.DirectoryServices.Protocols;
using System.Globalization;
using System.Net;
using System.Text;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;

namespace AutomatRpa.Core.Host.Setup;

/// <summary><see cref="IDirectory"/> over Active Directory with LDAPS only (RF-019, DEC-36, DEC-137; RNF-002): the
/// core binds as the person (simple bind of the UPN over TLS, the server certificate checked by the system's
/// trust store), reads the person's SID, name and every group it belongs to (<c>tokenGroups</c>, nested groups
/// included) and keeps no directory credential. Each domain controller is tried in order; an unreachable one is
/// skipped, and when none answers the login is refused as unavailable while local accounts keep working
/// (CA-019.9). The settings are read at every login, so a change applies without restart.</summary>
/// <remarks>Not validated against a real Active Directory in this environment: the tests use a fake
/// <see cref="IDirectory"/>; the parsing helpers are tested on their own.</remarks>
public sealed class LdapsDirectory(Func<DirectorySettings?> settings) : IDirectory
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    public bool Configured => settings() is not null;

    /// <inheritdoc />
    public DirectoryLogin Authenticate(string username, ReadOnlySpan<char> password)
    {
        if (settings() is not { } directory || password.IsEmpty || username is not { Length: > 0 and <= 256 } || username.Any(char.IsControl))
        {
            return DirectoryLogin.Invalid;
        }

        var principal = username.Contains('@', StringComparison.Ordinal) ? username : $"{username}@{directory.Domain}";
        // The LDAP client takes the password as a string; it lives only for this call.
        var credential = new NetworkCredential(principal, password.ToString());
        foreach (var host in directory.Hosts)
        {
            try
            {
                using var connection = new LdapConnection(new LdapDirectoryIdentifier(host, directory.Port, fullyQualifiedDnsHostName: true, connectionless: false),
                    credential, AuthType.Basic);
                connection.SessionOptions.ProtocolVersion = 3;
                connection.SessionOptions.SecureSocketLayer = true;
                connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
                connection.Timeout = Timeout;
                connection.Bind();
                return Read(connection, directory, principal);
            }
            catch (LdapException refused) when (refused.ErrorCode == 49)
            {
                // Invalid credentials: the directory answered, no other controller is asked.
                return DirectoryLogin.Invalid;
            }
            catch (LdapException)
            {
                // Server down, TLS refused or a timeout: try the next controller.
            }
            catch (DirectoryOperationException)
            {
                return DirectoryLogin.Invalid;
            }
            catch (Exception missing) when (missing is DllNotFoundException or TypeInitializationException or PlatformNotSupportedException)
            {
                // No LDAP library on this system (Linux without OpenLDAP): the directory is unavailable.
                return DirectoryLogin.Down;
            }
        }

        return DirectoryLogin.Down;
    }

    private static DirectoryLogin Read(LdapConnection connection, DirectorySettings directory, string principal)
    {
        var search = new SearchRequest(directory.BaseDn, $"(&(objectCategory=person)(objectClass=user)(userPrincipalName={Escape(principal)}))",
            SearchScope.Subtree, "objectSid", "sAMAccountName", "displayName")
        { SizeLimit = 2, TimeLimit = Timeout };
        var found = (SearchResponse)connection.SendRequest(search, Timeout);
        if (found.Entries.Count != 1)
        {
            return DirectoryLogin.Invalid;
        }

        var person = found.Entries[0];
        if (Bytes(person, "objectSid") is not { } sidBytes || Sid(sidBytes) is not { } sid || Text(person, "sAMAccountName") is not { } account)
        {
            return DirectoryLogin.Invalid;
        }

        // tokenGroups is computed: read on the person's own entry, with a base search.
        var tokens = (SearchResponse)connection.SendRequest(new SearchRequest(person.DistinguishedName, "(objectClass=*)", SearchScope.Base, "tokenGroups"), Timeout);
        var groupSids = tokens.Entries.Count == 1 && tokens.Entries[0].Attributes["tokenGroups"] is { } attribute
            ? attribute.GetValues(typeof(byte[])).Cast<byte[]>().Select(Sid).OfType<string>().Distinct(StringComparer.Ordinal).Take(1000).ToList()
            : [];
        var groups = new List<DirectoryGroup>();
        foreach (var chunk in groupSids.Chunk(50))
        {
            var filter = new StringBuilder("(|");
            foreach (var group in chunk)
            {
                filter.Append("(objectSid=").Append(Escape(group)).Append(')');
            }

            var names = (SearchResponse)connection.SendRequest(new SearchRequest(directory.BaseDn, filter.Append(')').ToString(), SearchScope.Subtree, "objectSid", "cn")
            { SizeLimit = 50, TimeLimit = Timeout }, Timeout);
            var byId = names.Entries.Cast<SearchResultEntry>()
                .Select(e => (Sid: Bytes(e, "objectSid") is { } b ? Sid(b) : null, Name: Text(e, "cn")))
                .Where(e => e.Sid is not null).ToDictionary(e => e.Sid!, e => e.Name, StringComparer.Ordinal);
            groups.AddRange(chunk.Select(g => new DirectoryGroup(g, byId.TryGetValue(g, out var name) && name is not null ? name : g)));
        }

        return new DirectoryLogin(DirectoryOutcome.Authenticated, sid, account, Text(person, "displayName"), groups);
    }

    private static byte[]? Bytes(SearchResultEntry entry, string name) =>
        entry.Attributes[name] is { Count: > 0 } attribute ? attribute.GetValues(typeof(byte[])).Cast<byte[]>().FirstOrDefault() : null;

    private static string? Text(SearchResultEntry entry, string name) =>
        entry.Attributes[name] is { Count: > 0 } attribute ? attribute.GetValues(typeof(string)).Cast<string>().FirstOrDefault() : null;

    /// <summary>The text form of a binary security identifier (<c>S-1-5-21-…</c>), or null when it is malformed.</summary>
    public static string? Sid(byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length < 8 || value[0] != 1 || value[1] > 15 || value.Length != 8 + (4 * value[1]))
        {
            return null;
        }

        long authority = 0;
        for (var i = 2; i < 8; i++)
        {
            authority = (authority << 8) | value[i];
        }

        var text = new StringBuilder("S-1-").Append(authority.ToString(CultureInfo.InvariantCulture));
        for (var i = 0; i < value[1]; i++)
        {
            text.Append('-').Append(BinaryPrimitives.ReadUInt32LittleEndian(value.AsSpan(8 + (4 * i), 4)).ToString(CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }

    /// <summary>An LDAP filter value with the characters of RFC 4515 escaped, so a login name never changes the
    /// filter.</summary>
    public static string Escape(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var escaped = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            _ = c switch
            {
                '*' => escaped.Append(@"\2a"),
                '(' => escaped.Append(@"\28"),
                ')' => escaped.Append(@"\29"),
                '\\' => escaped.Append(@"\5c"),
                '\0' => escaped.Append(@"\00"),
                _ => escaped.Append(c),
            };
        }

        return escaped.ToString();
    }
}
