extern alias AgentHost;
extern alias CliHost;

using System.Net;
using AgentHost::AutomatRpa.Agent.Admin;
using AgentHost::AutomatRpa.Agent.Connection;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Protocol.Agent.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using AgentAdminCommands = CliHost::AutomatRpa.Cli.AgentAdminCommands;
using SlotCommandServices = CliHost::AutomatRpa.Cli.SlotCommandServices;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The slot password rotation of DEC-97 (ADR-006 rule 1, Q-06.5; ADR-013 item 9; RF-018, RF-020): the
/// CLI against the agent's real administration channel over its Linux development transport. The agent's store
/// and the Windows account are fakes here (the real ones are Windows only and tested in
/// <c>SlotPasswordStoreTests</c>); a fixed caller stands for the peer.</summary>
public sealed class CliSlotPasswordTests : IAsyncDisposable
{
    private const string Slot = "arp-slot-1";

    private readonly string directory = Directory.CreateTempSubdirectory("arp-cli-slot-").FullName;
    private readonly List<string> steps = [];
    private readonly List<AgentAdminAuditRecord> audit = [];
    private readonly FakePasswords passwords;
    private WebApplication? host;

    public CliSlotPasswordTests() => passwords = new FakePasswords(steps, Slot, "arp-slot-2");

    private string Socket => Path.Combine(directory, "agent", "admin.sock");

    public async ValueTask DisposeAsync()
    {
        if (host is not null)
        {
            await host.DisposeAsync();
        }

        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    private static AgentAdminCaller Root(bool allowed = true) => new("root", "0", "peer", 42, 0, allowed, HighIntegrity: true, System: false, Remote: false);

    private async Task<bool> Start(AgentAdminCaller? caller = null, Action<string>? log = null, NetworkAllowlistCache? network = null,
        AgentHost::AutomatRpa.Agent.Attempts.AgentDrain? drain = null)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("the Unix socket transport is the Linux development channel; Windows uses the agent's pipe");
            return false;
        }

