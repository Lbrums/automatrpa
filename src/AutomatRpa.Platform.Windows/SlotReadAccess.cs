using System.Security.AccessControl;
using System.Security.Principal;

namespace AutomatRpa.Platform.Windows;

/// <summary>Read access of the slot accounts to a folder the agent owns: the step type files, which a step
/// process reads and runs and must never change (ADR-006; CA-024.4). The rule gives read and execute only, and
/// the Low integrity label of the slot's token already refuses every write to a folder without a Low label.</summary>
public static class SlotReadAccess
{
    /// <summary>Gives <paramref name="slots"/> read and execute on <paramref name="directory"/> and everything
    /// created in it later. The folder must exist.</summary>
    public static void Grant(string directory, IEnumerable<SecurityIdentifier> slots)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(slots);
        var info = new DirectoryInfo(directory);
        var security = info.GetAccessControl(AccessControlSections.Access);
        foreach (var slot in slots)
        {
            security.AddAccessRule(new FileSystemAccessRule(slot, FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        info.SetAccessControl(security);
    }
}
