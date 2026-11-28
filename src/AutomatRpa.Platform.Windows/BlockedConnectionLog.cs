using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using AutomatRpa.Abstractions.Isolation;
using Microsoft.Win32.SafeHandles;

namespace AutomatRpa.Platform.Windows;

/// <summary>The blocked outbound connections the Windows Filtering Platform records in the Security log (RF-029,
/// CA-029.1, DEC-143): event 5157, written when the audit subcategory "Filtering Platform Connection" records
/// failures. <c>slot firewall apply</c> and the installer turn that on (<see cref="EnableAudit"/>); the agent's
/// account reads the log as a member of Event Log Readers, its only right beyond ADR-006 rule 2.</summary>
public sealed class BlockedConnectionLog : IBlockedConnectionSource
{
    /// <summary>The event of a connection the platform blocked.</summary>
    public const int EventId = 5157;

    /// <summary>The audit subcategory "Filtering Platform Connection".</summary>
    public static readonly Guid Subcategory = new("0cce9226-69ae-11d9-bed3-505054503030");

    // The category "Object Access", which holds the subcategory.
    private static readonly Guid Category = new("6997984a-797a-11d9-bed3-505054503030");

    private const string Channel = "Security";
    private const string Outbound = "%%14593";
    private const uint AuditFailure = 0x2;
    private const int QueryChannelPath = 0x1;
    private const int QueryForward = 0x100;
    private const int QueryReverse = 0x200;
    private const int RenderXml = 1;
    private const int NoMoreItems = 259;
    private const int AccessDenied = 5;
    private const int InsufficientBuffer = 122;
    private const int Batch = 64;

    /// <inheritdoc />
    public long Latest()
    {
        using var query = Query("*", QueryReverse);
        foreach (var xml in Read(query, 1))
        {
            return RecordId(xml);
        }

        return 0;
    }

    /// <inheritdoc />
    public IReadOnlyList<BlockedConnection> After(long recordId, int max)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(recordId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        using var query = Query(string.Create(CultureInfo.InvariantCulture, $"*[System[(EventID={EventId}) and (EventRecordID>{recordId})]]"), QueryForward);
        var found = new List<BlockedConnection>();
        foreach (var xml in Read(query, max))
        {
            if (Parse(xml) is { } blocked)
            {
                found.Add(blocked);
            }
        }

        return found;
    }

