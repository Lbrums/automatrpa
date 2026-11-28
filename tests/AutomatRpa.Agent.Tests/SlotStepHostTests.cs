using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Abstractions.Isolation;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Platform.Windows;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Tests;

/// <summary>Temporary slot accounts for <see cref="SlotStepHostTests"/>: created on the test server with a random
/// password that only lives in memory, and removed with their rights when the tests end. Windows Server only, as
/// an administrator (the CI runners are).</summary>
public sealed class SlotAccountsFixture : IDisposable
{
    private readonly List<string> created = [];

    public SlotAccountsFixture()
    {
        if (!OperatingSystem.IsWindows())
        {
            Reason = "slot accounts are Windows only";
            return;
        }

        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                Reason = "creating slot accounts needs an administrator";
                return;
            }
        }

        Root = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "arp-slot-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Root);
        // The layout of ADR-006 rule 7, reduced: the slots read the steps and traverse to the attempts, nothing more.
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        Protect(Root, (users, FileSystemRights.ReadAndExecute));
        Steps = Directory.CreateDirectory(Path.Combine(Root, "steps")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Steps", "minimal_step.py"), Path.Combine(Steps, "minimal_step.py"));
        Attempts = Directory.CreateDirectory(Path.Combine(Root, "attempts")).FullName;
        // A folder the slots may modify by its list, but which keeps the default Medium label: a Low token must
        // still be refused there (rule 2).
        Medium = Directory.CreateDirectory(Path.Combine(Root, "medium")).FullName;
        Protect(Medium, (users, FileSystemRights.Modify));
        Slots = [LogOn(NewName()), LogOn(NewName())];
        RightsHeld = SlotProcessRights.Enable();
    }

    /// <summary>Whether this process may start processes with a slot's token (F-2). An administrator does not hold
    /// the right to replace a process token by default; the CI runs these tests again as SYSTEM, which does, with
    /// <c>ARP_SLOT_TESTS=required</c>.</summary>
    public bool RightsHeld { get; }

    /// <summary>Why the tests cannot run here, or null.</summary>
    public string? Reason { get; }

    public string Root { get; } = string.Empty;

    public string Steps { get; } = string.Empty;

    public string Attempts { get; } = string.Empty;

    public string Medium { get; } = string.Empty;

    public IReadOnlyList<SlotAccount> Slots { get; } = [];

    /// <summary>A name not in use, short enough for a local account (20 characters).</summary>
    public string NewName()
    {
        var name = "arpt" + Guid.NewGuid().ToString("N")[..12];
        created.Add(name);
        return name;
    }

    /// <summary>Creates <paramref name="name"/> with a fresh password and logs it on; the password is zeroed.</summary>
    public static SlotAccount LogOn(string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        var password = SlotProvisioning.NewPassword();
        try
        {
            SlotProvisioning.Provision(name, password);
            return SlotAccount.LogOn(name, password);
        }
        finally
        {
            Array.Clear(password);
        }
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows() || Reason is not null)
        {
            return;
        }

        foreach (var slot in Slots)
        {
            slot.Dispose();
        }

        foreach (var name in created)
        {
            SlotProvisioning.Remove(name);
        }

        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A killed process may still hold a file for a moment.
        }
    }

    /// <summary>Gives <paramref name="path"/> a protected list: SYSTEM, the administrators and this account, and
    /// <paramref name="extra"/> when given.</summary>
    internal static void Protect(string path, (SecurityIdentifier Sid, FileSystemRights Rights)? extra = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var agent = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var (sid, rights) in new[]
                 {
                     (new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl),
                     (new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl),
                     (agent.User!, FileSystemRights.FullControl),
                     extra ?? (agent.User!, FileSystemRights.FullControl),
                 })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, rights, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        new DirectoryInfo(path).SetAccessControl(security);
    }
}

