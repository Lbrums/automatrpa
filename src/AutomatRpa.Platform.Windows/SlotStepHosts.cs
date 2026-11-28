using AutomatRpa.Abstractions.Isolation;

namespace AutomatRpa.Platform.Windows;

/// <summary>The host of attempts under the agent's slot accounts, as the agent's service composes it (ADR-006):
/// the slots log on with the passwords of the agent's store (rule 1), get read access to the step type files,
/// and no attempt starts while their egress rule is missing or wrong (DEC-96, DEC-98; fail closed, T-03).</summary>
public static class SlotStepHosts
{
    /// <summary>Creates the host and its readiness check.</summary>
    /// <param name="passwordStore">The file of the agent's slot password store.</param>
    /// <param name="slotAccounts">The slot accounts, by name.</param>
    /// <param name="readableFolder">A folder the slots must read: the step type files.</param>
    /// <returns>The host, and the check that says why no attempt may start now, given the digest of the allowed list
    /// the dispatch carries (DEC-141), or null when they may.</returns>
    /// <exception cref="InvalidOperationException">The agent's account lacks the rights to run attempts under
    /// slot accounts.</exception>
    public static (IStepHost Host, Func<string, string?> Readiness) Create(string passwordStore, IReadOnlyList<string> slotAccounts, string readableFolder)
    {
        ArgumentNullException.ThrowIfNull(slotAccounts);
        var store = new SlotPasswordStore(passwordStore);
        var accounts = slotAccounts.Select(store.LogOn).ToList();
        var sids = accounts.Select(a => a.Sid).ToList();
        SlotReadAccess.Grant(readableFolder, sids);
        // ADR-006 rule 3 (F-10): the attempts inherit this process's window station and desktop.
        SlotWindowStation.Grant(sids);
        return (new JobObjectStepHost(accounts), digest => SlotFirewall.VerifyList(sids, digest));
    }
}
