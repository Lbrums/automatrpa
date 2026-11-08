using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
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

    private static void Protect(string path, (SecurityIdentifier Sid, FileSystemRights Rights) extra)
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
                     extra,
                 })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, rights, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        new DirectoryInfo(path).SetAccessControl(security);
    }
}

/// <summary>Attempts under slot accounts (ADR-006, rules 1, 2, 5 and 6; RNF-004): the step runs as its slot at Low
/// integrity, writes only in its attempt directory, which carries the descriptor of rule 5 and goes after the
/// attempt, and a slot runs one attempt at a time. The slot accounts are created on the server for the run and
/// removed after it.</summary>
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
    public async Task ADR_006_the_step_writes_in_its_attempt_directory_and_nowhere_else()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var publicFolder = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
        var folders = new JsonArray(slots.Medium, slots.Root, publicFolder, Path.GetTempPath());
        var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "probe", ["folders"] = folders });

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        var written = JsonNode.Parse(outcome.OutputsJson)!["written"]!.AsObject().ToDictionary(p => p.Key, p => (string)p.Value!);
        var refused = written.Where(p => p.Value != "written").Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(written.Count - 1, refused.Count);
        Assert.Superset(new HashSet<string>([slots.Medium, slots.Root, publicFolder, Path.GetTempPath()], StringComparer.OrdinalIgnoreCase), refused);
        Assert.False(File.Exists(Path.Combine(slots.Medium, "probe.txt")));
        // The agent still removes what the step wrote in its directory (CA-012.4).
        Assert.Empty(Directory.EnumerateFileSystemEntries(slots.Attempts));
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
    public async Task ADR_006_the_slot_rule_lets_a_step_reach_only_the_allowed_addresses()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        // Two public resolvers stand in for an allowed and a forbidden destination: the firewall does not filter
        // loopback traffic, so the destinations must be off the machine.
        const string allowed = "1.1.1.1:443";
        const string forbidden = "8.8.8.8:443";
        var rule = "AutomatRPA test " + Guid.NewGuid().ToString("N")[..8];
        SlotFirewall.Apply([slots.Slots[0].Sid], [System.Net.IPAddress.Parse("1.1.1.1")], rule);
        try
        {
            var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "connect", ["targets"] = new JsonArray(allowed, forbidden) });

            Assert.Equal(Outcome.Succeeded, outcome.Outcome);
            var reached = JsonNode.Parse(outcome.OutputsJson)!["reached"]!;
            Assert.Equal("connected", (string?)reached[allowed]);
            // WSAEACCES: the firewall refused the connection on the machine, before any packet left it.
            Assert.Equal("PermissionError:10013", (string?)reached[forbidden]);
        }
        finally
        {
            SlotFirewall.Remove(rule);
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

    /// <summary>The machine's Python on a step file the slots can read.</summary>
    private sealed class FixtureStep(string path) : IStepProgramResolver
    {
        public StepProgram Resolve(Dispatch dispatch) => new PythonFixture("minimal_step.py").Resolve(dispatch) with { Arguments = ["-I", path] };
    }
}