/// <summary>Attempts under slot accounts (ADR-006, rules 1, 2, 5 and 6; RNF-004): the step runs as its slot at Low
/// integrity, in an attempt directory which carries the descriptor of rule 5 and goes after the attempt, and a slot
/// runs one attempt at a time; the containment suite is <see cref="ContainmentSuiteTests"/>. The slot accounts are
/// created on the server for the run and removed after it.</summary>
public sealed class SlotStepHostTests(SlotAccountsFixture slots) : IClassFixture<SlotAccountsFixture>
{
    private readonly StepLogs logs = new();

    private bool Skipped()
    {
        if (slots.Reason is { } reason)
        {
            Assert.Skip(reason);
            return true;
        }

        return false;
    }

    /// <summary>Skips a test that starts attempts under a slot when this process may not, unless the run requires
    /// them.</summary>
    private bool CannotStart()
    {
        if (Skipped())
        {
            return true;
        }

        if (slots.RightsHeld)
        {
            return false;
        }

        const string why = "this account does not hold SeAssignPrimaryTokenPrivilege and SeIncreaseQuotaPrivilege (F-2 of PoC-04)";
        if (Environment.GetEnvironmentVariable("ARP_SLOT_TESTS") == "required")
        {
            Assert.Fail(why);
        }

        Assert.Skip(why + "; the CI runs these tests as SYSTEM");
        return true;
    }

    private StepProcessLauncher Launcher(JobObjectStepHost host) =>
        new(new FixtureStep(Path.Combine(slots.Steps, "minimal_step.py")), slots.Attempts, logs, TimeProvider.System, host);

