using System.ComponentModel;
using AutomatRpa.Platform.Windows;

namespace AutomatRpa.Agent.Admin;

/// <summary>The slot passwords the agent's channel works on (ADR-006, rule 1; DEC-97).</summary>
public interface ISlotPasswords
{
    /// <summary>The agent's slots, by account name.</summary>
    IReadOnlyCollection<string> Slots { get; }

    /// <summary>Whether the store holds a password for <paramref name="slot"/>, and whether a staged one waits for
    /// its commit.</summary>
    (bool HasPassword, bool RotationPending) State(string slot);

    /// <summary>Stores <paramref name="password"/> as the slot's current password, keeping the previous one.</summary>
    void Stage(string slot, ReadOnlySpan<char> password);

    /// <summary>Logs the slot on with its current password only; when that works, forgets the previous one.
    /// False when the account does not take the current password.</summary>
    bool Commit(string slot);
}

/// <summary>The slot passwords in the agent's DPAPI store (<see cref="SlotPasswordStore"/>). Windows only.</summary>
/// <param name="store">The store.</param>
/// <param name="slots">The agent's slots, by account name.</param>
public sealed class StoredSlotPasswords(SlotPasswordStore store, IReadOnlyCollection<string> slots) : ISlotPasswords
{
    private const int LogonFailure = 1326;

    /// <inheritdoc />
    public IReadOnlyCollection<string> Slots => slots;

    /// <inheritdoc />
    public (bool HasPassword, bool RotationPending) State(string slot)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        var current = store.Current(slot);
        var previous = store.Previous(slot);
        try
        {
            return (current is not null, previous is not null);
        }
        finally
        {
            Clear(current);
            Clear(previous);
        }
    }

    /// <inheritdoc />
    public void Stage(string slot, ReadOnlySpan<char> password)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        store.Save(slot, password);
    }

    /// <inheritdoc />
    public bool Commit(string slot)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        var current = store.Current(slot) ?? throw new KeyNotFoundException($"the slot {slot} has no password in the store");
        try
        {
            SlotAccount.LogOn(slot, current).Dispose();
        }
        catch (Win32Exception e) when (e.NativeErrorCode == LogonFailure)
        {
            return false;
        }
        finally
        {
            Array.Clear(current);
        }

        store.Commit(slot);
        if (Clear(store.Previous(slot)))
        {
            throw new InvalidOperationException($"the store of {slot} still holds the previous password after the commit");
        }

        return true;
    }

    /// <summary>Zeroes <paramref name="password"/>; true when there was one.</summary>
    private static bool Clear(char[]? password)
    {
        if (password is null)
        {
            return false;
        }

        Array.Clear(password);
        return true;
    }
}
