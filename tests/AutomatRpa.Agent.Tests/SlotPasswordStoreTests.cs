using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Platform.Windows;

namespace AutomatRpa.Agent.Tests;

/// <summary>The slot password store (ADR-006, rule 1; RNF-003): DPAPI in the agent's own scope, a file listed for
/// the agent, SYSTEM and the administrators only, no password in clear text, each blob bound to its slot, and the
/// previous password kept through a rotation. Windows Server only; the logon cases create temporary slot accounts,
/// as an administrator.</summary>
public sealed class SlotPasswordStoreTests(SlotAccountsFixture slots) : IClassFixture<SlotAccountsFixture>, IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("arp-slot-store-").FullName;

    private string StorePath => Path.Combine(folder, "slots.json");

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private static bool NotWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("DPAPI and slot accounts are Windows only");
            return true;
        }

        return false;
    }

    [Fact]
    public void ADR_006_a_stored_password_comes_back_and_is_never_in_clear_text_in_the_file()
    {
        if (NotWindows() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new SlotPasswordStore(StorePath);
        var password = SlotProvisioning.NewPassword();
        try
        {
            store.Save("arp-slot-1", password);

            var back = store.Current("arp-slot-1");
            Assert.Equal(password, back);
            Assert.Null(store.Previous("arp-slot-1"));
            Assert.Null(store.Current("arp-slot-2"));
            Assert.Equal("arp-slot-1", Assert.Single(store.Names));

            var raw = File.ReadAllBytes(StorePath);
            Assert.False(Contains(raw, Encoding.Unicode.GetBytes(password)));
            Assert.False(Contains(raw, Encoding.UTF8.GetBytes(password)));
        }
        finally
        {
            Array.Clear(password);
        }
    }

    [Fact]
    public void ADR_006_the_store_file_is_listed_for_the_agent_system_and_the_administrators_only()
    {
        if (NotWindows() || !OperatingSystem.IsWindows())
        {
            return;
        }

        new SlotPasswordStore(StorePath).Save("arp-slot-1", "fake-password-1".AsSpan());

        var security = new FileInfo(StorePath).GetAccessControl(AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected);
        using var self = WindowsIdentity.GetCurrent();
        var expected = new HashSet<string>([self.User!.Value, "S-1-5-18", "S-1-5-32-544"]);
        var rules = new HashSet<string>();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights & FileSystemRights.FullControl);
            rules.Add(((SecurityIdentifier)rule.IdentityReference).Value);
        }

        Assert.Equal(expected, rules);
        // No temporary file is left next to it.
        Assert.Equal(new[] { StorePath }, Directory.GetFiles(folder));
    }

    [Fact]
    public void ADR_006_a_new_password_keeps_the_last_committed_one_until_commit_and_remove_forgets_the_slot()
    {
        if (NotWindows() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new SlotPasswordStore(StorePath);
        store.Save("arp-slot-1", "fake-password-1".AsSpan());
        store.Commit("arp-slot-1");
        store.Save("arp-slot-1", "fake-password-2".AsSpan());

        Assert.Equal("fake-password-2", new string(store.Current("arp-slot-1")));
        Assert.Equal("fake-password-1", new string(store.Previous("arp-slot-1")));

        // A second rotation before the commit keeps the last committed password as the previous one.
        store.Save("arp-slot-1", "fake-password-3".AsSpan());
        Assert.Equal("fake-password-3", new string(store.Current("arp-slot-1")));
        Assert.Equal("fake-password-1", new string(store.Previous("arp-slot-1")));

        store.Commit("arp-slot-1");
        Assert.Null(store.Previous("arp-slot-1"));
        Assert.Equal("fake-password-3", new string(new SlotPasswordStore(StorePath).Current("arp-slot-1")));

        store.Remove("arp-slot-1");
        store.Remove("arp-slot-1");
        Assert.Empty(store.Names);
    }

    [Fact]
    public void ADR_006_a_blob_moved_to_another_slot_does_not_open()
    {
        if (NotWindows() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new SlotPasswordStore(StorePath);
        store.Save("arp-slot-1", "fake-password-1".AsSpan());
        store.Save("arp-slot-2", "fake-password-2".AsSpan());

        // Someone with write access swaps the blobs: neither opens under the other slot's name.
        var root = JsonNode.Parse(File.ReadAllText(StorePath))!;
        var first = (string)root["slots"]!["arp-slot-1"]!["current"]!;
        root["slots"]!["arp-slot-1"]!["current"] = (string)root["slots"]!["arp-slot-2"]!["current"]!;
        root["slots"]!["arp-slot-2"]!["current"] = first;
        File.WriteAllText(StorePath, root.ToJsonString());

        Assert.ThrowsAny<CryptographicException>(() => OperatingSystem.IsWindows() ? store.Current("arp-slot-1") : null);
        Assert.ThrowsAny<CryptographicException>(() => OperatingSystem.IsWindows() ? store.Current("arp-slot-2") : null);
    }

    [Fact]
    public void ADR_006_an_unknown_file_is_refused_rather_than_overwritten()
    {
        if (NotWindows() || !OperatingSystem.IsWindows())
        {
            return;
        }

        File.WriteAllText(StorePath, "{\"version\": 2, \"slots\": {}}");
        var store = new SlotPasswordStore(StorePath);

        Assert.Throws<InvalidDataException>(() => OperatingSystem.IsWindows() ? store.Names : null);
        Assert.Throws<InvalidDataException>(() =>
        {
            if (OperatingSystem.IsWindows())
            {
                store.Save("arp-slot-1", "fake-password-1".AsSpan());
            }
        });
        Assert.Equal("{\"version\": 2, \"slots\": {}}", File.ReadAllText(StorePath));
    }

    [Fact]
    public void ADR_006_the_slot_logs_on_with_the_previous_password_when_a_rotation_stopped_halfway()
    {
        if (NotWindows() || !OperatingSystem.IsWindows())
        {
            return;
        }

        if (slots.Reason is { } reason)
        {
            Assert.Skip(reason);
            return;
        }

        var name = slots.NewName();
        var store = new SlotPasswordStore(StorePath);
        var first = SlotProvisioning.NewPassword();
        var second = SlotProvisioning.NewPassword();
        try
        {
            var sid = SlotProvisioning.Provision(name, first);
            store.Save(name, first);
            store.Commit(name);
            using (var slot = store.LogOn(name))
            {
                Assert.Equal(sid, slot.Sid);
            }

            // The store took the new password, the account not yet: the previous one still logs on.
            store.Save(name, second);
            using (var slot = store.LogOn(name))
            {
                Assert.Equal(sid, slot.Sid);
            }

            // The account takes it and the rotation commits: only the new one is left, and it logs on.
            SlotProvisioning.Provision(name, second);
            store.Commit(name);
            using (var slot = store.LogOn(name))
            {
                Assert.Equal(sid, slot.Sid);
            }

            // A password that matches neither is refused, not retried with something else.
            store.Save(name, "Fake-wrong-password-1!".AsSpan());
            store.Commit(name);
            Assert.Throws<Win32Exception>(() => OperatingSystem.IsWindows() ? store.LogOn(name) : null);
            Assert.Throws<KeyNotFoundException>(() => OperatingSystem.IsWindows() ? store.LogOn("arpt-not-stored") : null);
        }
        finally
        {
            Array.Clear(first);
            Array.Clear(second);
        }
    }

    private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;
}