    private static Dispatch Dispatch(JsonObject inputs) => new()
    {
        Attempt = new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 1 },
        InputsJson = inputs.ToJsonString(),
        TimeoutMs = 120000,
        HeartbeatTimeoutMs = 60000,
        CancelGraceMs = 2000,
    };

    private async Task<StepOutcome> Run(JobObjectStepHost host, JsonObject inputs)
    {
        var process = await Launcher(host).StartAsync(Dispatch(inputs), TestContext.Current.CancellationToken);
        return await process.Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ADR_006_an_attempt_runs_as_its_slot_with_a_low_integrity_token()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "identity" });

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        var whoami = (string)JsonNode.Parse(outcome.OutputsJson)!["whoami"]!;
        using var agent = WindowsIdentity.GetCurrent();
        Assert.Contains(slots.Slots[0].Sid.Value, whoami, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(agent.User!.Value, whoami, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("S-1-16-4096", whoami, StringComparison.Ordinal);
        Assert.DoesNotContain("S-1-16-8192", whoami, StringComparison.Ordinal);
        Assert.DoesNotContain("S-1-5-32-544", whoami, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADR_006_an_attempt_under_its_slot_can_load_user32_once_the_agent_shares_its_window_station()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        // Rule 3 (F-10 of PoC-04): what a browser needs to start under a slot.
        SlotWindowStation.Grant([slots.Slots[0].Sid]);
        var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "user32" });

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        Assert.Equal("window", (string?)JsonNode.Parse(outcome.OutputsJson)!["user32"]);
        Assert.Contains(slots.Slots[0].Sid, SlotWindowStation.Allowed(desktop: false, SlotWindowStation.WindowStationRights));
        Assert.Contains(slots.Slots[0].Sid, SlotWindowStation.Allowed(desktop: true, SlotWindowStation.DesktopRights));
        // Granting again adds nothing.
        var sid = slots.Slots[0].Sid.Value;
        var before = Entries(sid);
        SlotWindowStation.Grant([slots.Slots[0].Sid]);
        Assert.Equal(before, Entries(sid));

        static int Entries(string sid)
        {
            var count = 0;
            foreach (var allowed in SlotWindowStation.Allowed(desktop: false, SlotWindowStation.WindowStationRights))
            {
                count += allowed.Value == sid ? 1 : 0;
            }

            return count;
        }
    }

    [Fact]
    public async Task ADR_006_a_slot_runs_one_attempt_at_a_time_and_its_directory_carries_rule_5()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var slot = slots.Slots[1];
        var host = new JobObjectStepHost([slot]);
        var busy = await Launcher(host).StartAsync(Dispatch(new JsonObject { ["mode"] = "busy" }), TestContext.Current.CancellationToken);
        for (var waited = 0; !logs.All().Contains("running busy", StringComparison.Ordinal); waited += 50)
        {
            Assert.True(waited < 60000, "the step did not start: " + logs.All());
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        var directory = Assert.Single(Directory.GetDirectories(slots.Attempts));
        var security = new DirectoryInfo(directory).GetAccessControl(AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected);
        using var agent = WindowsIdentity.GetCurrent();
        var rules = new HashSet<(string, int, AccessControlType)>();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            rules.Add((((SecurityIdentifier)rule.IdentityReference).Value, (int)rule.FileSystemRights, rule.AccessControlType));
        }

        const int full = (int)FileSystemRights.FullControl;
        Assert.Equal(new HashSet<(string, int, AccessControlType)>
        {
            ("S-1-5-18", full, AccessControlType.Allow),
            ("S-1-5-32-544", full, AccessControlType.Allow),
            (agent.User!.Value, full, AccessControlType.Allow),
            (slot.Sid.Value, 0x1301bf, AccessControlType.Allow),
            ("S-1-3-4", 0x1301bf, AccessControlType.Allow),
        }, rules);

        // The slot is busy: a second attempt is refused before it starts, and leaves no directory.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Launcher(host).StartAsync(Dispatch(new JsonObject { ["mode"] = "echo" }), TestContext.Current.CancellationToken));
        Assert.Single(Directory.GetDirectories(slots.Attempts));

        await busy.StopAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(Outcome.Cancelled, (await busy.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken)).Outcome);

        // Once the attempt ended, the slot is free again.
        var next = await Run(host, new JsonObject { ["mode"] = "echo" });
        Assert.Equal(Outcome.Succeeded, next.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(slots.Attempts));
    }

    [Fact]
    public async Task ADR_006_the_sweep_ends_what_runs_under_the_slot_outside_any_job()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var slot = slots.Slots[0];
        // Nothing runs under the slot between attempts.
        Assert.Equal(0, slot.EndProcesses());

        // A process of the slot the sweep must end: here an attempt's step, started directly on the host, stands
        // for one that left its Job.
        var python = new PythonFixture("minimal_step.py").Resolve(Dispatch([])).FileName;
        var directory = Path.Combine(slots.Attempts, "sweep-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using var step = new JobObjectStepHost([slot]).Start(new StepStart(python, ["-I", "-c", "import time; time.sleep(60)"], directory, AttemptLimits.Default));
            Assert.True(slot.EndProcesses() >= 1);
            await step.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.True(step.HasExited);
            // The host still holds the ended process's handle: it no longer counts as running.
            Assert.Equal(0, slot.EndProcesses());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void ADR_006_the_slot_rule_blocks_every_address_outside_the_allowed_list()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the Windows Firewall rule is Windows only");
            return;
        }

        Assert.Equal("0.0.0.0-1.1.1.0,1.1.1.2-10.0.0.0,10.0.0.2-255.255.255.255,::-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff",
            SlotFirewall.BlockedAddresses([System.Net.IPAddress.Parse("10.0.0.1"), System.Net.IPAddress.Parse("1.1.1.1"), System.Net.IPAddress.Parse("1.1.1.1")]));
        Assert.Equal("0.0.0.0-255.255.255.255,::-::1,::3-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff",
            SlotFirewall.BlockedAddresses([System.Net.IPAddress.Parse("::2")]));
        Assert.Equal("0.0.0.0-255.255.255.255,::-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", SlotFirewall.BlockedAddresses([]));
        // The edges of the space, and an IPv4 address written as IPv4-mapped IPv6.
        Assert.Equal("0.0.0.1-255.255.255.254,::-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff",
            SlotFirewall.BlockedAddresses([System.Net.IPAddress.Parse("0.0.0.0"), System.Net.IPAddress.Parse("255.255.255.255").MapToIPv6()]));
    }

    [Fact]
    public void DEC_98_the_agent_finds_the_slot_rule_in_place_only_when_it_blocks_outbound_for_exactly_its_slots()
    {
        if (Skipped() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var rule = "AutomatRPA test " + Guid.NewGuid().ToString("N")[..8];
        SecurityIdentifier[] both = [slots.Slots[0].Sid, slots.Slots[1].Sid];
        Assert.Contains("does not exist", Verify(both, rule), StringComparison.Ordinal);
        SlotFirewall.Apply(both, [System.Net.IPAddress.Parse("10.0.0.1")], rule);
        try
        {
            Assert.Null(Verify(both, rule));
            // A rule that leaves a slot out, or covers another account, is not the agent's rule.
            Assert.Contains("exactly the agent's slot accounts", Verify([both[0]], rule), StringComparison.Ordinal);

            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!)!;
            policy.Rules.Item(rule).Enabled = false;
            Assert.Contains("is disabled", Verify(both, rule), StringComparison.Ordinal);
        }
        finally
        {
            SlotFirewall.Remove(rule);
        }

        Assert.Contains("does not exist", Verify(both, rule), StringComparison.Ordinal);
    }

    [Fact]
    public void DEC_141_an_allowed_address_is_open_only_on_its_ports_and_the_rule_records_the_digest_of_its_list()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the Windows Firewall rule is Windows only");
            return;
        }

        Assert.Equal("1-442,444-65535", SlotFirewall.BlockedPorts([443]));
        Assert.Equal("2-79,81-442,444-65534", SlotFirewall.BlockedPorts([443, 1, 80, 65535, 443, 0, 70000]));
        Assert.Equal("1-65535", SlotFirewall.BlockedPorts([]));
        Assert.Equal(string.Empty, SlotFirewall.BlockedPorts(Enumerable.Range(1, 65535)));

        Assert.Equal(("sha256:abc", 3), SlotFirewall.Applied("Blocks the AutomatRPA slot accounts (RF-029). list sha256:abc; port rules 3"));
        Assert.Equal(("installer", 0), SlotFirewall.Applied("... list installer; port rules 0"));
        // A rule of the installer before DEC-141, or a description changed by hand, names no list.
        Assert.Equal((null, 0), SlotFirewall.Applied("Blocks the AutomatRPA slot accounts from every destination outside the allowed list (ADR-006, RF-029)."));
        Assert.Equal((null, 0), SlotFirewall.Applied("list sha256:abc; port rules x"));
        Assert.Equal((null, 0), SlotFirewall.Applied(null));
    }

    [Fact]
    public void DEC_141_the_agent_refuses_attempts_until_the_rule_is_applied_for_the_list_of_the_dispatch()
    {
        if (Skipped() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var rule = "AutomatRPA test " + Guid.NewGuid().ToString("N")[..8];
        SecurityIdentifier[] both = [slots.Slots[0].Sid, slots.Slots[1].Sid];
        var digest = NetworkAllowlistDigest.Of([("10.0.0.1", 443), ("10.0.0.1", 8443), ("10.0.0.2", 1433)]);
        SlotFirewall.Apply(both, [System.Net.IPAddress.Parse("10.0.0.1")], rule);
        try
        {
            // The installer's rule names no list of the core.
            Assert.Contains("not applied for the environment's allowed list", SlotFirewall.VerifyList(both, digest, rule), StringComparison.Ordinal);
            SlotFirewall.Apply(both, [new SlotDestination(System.Net.IPAddress.Parse("10.0.0.1"), [443, 8443]), new SlotDestination(System.Net.IPAddress.Parse("10.0.0.2"), [1433])],
                digest, rule);
            Assert.Null(SlotFirewall.VerifyList(both, digest, rule));
            Assert.Contains("changed since", SlotFirewall.VerifyList(both, NetworkAllowlistDigest.Of([("10.0.0.1", 443)]), rule), StringComparison.Ordinal);

            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!)!;
            Assert.Equal("1-442,444-8442,8444-65535", (string)policy.Rules.Item(rule + " ports 1").RemotePorts);
            // A port rule disabled by hand is a rule out of place (fail closed).
            policy.Rules.Item(rule + " ports 2").Enabled = false;
            Assert.Contains("is disabled", SlotFirewall.VerifyList(both, digest, rule), StringComparison.Ordinal);

            // Applying a shorter list removes the port rules it no longer needs.
            SlotFirewall.Apply(both, [], NetworkAllowlistDigest.Of(Array.Empty<(string Host, int Port)>()), rule);
            Assert.Null(SlotFirewall.VerifyList(both, NetworkAllowlistDigest.Of(Array.Empty<(string Host, int Port)>()), rule));
            Assert.ThrowsAny<Exception>(() => (object)policy.Rules.Item(rule + " ports 1"));
        }
        finally
        {
            SlotFirewall.Remove(rule);
        }
    }

    [Fact]
    public void DEC_98_the_users_of_the_rule_come_from_its_sddl()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the firewall rule is Windows only");
            return;
        }

        Assert.Equal(["S-1-5-21-1-1001", "S-1-5-21-1-1002"], SlotFirewall.UsersOf("D:(A;;CC;;;S-1-5-21-1-1001)(A;;CC;;;S-1-5-21-1-1002)").Order(StringComparer.Ordinal));
        Assert.Empty(SlotFirewall.UsersOf("D:(D;;CC;;;S-1-5-21-1-1001)"));
        Assert.Empty(SlotFirewall.UsersOf(null));
    }

    private static string? Verify(SecurityIdentifier[] sids, string rule) => OperatingSystem.IsWindows() ? SlotFirewall.Verify(sids, rule) : null;

    [Fact]
    public void ADR_006_a_host_with_slots_says_which_rights_its_account_lacks()
    {
        if (Skipped() || !OperatingSystem.IsWindows())
        {
            return;
        }

        if (slots.RightsHeld)
        {
            Assert.Skip("this account holds the rights");
            return;
        }

        var refused = Assert.Throws<InvalidOperationException>(() => OperatingSystem.IsWindows() ? new JobObjectStepHost(slots.Slots) : null);
        Assert.Contains("SeAssignPrimaryTokenPrivilege", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADR_006_provisioning_again_replaces_the_password_and_removal_is_idempotent()
    {
        if (Skipped() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var name = slots.NewName();
        var first = SlotProvisioning.NewPassword();
        var second = SlotProvisioning.NewPassword();
        try
        {
            SlotProvisioning.Provision(name, first);
            var sid = SlotProvisioning.Provision(name, second);

            Assert.Throws<Win32Exception>(() => LogOnOnce(name, first));
            using (var slot = SlotAccount.LogOn(name, second))
            {
                Assert.Equal(sid, slot.Sid);
            }

            SlotProvisioning.Remove(name);
            SlotProvisioning.Remove(name);
            Assert.Throws<IdentityNotMappedException>(() => LogOnOnce(name, second));
        }
        finally
        {
            Array.Clear(first);
            Array.Clear(second);
        }
    }

    [Fact]
    public void ADR_006_slot_passwords_are_long_random_and_complex()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("slot accounts are Windows only");
            return;
        }

        var passwords = new List<string>();
        for (var i = 0; i < 50; i++)
        {
            passwords.Add(new string(SlotProvisioning.NewPassword()));
        }

        Assert.All(passwords, p =>
        {
            Assert.Equal(40, p.Length);
            Assert.Contains(p, char.IsLower);
            Assert.Contains(p, char.IsUpper);
            Assert.Contains(p, char.IsDigit);
            Assert.Contains(p, c => !char.IsLetterOrDigit(c));
        });
        Assert.Equal(passwords.Count, passwords.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>Logs <paramref name="name"/> on and off again; the guard keeps CA1416 satisfied inside lambdas.</summary>
    private static void LogOnOnce(string name, char[] password)
    {
        if (OperatingSystem.IsWindows())
        {
            SlotAccount.LogOn(name, password).Dispose();
        }
    }
}

/// <summary>The machine's Python on a step file the slots can read.</summary>
internal sealed class FixtureStep(string path) : IStepProgramResolver
{
    public StepProgram Resolve(Dispatch dispatch) => new PythonFixture("minimal_step.py").Resolve(dispatch) with { Arguments = ["-I", path] };
}

/// <summary>The agent's own composition of attempts under slot accounts (Delivery plan, M2; ADR-006; DEC-96 and
/// DEC-98), as <c>automatrpa-agent run</c> builds it with <see cref="SlotStepHosts.Create"/>: the slot logs on with
/// the password of the agent's store, reads the step type files it was granted, and no attempt starts while its
/// egress rule is missing. Windows only, run as SYSTEM in the CI.</summary>
public sealed class SlotCompositionTests(SlotAccountsFixture slots) : IClassFixture<SlotAccountsFixture>
{
    [Fact]
    public async Task DEC_98_the_agents_slot_composition_runs_an_attempt_only_once_the_egress_rule_is_in_place()
    {
        if (slots.Reason is { } reason)
        {
            Assert.Skip(reason);
            return;
        }

        if (!slots.RightsHeld)
        {
            const string why = "this account does not hold SeAssignPrimaryTokenPrivilege and SeIncreaseQuotaPrivilege (F-2 of PoC-04)";
            if (Environment.GetEnvironmentVariable("ARP_SLOT_TESTS") == "required")
            {
                Assert.Fail(why);
            }

            Assert.Skip(why + "; the CI runs these tests as SYSTEM");
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            await Compose();
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task Compose()
    {
        // A slot provisioned the way the installer does it: its password only in the agent's DPAPI store.
        var name = slots.NewName();
        var password = SlotProvisioning.NewPassword();
        var state = Directory.CreateDirectory(Path.Combine(slots.Root, "agent-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        SecurityIdentifier sid;
        try
        {
            sid = SlotProvisioning.Provision(name, password);
            var store = new SlotPasswordStore(Path.Combine(state, "slots.json"));
            store.Save(name, password);
            store.Commit(name);
        }
        finally
        {
            Array.Clear(password);
        }

        var stepTypes = Directory.CreateDirectory(Path.Combine(state, "step-types")).FullName;
        var rule = "AutomatRPA test " + Guid.NewGuid().ToString("N")[..8];
        var (host, _) = SlotStepHosts.Create(Path.Combine(state, "slots.json"), [name], stepTypes);

        // Fail closed (T-03): the readiness of the default rule name is checked against the slot's SID, and a
        // rule for this test only stands in for it here.
        Assert.Contains("does not exist", SlotFirewall.Verify([sid], rule), StringComparison.Ordinal);
        SlotFirewall.Apply([sid], [System.Net.IPAddress.Parse("10.0.0.1")], rule);
        try
        {
            Assert.Null(SlotFirewall.Verify([sid], rule));

            // The step file lives in the granted folder: the slot reads and runs it, as a fetched step type.
            var step = Path.Combine(Directory.CreateDirectory(Path.Combine(stepTypes, "v1", "files")).FullName, "minimal_step.py");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Steps", "minimal_step.py"), step);
            var launcher = new StepProcessLauncher(new FixtureStep(step), slots.Attempts, new StepLogs(), TimeProvider.System, host);
            var process = await launcher.StartAsync(new Dispatch
            {
                Attempt = new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 1 },
                InputsJson = new JsonObject { ["mode"] = "identity" }.ToJsonString(),
                TimeoutMs = 120000,
                HeartbeatTimeoutMs = 60000,
                CancelGraceMs = 2000,
            }, TestContext.Current.CancellationToken);
            var outcome = await process.Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);

            Assert.True(outcome.Outcome == Outcome.Succeeded, $"the attempt under the slot did not succeed: {outcome}");
            Assert.Contains(sid.Value, (string)JsonNode.Parse(outcome.OutputsJson)!["whoami"]!, StringComparison.OrdinalIgnoreCase);
            // The slot may read the step type files, never change them (CA-024.4).
            var rules = new DirectoryInfo(stepTypes).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().Where(r => r.IdentityReference.Value == sid.Value).ToList();
            Assert.NotEmpty(rules);
            Assert.All(rules, r => Assert.Equal(0, (int)(r.FileSystemRights & (FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.ChangePermissions))));
        }
        finally
        {
            SlotFirewall.Remove(rule);
        }
    }
}
