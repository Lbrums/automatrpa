using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Principal;

using AutomatRpa.Abstractions.Environments;

namespace AutomatRpa.Platform.Windows;

/// <summary>The per-slot outbound rules of the Windows Firewall (ADR-006, rule 8; RF-029; F-9 of PoC-04; DEC-141):
/// one block rule for the slot accounts (<c>LocalUserAuthorizedList</c>) whose remote addresses are every address
/// outside the allowed list, and, for each allowed address, a block rule of the TCP ports outside its allowed ports
/// and one of all its UDP ports, so a step reaches only the allowed destinations. Block rules win over allow rules,
/// so no other rule can open more. The main rule's description records the digest of the environment's list it was
/// applied for and how many port rules go with it: the agent compares that digest with the one each dispatch
/// carries (DEC-96, fail closed). Changing the firewall needs an administrator.</summary>
public static class SlotFirewall
{
    /// <summary>The rule's name when none is given.</summary>
    public const string DefaultRuleName = "AutomatRPA slot egress";

    private const string Grouping = "AutomatRPA";
    private const int Outbound = 2;
    private const int Block = 0;
    private const int AllProfiles = 0x7FFFFFFF;
    private const int Tcp = 6;
    private const int Udp = 17;
    private const string DigestMark = "list ";
    private const string CountMark = "; port rules ";