        host = await AgentAdminHost.StartUnixSocketAsync(Socket, new AgentAdminOptions("9.8.7-test", passwords) { Log = log, Network = network, Drain = drain }, new ListAudit(audit),
            new FixedCallers(caller ?? Root()), TestContext.Current.CancellationToken);
        return true;
    }

    private SlotCommandServices Services(string password = "Fake-Slot-Password-0123456789-abcdefghij", bool accountRefuses = false) => new(
        () =>
        {
            steps.Add("generate");
            return password.ToCharArray();
        },
        (slot, value) =>
        {
            steps.Add($"set {slot} {(value.SequenceEqual(passwords.Staged(slot)) ? "staged" : "other")}");
            if (accountRefuses)
            {
                throw new System.ComponentModel.Win32Exception(5);
            }
        });

    private (int Code, string Output, string Error) Cli(SlotCommandServices? services, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = AgentAdminCommands.TryRun([.. args, "--agent-socket", Socket], output, error, services) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task RNF_010_a_drain_refuses_new_work_waits_for_the_attempts_in_flight_and_ends_when_asked()
    {
        var drain = new AgentHost::AutomatRpa.Agent.Attempts.AgentDrain();
        var inFlight = 2;
        drain.Count(() => Volatile.Read(ref inFlight));
        var logged = new List<string>();
        if (!await Start(log: logged.Add, drain: drain))
        {
            return;
        }

        CliHost::AutomatRpa.Cli.AgentAdminCommands.DrainPoll = TimeSpan.FromMilliseconds(50);
        Assert.Equal((0, "not draining: 2 attempt(s) in flight\n"), (Cli(null, "agent", "drain", "status").Code, Cli(null, "agent", "drain", "status").Output.ReplaceLineEndings("\n")));
        var waiting = Task.Run(() => Cli(null, "agent", "drain", "start", "--wait-min", "1"), TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        Assert.True(drain.Draining);
        Volatile.Write(ref inFlight, 0);
        var (code, output, _) = await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(0, code);
        Assert.Contains("drained: no attempt left", output, StringComparison.Ordinal);
        Assert.Contains("draining: 0 attempt(s) in flight", Cli(null, "agent", "drain", "status").Output, StringComparison.Ordinal);

        Assert.Equal(0, Cli(null, "agent", "drain", "stop").Code);
        Assert.False(drain.Draining);
        Assert.Contains("drain ended", logged);
        Assert.Contains(audit, a => a.Action == "agent_admin.set_draining" && a.Result == "allowed");
        Assert.Equal(64, Cli(null, "agent", "drain", "start", "--wait-min", "0").Code);
    }

    [Fact]
    public async Task RNF_010_a_drain_that_runs_out_of_time_ends_and_the_agent_takes_work_again()
    {
        var drain = new AgentHost::AutomatRpa.Agent.Attempts.AgentDrain();
        drain.Count(() => 1);
        if (!await Start(drain: drain))
        {
            return;
        }

        CliHost::AutomatRpa.Cli.AgentAdminCommands.DrainPoll = TimeSpan.FromMilliseconds(50);
        CliHost::AutomatRpa.Cli.AgentAdminCommands.DrainMinute = TimeSpan.FromSeconds(1);
        var started = DateTime.UtcNow;
        var (code, _, error) = await Task.Run(() => Cli(null, "agent", "drain", "start", "--wait-min", "1"), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal(1, code);
        CliHost::AutomatRpa.Cli.AgentAdminCommands.DrainMinute = TimeSpan.FromMinutes(1);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(1));
        Assert.Contains("still holds 1 attempt(s)", error, StringComparison.Ordinal);
        Assert.False(drain.Draining);
    }

    [Fact]
    public async Task RNF_010_an_agent_with_no_attempts_has_nothing_to_drain()
    {
        if (!await Start())
        {
            return;
        }

        Assert.Equal(1, Cli(null, "agent", "drain", "start").Code);
        Assert.Contains("not draining: 0", Cli(null, "agent", "drain", "status").Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DEC_97_a_rotation_stages_then_sets_the_account_then_commits_and_never_shows_the_password()
    {
        if (!await Start())
        {
            return;
        }

        passwords.Seed(Slot);
        var (code, output, error) = Cli(Services(), "slot", "rotate-password", Slot);

        Assert.Equal((0, string.Empty), (code, error));
        Assert.Contains($"slot '{Slot}': password rotated", output, StringComparison.Ordinal);
        // In order across the CLI and the agent: the account gets exactly the password the agent staged.
        Assert.Equal(["generate", "stage arp-slot-1", $"set {Slot} staged", "commit arp-slot-1"], steps);
        Assert.False(passwords.State(Slot).RotationPending);
        Assert.DoesNotContain("Fake-Slot-Password", output + error, StringComparison.Ordinal);
        // Every call audited with the caller and the slot, never the password (CA-020.5).
        Assert.Equal(["agent_admin.stage_slot_password allowed", "agent_admin.commit_slot_password allowed"],
            audit.Select(a => $"{a.Action} {a.Result}"));
        Assert.All(audit, a => Assert.Equal((Slot, "root"), (a.Slot, a.Caller!.User)));
        Assert.DoesNotContain(audit, a => a.ToString().Contains("Fake-Slot-Password", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DEC_97_an_account_that_refuses_the_password_leaves_the_rotation_pending_and_the_previous_password_in_use()
    {
        if (!await Start())
        {
            return;
        }

        passwords.Seed(Slot);
        var (code, _, error) = Cli(Services(accountRefuses: true), "slot", "rotate-password", Slot);

        Assert.Equal(1, code);
        Assert.Contains("keeps the previous one", error, StringComparison.Ordinal);
        Assert.True(passwords.State(Slot).RotationPending);
        Assert.DoesNotContain("commit arp-slot-1", steps);
    }

    [Fact]
    public async Task DEC_97_a_commit_whose_test_logon_fails_is_refused()
    {
        if (!await Start())
        {
            return;
        }

        passwords.Seed(Slot);
        passwords.LogonWorks = false;
        var (code, _, error) = Cli(Services(), "slot", "rotate-password", Slot);

        Assert.Equal(1, code);
        Assert.Contains("does not take the staged password", error, StringComparison.Ordinal);
        Assert.True(passwords.State(Slot).RotationPending);
        Assert.Equal("agent_admin.commit_slot_password failed FailedPrecondition", $"{audit[^1].Action} {audit[^1].Result} {audit[^1].Code}");
    }

    [Fact]
    public async Task DEC_97_an_unknown_slot_or_a_short_password_changes_nothing_and_never_touches_the_account()
    {
        if (!await Start())
        {
            return;
        }

        var (unknown, _, unknownError) = Cli(Services(), "slot", "rotate-password", "arp-not-a-slot");
        var (shortCode, _, shortError) = Cli(Services("Fake-short-1"), "slot", "rotate-password", Slot);

        Assert.Equal((1, 1), (unknown, shortCode));
        Assert.Contains("no slot with that name", unknownError, StringComparison.Ordinal);
        Assert.Contains("at least 20 characters", shortError, StringComparison.Ordinal);
        Assert.DoesNotContain(steps, s => !s.Equals("generate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CA_018_1_a_caller_the_agent_refuses_stages_nothing_and_is_audited()
    {
        if (!await Start(Root(allowed: false)))
        {
            return;
        }

        var (code, _, error) = Cli(Services(), "slot", "rotate-password", Slot);

        Assert.Equal(77, code);
        Assert.Contains("run the terminal as administrator", error, StringComparison.Ordinal);
        Assert.DoesNotContain(steps, s => !s.Equals("generate", StringComparison.Ordinal));
        Assert.Equal("agent_admin.stage_slot_password denied arp-slot-1", $"{audit.Single().Action} {audit.Single().Result} {audit.Single().Slot}");
    }

    [Fact]
    public async Task ADR_013_slot_status_lists_the_agents_slots_and_the_caller()
    {
        if (!await Start())
        {
            return;
        }

        passwords.Seed(Slot);
        var (code, output, _) = Cli(null, "slot", "status");

        Assert.Equal(0, code);
        Assert.Contains("agent version: 9.8.7-test", output, StringComparison.Ordinal);
        Assert.Contains("slot arp-slot-1: ok", output, StringComparison.Ordinal);
        Assert.Contains("slot arp-slot-2: no password stored", output, StringComparison.Ordinal);
        Assert.Contains("caller: root (0), logon peer, process 42", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RNF_006_an_unexpected_failure_of_the_agents_channel_is_written_to_the_agents_log_and_audited_as_failed()
    {
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        if (!await Start(log: lines.Enqueue))
        {
            return;
        }

        passwords.Breaks = true;
        var (code, _, _) = Cli(null, "slot", "status");

        Assert.NotEqual(0, code);
        var line = Assert.Single(lines);
        Assert.StartsWith("agent_admin.get_agent_status failed on an unexpected error: System.InvalidOperationException: fake store failure", line, StringComparison.Ordinal);
        Assert.Contains(audit, r => r.Action == "agent_admin.get_agent_status" && r.Result == "failed");
    }

    [Fact]
    public void DEC_97_rotating_off_windows_without_the_account_services_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("on Windows the account services exist");
            return;
        }

        var (code, _, error) = Cli(null, "slot", "rotate-password", Slot);

        Assert.Equal(69, code);
        Assert.Contains("Windows server only", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_018_1_the_peer_of_the_socket_is_the_caller_and_only_root_is_allowed()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("SO_PEERCRED is Linux only");
            return;
        }

        // The real caller source: this test process is the peer.
        host = await AgentAdminHost.StartUnixSocketAsync(Socket, new AgentAdminOptions("9.8.7-test", passwords), new ListAudit(audit),
            cancellation: TestContext.Current.CancellationToken);
        var (code, output, _) = Cli(null, "slot", "status");

        var root = Environment.UserName == "root";
        Assert.Equal(root ? 0 : 77, code);
        var caller = audit.Single().Caller!;
        Assert.Equal(((uint)Environment.ProcessId, root, "peer"), (caller.ProcessId, caller.AdministratorsEnabled, caller.Logon));
        if (root)
        {
            Assert.Contains("caller: 0 (0), logon peer", output, StringComparison.Ordinal);
        }
    }

    private static NetworkAllowlistCache Received(params (string Host, uint Port)[] destinations)
    {
        var list = new NetworkAllowlist { Digest = NetworkAllowlistDigest.Of(destinations.Select(d => (d.Host, (int)d.Port))) };
        list.Destinations.AddRange(destinations.Select(d => new Protocol.Agent.V1.AllowedDestination { Host = d.Host, Port = d.Port }));
        var cache = new NetworkAllowlistCache(TimeProvider.System);
        cache.Update(list);
        return cache;
    }

    private sealed record Applied(IReadOnlyList<string> Slots, IReadOnlyCollection<SlotDestination> Destinations, string Digest);

    private SlotCommandServices Firewall(List<Applied> applied, Func<string, IReadOnlyList<IPAddress>>? resolve = null) => Services() with
    {
        Resolve = resolve ?? (host => host == "erp.fake.example" ? [IPAddress.Parse("192.0.2.10"), IPAddress.Parse("192.0.2.11")] : []),
        ApplyFirewall = (slots, destinations, digest) => applied.Add(new Applied(slots, destinations, digest)),
    };

    [Fact]
    public async Task DEC_141_apply_resolves_the_names_of_the_list_the_agent_received_and_applies_them_with_its_digest()
    {
        var network = Received(("erp.fake.example", 443), ("erp.fake.example", 8443), ("10.0.0.5", 1433));
        if (!await Start(network: network))
        {
            return;
        }

        var shown = Cli(null, "slot", "firewall", "show");
        Assert.Equal(0, shown.Code);
        Assert.Contains($"allowed list {network.Latest!.Value.List.Digest}", shown.Output, StringComparison.Ordinal);
        Assert.Contains("  erp.fake.example:8443", shown.Output, StringComparison.Ordinal);
        // Whether Windows records the blocked connections for their audit (CA-029.1, DEC-143).
        Assert.DoesNotContain("blocked connections", shown.Output, StringComparison.Ordinal);
        Assert.Contains("audited by the core", Cli(Services() with { BlockedConnectionsAudited = () => true }, "slot", "firewall", "show").Output, StringComparison.Ordinal);
        Assert.Contains("run 'automatrpa slot firewall apply' to turn their audit on",
            Cli(Services() with { BlockedConnectionsAudited = () => false }, "slot", "firewall", "show").Output, StringComparison.Ordinal);

        var applied = new List<Applied>();
        var (code, output, error) = Cli(Firewall(applied), "slot", "firewall", "apply");

        Assert.Equal((0, string.Empty), (code, error));
        var rule = Assert.Single(applied);
        Assert.Equal(["arp-slot-1", "arp-slot-2"], rule.Slots);
        Assert.Equal(network.Latest!.Value.List.Digest, rule.Digest);
        Assert.Equal(["10.0.0.5:1433", "192.0.2.10:443,8443", "192.0.2.11:443,8443"],
            rule.Destinations.Select(d => $"{d.Address}:{string.Join(',', d.Ports.Order())}").Order(StringComparer.Ordinal));
        Assert.Contains("3 destination(s), 3 address(es)", output, StringComparison.Ordinal);
        Assert.Contains("apply again when their addresses change", output, StringComparison.Ordinal);
        // Every call audited on the agent's channel (CA-020.5).
        Assert.Equal(Enumerable.Repeat("agent_admin.get_network_allowlist allowed", 4), audit.Select(a => $"{a.Action} {a.Result}"));
    }

    [Fact]
    public async Task DEC_141_a_name_that_does_not_resolve_or_a_list_not_yet_received_changes_nothing()
    {
        if (!await Start(network: Received(("missing.fake.example", 443))))
        {
            return;
        }

        var applied = new List<Applied>();
        var (code, _, error) = Cli(Firewall(applied), "slot", "firewall", "apply");
        Assert.Equal(1, code);
        Assert.Contains("'missing.fake.example' does not resolve; the slot rule was not changed", error, StringComparison.Ordinal);

        (code, _, error) = Cli(Firewall(applied, _ => throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound)), "slot", "firewall", "apply");
        Assert.Equal(1, code);
        Assert.Contains("does not resolve (HostNotFound)", error, StringComparison.Ordinal);
        Assert.Empty(applied);

        // Off Windows there is no firewall to change.
        (code, _, error) = Cli(null, "slot", "firewall", "apply");
        Assert.Equal(69, code);
        Assert.Contains("Windows Firewall", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DEC_141_before_the_first_list_from_the_core_the_agent_has_nothing_to_show_or_apply()
    {
        if (!await Start(network: new NetworkAllowlistCache(TimeProvider.System)))
        {
            return;
        }

        var applied = new List<Applied>();
        var (code, _, error) = Cli(Firewall(applied), "slot", "firewall", "apply");
        Assert.NotEqual(0, code);
        Assert.Contains("has not received the environment's allowed list", error, StringComparison.Ordinal);
        Assert.NotEqual(0, Cli(null, "slot", "firewall", "show").Code);
        Assert.Empty(applied);
    }

    [Fact]
    public void ADR_013_the_audit_log_line_names_the_caller_and_the_slot()
    {
        using var log = new StringWriter();
        new LogAgentAdminAudit(log, TimeProvider.System).Record(new AgentAdminAuditRecord(Root(), "agent_admin.stage_slot_password", "allowed", null, Slot));

        Assert.Contains("audit agent_admin.stage_slot_password allowed slot arp-slot-1 by root (0), logon peer, process 42", log.ToString(), StringComparison.Ordinal);
        Assert.Equal("agent_admin.commit_slot_password", AgentAdminAuthorization.Action("/automatrpa.admin.v1.AgentAdmin/CommitSlotPassword"));
    }

    private sealed class FixedCallers(AgentAdminCaller caller) : IAgentAdminCallerSource
    {
        public AgentAdminCaller? Read(HttpContext context) => caller;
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

    /// <summary>The agent's store as a dictionary: current and previous per slot; the logon works or not.</summary>
    private sealed class FakePasswords(List<string> calls, params string[] slots) : ISlotPasswords
    {
        private readonly Dictionary<string, (string Current, string? Previous)> store = new(StringComparer.OrdinalIgnoreCase);

        public bool LogonWorks { get; set; } = true;

        public bool Breaks { get; set; }

        public IReadOnlyCollection<string> Slots => slots;

        public void Seed(string slot) => store[slot] = ("Fake-old-password-0123456789", null);

        public string Staged(string slot) => store[slot].Current;

        public (bool HasPassword, bool RotationPending) State(string slot) =>
            Breaks ? throw new InvalidOperationException("fake store failure")
            : store.TryGetValue(slot, out var entry) ? (true, entry.Previous is not null) : (false, false);

        public void Stage(string slot, ReadOnlySpan<char> password)
        {
            calls.Add("stage " + slot);
            var previous = store.TryGetValue(slot, out var entry) ? entry.Previous ?? entry.Current : null;
            store[slot] = (new string(password), previous);
        }

        public bool Commit(string slot)
        {
            calls.Add("commit " + slot);
            if (!LogonWorks)
            {
                return false;
            }

            store[slot] = (store[slot].Current, null);
            return true;
        }
    }
}
