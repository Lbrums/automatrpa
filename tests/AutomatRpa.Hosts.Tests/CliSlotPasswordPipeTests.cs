extern alias AgentHost;
extern alias CliHost;

using System.ComponentModel;
using AgentHost::AutomatRpa.Agent.Admin;
using AutomatRpa.Platform.Windows;
using Microsoft.AspNetCore.Builder;
using AgentAdminCommands = CliHost::AutomatRpa.Cli.AgentAdminCommands;
using SlotCommandServices = CliHost::AutomatRpa.Cli.SlotCommandServices;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The slot password rotation of DEC-97 end to end on Windows (ADR-006 rule 1, ADR-013 item 9): the
/// agent's named pipe with the caller from the client's token, the agent's DPAPI store, a real temporary slot
/// account, and the CLI over the pipe, which sends nothing when the pipe's server is not the agent service. The
/// test process serves the pipe, so it stands for the agent service's process. Windows Server, as an elevated
/// administrator (the CI runners are).</summary>
public sealed class CliSlotPasswordPipeTests : IAsyncDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("arp-slot-pipe-").FullName;
    private readonly string pipe = "automatrpa-agent-admin-test-" + Guid.NewGuid().ToString("N")[..12];
    private readonly string slot = "arpt" + Guid.NewGuid().ToString("N")[..12];
    private readonly List<AgentAdminAuditRecord> audit = [];
    private WebApplication? host;
    private bool provisioned;

    public async ValueTask DisposeAsync()
    {
        if (host is not null)
        {
            await host.DisposeAsync();
        }

        if (provisioned && OperatingSystem.IsWindows())
        {
            SlotProvisioning.Remove(slot);
        }

        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    private SlotPasswordStore? Store { get; set; }

    private async Task<bool> Start()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the agent's named pipe and the slot accounts are Windows only; the Unix socket has its own tests");
            return false;
        }

        var first = SlotProvisioning.NewPassword();
        try
        {
            SlotProvisioning.Provision(slot, first);
            provisioned = true;
            Store = new SlotPasswordStore(Path.Combine(directory, "slots.json"));
            Store.Save(slot, first);
            Store.Commit(slot);
        }
        finally
        {
            Array.Clear(first);
        }

        host = await AgentAdminHost.StartNamedPipeAsync(new AgentAdminOptions("9.8.7-pipe", new StoredSlotPasswords(Store, [slot])), new ListAudit(audit),
            pipe, TestContext.Current.CancellationToken);
        return true;
    }

    private (int Code, string Out, string Err) Cli(Func<uint?> agentProcess, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var services = new SlotCommandServices(NewPassword, SetPassword, agentProcess);
        var code = AgentAdminCommands.TryRun([.. args, "--agent-pipe", pipe], output, error, services) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    private static void SetPassword(string slot, ReadOnlySpan<char> password)
    {
        if (OperatingSystem.IsWindows())
        {
            SlotProvisioning.SetPassword(slot, password);
        }
    }

    private static char[] NewPassword() => OperatingSystem.IsWindows() ? SlotProvisioning.NewPassword() : throw new PlatformNotSupportedException();

    private static uint? ThisProcess() => (uint)Environment.ProcessId;

    [Fact]
    public async Task DEC_97_over_the_pipe_the_rotation_reaches_the_account_and_the_slot_logs_on_with_the_new_password_only()
    {
        if (!await Start() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var old = Store!.Current(slot)!;
        try
        {
            var (code, output, error) = Cli(ThisProcess, "slot", "rotate-password", slot);

            Assert.True(code == 0, error);
            Assert.Contains("password rotated", output, StringComparison.Ordinal);
            Assert.Null(Store.Previous(slot));
            using (var account = Store.LogOn(slot))
            {
                Assert.Equal(slot, account.Name);
            }

            // The account no longer takes the old password.
            Assert.Throws<Win32Exception>(() => OperatingSystem.IsWindows() ? SlotAccount.LogOn(slot, old) : null);
            Assert.Equal(["agent_admin.stage_slot_password allowed", "agent_admin.commit_slot_password allowed"], audit.Select(a => $"{a.Action} {a.Result}"));
            Assert.All(audit, a => Assert.True(a.Caller!.AdministratorsEnabled || a.Caller.System));
        }
        finally
        {
            Array.Clear(old);
        }

        var (status, statusOutput, _) = Cli(ThisProcess, "slot", "status");
        Assert.Equal(0, status);
        Assert.Contains($"slot {slot}: ok", statusOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADR_013_the_cli_sends_nothing_to_an_agent_pipe_whose_server_is_not_the_agent_service()
    {
        if (!await Start() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var (code, _, error) = Cli(() => (uint)Environment.ProcessId + 100_000, "slot", "rotate-password", slot);

        Assert.Equal(69, code);
        Assert.Contains("nothing was sent", error, StringComparison.Ordinal);
        Assert.Empty(audit);
        Assert.Null(Store!.Previous(slot));
    }

    [Fact]
    public void ADR_013_the_cli_says_the_agent_is_not_running()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows only");
            return;
        }

        var (code, _, error) = Cli(ThisProcess, "slot", "status");

        Assert.Equal(69, code);
        Assert.Contains("is not served on this server", error, StringComparison.Ordinal);
    }

    private sealed class ListAudit(List<AgentAdminAuditRecord> records) : IAgentAdminAudit
    {
        public void Record(AgentAdminAuditRecord record)
        {
            lock (records)
            {
                records.Add(record);
            }
        }
    }
}