    /// <summary>Creates the rules, or updates them in place so the slots are never left without one, for
    /// <paramref name="slots"/>: every address outside <paramref name="allowed"/> blocked, and each allowed address
    /// open only on its TCP ports.</summary>
    /// <param name="slots">The slot accounts.</param>
    /// <param name="allowed">The allowed destinations, resolved.</param>
    /// <param name="digest">The digest of the environment's list they come from (DEC-141).</param>
    /// <param name="ruleName">The main rule's name; the port rules are named after it.</param>
    /// <exception cref="COMException">The firewall refused (the caller is not an administrator, for example).</exception>
    public static void Apply(IReadOnlyCollection<SecurityIdentifier> slots, IReadOnlyCollection<SlotDestination> allowed, string digest, string ruleName = DefaultRuleName)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(allowed);
        ArgumentException.ThrowIfNullOrWhiteSpace(digest);
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleName);
        if (slots.Count == 0)
        {
            throw new ArgumentException("the rule needs at least one slot", nameof(slots));
        }

        var users = "D:" + string.Concat(slots.Select(s => $"(A;;CC;;;{s.Value})"));
        var byAddress = allowed.GroupBy(d => Plain(d.Address)).ToDictionary(g => g.Key, g => g.SelectMany(d => d.Ports).ToHashSet());
        dynamic policy = Create("HNetCfg.FwPolicy2");
        var portRules = new List<(int Protocol, IPAddress Address, string? Ports)>();
        foreach (var (address, ports) in byAddress.OrderBy(p => p.Key.ToString(), StringComparer.Ordinal))
        {
            if (BlockedPorts(ports) is { Length: > 0 } blocked)
            {
                portRules.Add((Tcp, address, blocked));
            }

            portRules.Add((Udp, address, null));
        }

        // The port rules first, then the main rule that names them: a rule left half applied is refused by the agent.
        for (var i = 0; i < portRules.Count; i++)
        {
            var (protocol, address, ports) = portRules[i];
            Put(policy, PortRuleName(ruleName, i + 1), users, address.ToString(), protocol, ports,
                $"Blocks the AutomatRPA slot accounts from the ports of {address} outside the allowed list (RF-029).");
        }

        Put(policy, ruleName, users, BlockedAddresses(byAddress.Keys), null, null,
            $"Blocks the AutomatRPA slot accounts from every destination outside the allowed list (ADR-006, RF-029). {DigestMark}{digest}{CountMark}{portRules.Count}");
        for (var i = portRules.Count + 1; Find(policy, PortRuleName(ruleName, i)) is not null; i++)
        {
            policy.Rules.Remove(PortRuleName(ruleName, i));
        }
    }

    /// <summary>Applies the rule of the installer (DEC-96) before any list exists: <paramref name="allowed"/> on every
    /// TCP port. Without addresses it is the rule of an empty list, which an environment with no allowed destination
    /// accepts; with addresses the agent refuses attempts until <c>automatrpa slot firewall apply</c> applies the
    /// environment's list (DEC-141).</summary>
    public static void Apply(IReadOnlyCollection<SecurityIdentifier> slots, IReadOnlyCollection<IPAddress> allowed, string ruleName = DefaultRuleName)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        Apply(slots, [.. allowed.Select(a => new SlotDestination(a, [.. Enumerable.Range(1, 65535)]))],
            allowed.Count == 0 ? NetworkAllowlistDigest.Of(Array.Empty<(string Host, int Port)>()) : "installer", ruleName);
    }

    /// <summary>Removes the rules; nothing happens when they do not exist.</summary>
    public static void Remove(string ruleName = DefaultRuleName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleName);
        dynamic policy = Create("HNetCfg.FwPolicy2");
        while (Find(policy, ruleName) is not null)
        {
            policy.Rules.Remove(ruleName);
        }

        for (var i = 1; Find(policy, PortRuleName(ruleName, i)) is not null; i++)
        {
            while (Find(policy, PortRuleName(ruleName, i)) is not null)
            {
                policy.Rules.Remove(PortRuleName(ruleName, i));
            }
        }
    }

    /// <summary>Checks the rules the agent depends on (DEC-96, DEC-98, DEC-141): each exists, is enabled, blocks
    /// outbound traffic in every profile, applies to exactly <paramref name="slots"/> and has remote addresses; and
    /// the main rule was applied for <paramref name="digest"/>, the digest of the list the core sent. Reads only;
    /// any account may run it.</summary>
    /// <param name="slots">The agent's slot accounts.</param>
    /// <param name="digest">The digest of the environment's list, as the dispatch carries it.</param>
    /// <param name="ruleName">The main rule's name.</param>
    /// <returns>Null when the rules are in place, otherwise why not, in a sentence.</returns>
    public static string? VerifyList(IReadOnlyCollection<SecurityIdentifier> slots, string digest, string ruleName = DefaultRuleName)
    {
        ArgumentNullException.ThrowIfNull(digest);
        return Check(slots, digest, ruleName);
    }

    /// <summary>Checks the rules the agent depends on without comparing the list (DEC-98).</summary>
    public static string? Verify(IReadOnlyCollection<SecurityIdentifier> slots, string ruleName = DefaultRuleName) => Check(slots, null, ruleName);

    private static string? Check(IReadOnlyCollection<SecurityIdentifier> slots, string? digest, string ruleName)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleName);
        dynamic policy = Create("HNetCfg.FwPolicy2");
        if (Problem(policy, ruleName, slots) is { } problem)
        {
            return problem;
        }

        var (applied, count) = Applied((string?)Find(policy, ruleName)!.Description);
        if (digest is not null && applied != digest)
        {
            return applied == "installer" || applied is null
                ? $"the firewall rule '{ruleName}' was not applied for the environment's allowed list: run 'automatrpa slot firewall apply' on this server"
                : $"the environment's allowed list changed since the firewall rule '{ruleName}' was applied: run 'automatrpa slot firewall apply' on this server";
        }

        for (var i = 1; i <= count; i++)
        {
            if (Problem(policy, PortRuleName(ruleName, i), slots) is { } portProblem)
            {
                return portProblem;
            }
        }

        return null;
    }

    /// <summary>The digest and the number of port rules the main rule's description records.</summary>
    public static (string? Digest, int PortRules) Applied(string? description)
    {
        var text = description ?? string.Empty;
        var at = text.LastIndexOf(DigestMark, StringComparison.Ordinal);
        if (at < 0)
        {
            return (null, 0);
        }

        var rest = text[(at + DigestMark.Length)..];
        var split = rest.IndexOf(CountMark, StringComparison.Ordinal);
        return split < 0 || !int.TryParse(rest[(split + CountMark.Length)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count)
            ? (null, 0)
            : (rest[..split], count);
    }

    /// <summary>The TCP ports to block at an allowed address: every port outside <paramref name="allowed"/>, as the
    /// firewall takes them (<c>first-last</c> or one port, comma separated); empty when every port is allowed.</summary>
    public static string BlockedPorts(IEnumerable<int> allowed)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        var ranges = new List<string>();
        var next = 1;
        foreach (var port in allowed.Where(p => p is >= 1 and <= 65535).Distinct().Order())
        {
            if (port > next)
            {
                ranges.Add(port - 1 == next ? $"{next}" : $"{next}-{port - 1}");
            }

            next = port + 1;
        }

        if (next <= 65535)
        {
            ranges.Add(next == 65535 ? "65535" : $"{next}-65535");
        }

        return string.Join(",", ranges);
    }

    private static string PortRuleName(string ruleName, int index) => $"{ruleName} ports {index.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static void Put(dynamic policy, string name, string users, string addresses, int? protocol, string? ports, string description)
    {
        dynamic? rule = Find(policy, name);
        var added = rule is null;
        rule ??= Create("HNetCfg.FWRule");
        rule.Name = name;
        rule.Grouping = Grouping;
        rule.Description = description;
        rule.Direction = Outbound;
        rule.Action = Block;
        rule.Profiles = AllProfiles;
        if (protocol is { } p)
        {
            rule.Protocol = p;
            if (ports is not null)
            {
                rule.RemotePorts = ports;
            }
        }

        rule.RemoteAddresses = addresses;
        rule.LocalUserAuthorizedList = users;
        rule.Enabled = true;
        if (added)
        {
            policy.Rules.Add(rule);
        }
    }

    private static string? Problem(dynamic policy, string ruleName, IReadOnlyCollection<SecurityIdentifier> slots)
    {
        dynamic? rule = Find(policy, ruleName);
        if (rule is null)
        {
            return $"the firewall rule '{ruleName}' of the slots does not exist";
        }

        if (!(bool)rule.Enabled)
        {
            return $"the firewall rule '{ruleName}' is disabled";
        }

        if ((int)rule.Direction != Outbound || (int)rule.Action != Block)
        {
            return $"the firewall rule '{ruleName}' does not block outbound traffic";
        }

        if (((int)rule.Profiles & AllProfiles) != AllProfiles)
        {
            return $"the firewall rule '{ruleName}' does not apply to every network profile";
        }

        var addresses = (string?)rule.RemoteAddresses;
        if (string.IsNullOrWhiteSpace(addresses))
        {
            return $"the firewall rule '{ruleName}' has no remote addresses";
        }

        var users = UsersOf((string?)rule.LocalUserAuthorizedList);
        var expected = slots.Select(s => s.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return users.SetEquals(expected) ? null : $"the firewall rule '{ruleName}' does not apply to exactly the agent's slot accounts";
    }

    /// <summary>The SIDs an SDDL of <c>LocalUserAuthorizedList</c> allows: <c>D:(A;;CC;;;S-1-...)...</c>.</summary>
    public static HashSet<string> UsersOf(string? sddl)
    {
        var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ace in (sddl ?? string.Empty).Split('(', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var fields = ace.TrimEnd(')').Split(';');
            if (fields.Length == 6 && fields[0] == "A")
            {
                users.Add(fields[5]);
            }
        }

        return users;
    }

    /// <summary>The rule's remote addresses: every IPv4 and IPv6 address outside <paramref name="allowed"/>, as the
    /// ranges the firewall takes (<c>first-last</c>, comma separated).</summary>
    public static string BlockedAddresses(IEnumerable<IPAddress> allowed)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        var addresses = allowed.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToList();
        var ranges = new List<string>();
        Complement(addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork), 32, ranges);
        Complement(addresses.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6), 128, ranges);
        return string.Join(",", ranges);
    }

    private static void Complement(IEnumerable<IPAddress> allowed, int bits, List<string> ranges)
    {
        var max = (BigInteger.One << bits) - 1;
        var next = BigInteger.Zero;
        foreach (var value in allowed.Select(ToNumber).Distinct().Order())
        {
            if (value > next)
            {
                ranges.Add(Range(next, value - 1, bits));
            }

            next = value + 1;
        }

        if (next <= max)
        {
            ranges.Add(Range(next, max, bits));
        }
    }

    private static BigInteger ToNumber(IPAddress address) => new(address.GetAddressBytes(), isUnsigned: true, isBigEndian: true);

    private static string Range(BigInteger first, BigInteger last, int bits) => $"{ToAddress(first, bits)}-{ToAddress(last, bits)}";

    private static IPAddress ToAddress(BigInteger value, int bits)
    {
        var bytes = new byte[bits / 8];
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        raw.CopyTo(bytes, bytes.Length - raw.Length);
        return new IPAddress(bytes);
    }

    private static dynamic Create(string progId) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)!;

    private static dynamic? Find(dynamic policy, string ruleName)
    {
        try
        {
            return policy.Rules.Item(ruleName);
        }
        catch (Exception e) when (e is COMException or FileNotFoundException)
        {
            return null;
        }
    }
}