    /// <summary>The blocked outbound connection of one event's XML, or null for another event, an inbound one or
    /// a record that does not read as one.</summary>
    public static BlockedConnection? Parse(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        XElement root;
        try
        {
            root = XElement.Parse(xml);
        }
        catch (XmlException)
        {
            return null;
        }

        var ns = root.Name.Namespace;
        var system = root.Element(ns + "System");
        var data = root.Element(ns + "EventData")?.Elements(ns + "Data")
            .Where(d => d.Attribute("Name") is not null)
            .GroupBy(d => (string)d.Attribute("Name")!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
        if (system is null || data is null || system.Element(ns + "EventID")?.Value != EventId.ToString(CultureInfo.InvariantCulture)
            || data.GetValueOrDefault("Direction") != Outbound
            || !long.TryParse(system.Element(ns + "EventRecordID")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var record)
            || !DateTimeOffset.TryParse((string?)system.Element(ns + "TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            || !int.TryParse(data.GetValueOrDefault("ProcessID"), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            || !int.TryParse(data.GetValueOrDefault("DestPort"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port > 65535
            || !int.TryParse(data.GetValueOrDefault("Protocol"), NumberStyles.None, CultureInfo.InvariantCulture, out var protocol)
            || !System.Net.IPAddress.TryParse(data.GetValueOrDefault("DestAddress"), out var destination))
        {
            return null;
        }

        // The application is a device path, such as \device\harddiskvolume2\python\python.exe: its file name only.
        var application = data.GetValueOrDefault("Application") ?? string.Empty;
        application = application[(application.LastIndexOfAny(['\\', '/']) + 1)..];
        return new BlockedConnection(record, at, pid, application.Length > 260 ? application[..260] : application, destination.ToString(), port,
            protocol switch { 6 => "tcp", 17 => "udp", _ => protocol.ToString(CultureInfo.InvariantCulture) });
    }

    /// <summary>Whether the platform records blocked connections.</summary>
    public static bool AuditEnabled()
    {
        // An administrator reads the policy with this right; without it the call may still be allowed.
        SlotProcessRights.Enable(["SeSecurityPrivilege"]);
        if (!AuditQuerySystemPolicy([Subcategory], 1, out var policy))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            return (Marshal.PtrToStructure<AuditPolicy>(policy).AuditingInformation & AuditFailure) != 0;
        }
        finally
        {
            AuditFree(policy);
        }
    }

    /// <summary>Makes the platform record blocked connections (the failures of the subcategory), keeping what it
    /// records already. Needs an administrator.</summary>
    /// <exception cref="Win32Exception">The caller may not change the audit policy.</exception>
    public static void EnableAudit()
    {
        if (!SlotProcessRights.Enable(["SeSecurityPrivilege"]))
        {
            throw new Win32Exception(1314, "the caller does not hold the right to manage auditing (SeSecurityPrivilege)");
        }

        uint current = 0;
        if (AuditQuerySystemPolicy([Subcategory], 1, out var policy))
        {
            current = Marshal.PtrToStructure<AuditPolicy>(policy).AuditingInformation;
            AuditFree(policy);
        }

        if (!AuditSetSystemPolicy([new AuditPolicy { Subcategory = Subcategory, AuditingInformation = (current & 0x3) | AuditFailure, Category = Category }], 1))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private static EventHandle Query(string query, int direction)
    {
        var handle = EvtQuery(IntPtr.Zero, Channel, query, QueryChannelPath | direction);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw error == AccessDenied
                ? new UnauthorizedAccessException("the agent's account may not read the Security log: it must be in Event Log Readers (DEC-143)")
                : new Win32Exception(error);
        }

        return handle;
    }

    private static IEnumerable<string> Read(EventHandle query, int max)
    {
        var events = new IntPtr[Batch];
        var read = 0;
        while (read < max)
        {
            if (!EvtNext(query, Math.Min(Batch, max - read), events, 0, 0, out var returned))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == NoMoreItems)
                {
                    yield break;
                }

                throw new Win32Exception(error);
            }

            for (var i = 0; i < returned; i++)
            {
                string xml;
                using (var item = new EventHandle(events[i]))
                {
                    xml = Render(item);
                }

                read++;
                yield return xml;
            }
        }
    }

    private static string Render(EventHandle item)
    {
        var size = 4096;
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (EvtRender(IntPtr.Zero, item, RenderXml, size, buffer, out var used, out _))
                {
                    return Marshal.PtrToStringUni(buffer, (used / 2) - 1);
                }

                var error = Marshal.GetLastPInvokeError();
                if (error != InsufficientBuffer || used <= size)
                {
                    throw new Win32Exception(error);
                }

                size = used;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static long RecordId(string xml)
    {
        var root = XElement.Parse(xml);
        var value = root.Element(root.Name.Namespace + "System")?.Element(root.Name.Namespace + "EventRecordID")?.Value;
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AuditPolicy
    {
        public Guid Subcategory;
        public uint AuditingInformation;
        public Guid Category;
    }

    private sealed class EventHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public EventHandle()
            : base(ownsHandle: true)
        {
        }

        public EventHandle(IntPtr handle)
            : base(ownsHandle: true) => SetHandle(handle);

        protected override bool ReleaseHandle() => EvtClose(handle);
    }

    [DllImport("wevtapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern EventHandle EvtQuery(IntPtr session, string path, string query, int flags);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtNext(EventHandle resultSet, int count, [Out] IntPtr[] events, int timeout, int flags, out int returned);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtRender(IntPtr context, EventHandle fragment, int flags, int bufferSize, IntPtr buffer, out int used, out int properties);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtClose(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AuditQuerySystemPolicy([In] Guid[] subcategories, uint count, out IntPtr policy);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AuditSetSystemPolicy([In] AuditPolicy[] policy, uint count);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void AuditFree(IntPtr buffer);
}
