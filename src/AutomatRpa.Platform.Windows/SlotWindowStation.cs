using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AutomatRpa.Platform.Windows;

/// <summary>ADR-006 rule 3 (F-10 of PoC-04): the agent lets its slot accounts use its window station and desktop,
/// which every attempt inherits, because a process that loads user32 (a browser does) cannot start without them.
/// Under the agent's service the station is the service's non-interactive one, shared by the slots (an accepted
/// consequence of ADR-006, Q-06.2). The rights are those PoC-04 measured: all of the window station's and all of
/// the desktop's, for the slot SIDs only.</summary>
public static class SlotWindowStation
{
    /// <summary>WINSTA_ALL_ACCESS.</summary>
    public const int WindowStationRights = 0x37F;

    /// <summary>All the specific rights of a desktop (DESKTOP_READOBJECTS to DESKTOP_SWITCHDESKTOP).</summary>
    public const int DesktopRights = 0x1FF;

    private const int DaclSecurityInformation = 4;

    /// <summary>Adds an allow entry for each of <paramref name="slots"/> that does not have one yet to the agent's
    /// window station and to the desktop of the calling thread.</summary>
    /// <exception cref="Win32Exception">Windows refused to read or change their security.</exception>
    public static void Grant(IReadOnlyCollection<SecurityIdentifier> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);
        Grant(GetProcessWindowStation(), WindowStationRights, slots);
        Grant(GetThreadDesktop(GetCurrentThreadId()), DesktopRights, slots);
    }

    /// <summary>The SIDs with an allow entry of <paramref name="rights"/> on the agent's window station (when
    /// <paramref name="desktop"/> is false) or desktop.</summary>
    public static IReadOnlyList<SecurityIdentifier> Allowed(bool desktop, int rights)
    {
        var handle = desktop ? GetThreadDesktop(GetCurrentThreadId()) : GetProcessWindowStation();
        return [.. Read(handle).DiscretionaryAcl!.OfType<CommonAce>()
            .Where(a => a.AceQualifier == AceQualifier.AccessAllowed && (a.AccessMask & rights) == rights)
            .Select(a => a.SecurityIdentifier)];
    }

    private static void Grant(IntPtr handle, int rights, IReadOnlyCollection<SecurityIdentifier> slots)
    {
        if (handle == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var descriptor = Read(handle);
        var acl = descriptor.DiscretionaryAcl ?? new RawAcl(GenericAcl.AclRevision, slots.Count);
        var changed = false;
        foreach (var slot in slots)
        {
            var present = acl.OfType<CommonAce>().Any(a => a.AceQualifier == AceQualifier.AccessAllowed && a.SecurityIdentifier == slot
                && (a.AccessMask & rights) == rights);
            if (!present)
            {
                acl.InsertAce(acl.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, rights, slot, false, null));
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        descriptor.DiscretionaryAcl = acl;
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var information = DaclSecurityInformation;
        if (!SetUserObjectSecurity(handle, ref information, bytes))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private static RawSecurityDescriptor Read(IntPtr handle)
    {
        var information = DaclSecurityInformation;
        _ = GetUserObjectSecurity(handle, ref information, null, 0, out var needed);
        var buffer = new byte[needed];
        if (!GetUserObjectSecurity(handle, ref information, buffer, needed, out _))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        return new RawSecurityDescriptor(buffer, 0);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetThreadDesktop(int threadId);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectSecurity(IntPtr handle, ref int information, [Out] byte[]? descriptor, int length, out int needed);

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetUserObjectSecurity(IntPtr handle, ref int information, byte[] descriptor);
}
