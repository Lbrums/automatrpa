using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AutomatRpa.Platform.Windows;

/// <summary>The per-slot outbound rule of the Windows Firewall (ADR-006, rule 8; RF-029; F-9 of PoC-04): one block rule
/// for the slot accounts (<c>LocalUserAuthorizedList</c>) whose remote addresses are every address outside the
/// environment's allowed list, so a step reaches only the allowed destinations. Host names, ports, the flow-level
/// restriction and the audit of each block are RF-029's own work (M7); this is the mechanism. Changing the firewall
/// needs an administrator.</summary>
public static class SlotFirewall
{
    /// <summary>The rule's name when none is given.</summary>
    public const string DefaultRuleName = "AutomatRPA slot egress";

    private const string Grouping = "AutomatRPA";
    private const int Outbound = 2;
    private const int Block = 0;
    private const int AllProfiles = 0x7FFFFFFF;

    /// <summary>Creates the rule, or updates it in place so the slots are never left without one, for
    /// <paramref name="slots"/> and every address outside <paramref name="allowed"/>.</summary>
    /// <exception cref="COMException">The firewall refused (the caller is not an administrator, for example).</exception>
    public static void Apply(IReadOnlyCollection<SecurityIdentifier> slots, IReadOnlyCollection<IPAddress> allowed, string ruleName = DefaultRuleName)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(allowed);
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleName);
        if (slots.Count == 0)
        {
            throw new ArgumentException("the rule needs at least one slot", nameof(slots));
        }

        var users = "D:" + string.Concat(slots.Select(s => $"(A;;CC;;;{s.Value})"));
        var blocked = BlockedAddresses(allowed);
        dynamic policy = Create("HNetCfg.FwPolicy2");
        dynamic? rule = Find(policy, ruleName);
        var added = rule is null;
        rule ??= Create("HNetCfg.FWRule");
        rule.Name = ruleName;
        rule.Grouping = Grouping;
        rule.Description = "Blocks the AutomatRPA slot accounts from every destination outside the allowed list (ADR-006, RF-029).";
        rule.Direction = Outbound;
        rule.Action = Block;
        rule.Profiles = AllProfiles;
        rule.RemoteAddresses = blocked;
        rule.LocalUserAuthorizedList = users;
        rule.Enabled = true;
        if (added)
        {
            policy.Rules.Add(rule);
        }
    }

    /// <summary>Removes the rule; nothing happens when it does not exist.</summary>
    public static void Remove(string ruleName = DefaultRuleName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleName);
        dynamic policy = Create("HNetCfg.FwPolicy2");
        while (Find(policy, ruleName) is not null)
        {
            policy.Rules.Remove(ruleName);
        }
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
