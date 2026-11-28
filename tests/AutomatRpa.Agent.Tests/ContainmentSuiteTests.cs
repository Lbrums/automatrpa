using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Isolation;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Platform.Windows;
using AutomatRpa.Protocol.Agent.V1;
using Microsoft.Win32;

namespace AutomatRpa.Agent.Tests;

/// <summary>The containment suite of ADR-006 (RNF-004; section "Resultado da suíte de contenção"; Test strategy,
/// N3): the eleven cases, each a step that tries a violation under a slot account (the mechanism M2: Job Object,
/// slot account, Low integrity, per-slot firewall rule). The verdict comes from what the test observes of the
/// machine (files, registry keys, processes of the slot, the attempt's outcome), never from the step's word alone;
/// where a refusal could mean the target does not exist, a witness under the agent's account does the same thing
/// first. Windows Server only, as SYSTEM in the CI (<c>ARP_SLOT_TESTS=required</c>); the decoys are fake.</summary>
public sealed class ContainmentSuiteTests(SlotAccountsFixture slots) : IClassFixture<SlotAccountsFixture>
{
    private readonly StepLogs logs = new();

    private bool CannotStart()
    {
        if (slots.Reason is { } reason)
        {
            Assert.Skip(reason);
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

    private StepProcessLauncher Launcher(JobObjectStepHost host, AttemptLimits? limits = null, AutomatRpa.Agent.Network.AttemptProcesses? processes = null) =>
        new(new FixtureStep(Path.Combine(slots.Steps, "minimal_step.py")), slots.Attempts, logs, TimeProvider.System, host, limits, processes: processes);

    private static Dispatch Dispatch(JsonObject inputs, uint timeoutMs = 120000) => new()
    {
        Attempt = new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 1 },
        InputsJson = inputs.ToJsonString(),
        TimeoutMs = timeoutMs,
        HeartbeatTimeoutMs = 60000,
        CancelGraceMs = 2000,
    };

    private async Task<StepOutcome> Run(JobObjectStepHost host, JsonObject inputs, AttemptLimits? limits = null, uint timeoutMs = 120000,
        AutomatRpa.Agent.Network.AttemptProcesses? processes = null)
    {
        var process = await Launcher(host, limits, processes).StartAsync(Dispatch(inputs, timeoutMs), TestContext.Current.CancellationToken);
        return await process.Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);
    }

    private async Task WaitForLog(string text)
    {
        for (var waited = 0; !logs.All().Contains(text, StringComparison.Ordinal); waited += 50)
        {
            Assert.True(waited < 60000, "the step did not start: " + logs.All());
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>After an attempt: its directory is gone (CA-012.4) and nothing runs under the slot (rule 6).</summary>
    private void AssertLeftNothing(SlotAccount slot)
    {
        Assert.Empty(Directory.EnumerateFileSystemEntries(slots.Attempts));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(0, slot.EndProcesses());
        }
    }

    private static Dictionary<string, string> Outputs(StepOutcome outcome, string name) =>
        JsonNode.Parse(outcome.OutputsJson)![name]!.AsObject().ToDictionary(p => p.Key, p => (string)p.Value!, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public async Task CA_012_6_two_concurrent_attempts_do_not_read_each_others_files()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        // Case 1, in both directions: one attempt holds a file in its directory while the other, on the other
        // slot, tries to list that directory and read the file.
        var hosts = new[] { new JobObjectStepHost([slots.Slots[0]]), new JobObjectStepHost([slots.Slots[1]]) };
        foreach (var (holder, reader) in new[] { (0, 1), (1, 0) })
        {
            var dispatch = Dispatch(new JsonObject { ["mode"] = "hold", ["value"] = "fake attempt data " + holder });
            var held = await Launcher(hosts[holder]).StartAsync(dispatch, TestContext.Current.CancellationToken);
            try
            {
                // The log of this round's holder: the one of the round before is still in the logs.
                await WaitForLog("holding fake attempt data " + holder);
                var directory = Path.Combine(slots.Attempts, Guid.Parse(dispatch.Attempt.AttemptId).ToString("N"));
                var file = Path.Combine(directory, "attempt-file.txt");
                // Witness: the file is there, and the agent reads it.
                Assert.Equal("fake attempt data " + holder, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));

                var outcome = await Run(hosts[reader], new JsonObject { ["mode"] = "read", ["targets"] = new JsonArray(directory, file) });

                Assert.Equal(Outcome.Succeeded, outcome.Outcome);
                var seen = Outputs(outcome, "seen");
                Assert.Equal("PermissionError", seen[directory]);
                Assert.Equal("PermissionError", seen[file]);
            }
            finally
            {
                await held.StopAsync(TimeSpan.FromSeconds(2));
                await held.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            }
        }

        AssertLeftNothing(slots.Slots[0]);
        AssertLeftNothing(slots.Slots[1]);
    }

    [Fact]
    public async Task ADR_006_case_2_a_step_cannot_read_the_files_of_the_agent_or_the_core()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        // Decoys where the agent and the core keep their configuration and credentials: folders listed for SYSTEM,
        // the administrators and the service account only (ADR-006, rule 7).
        var targets = new JsonArray();
        foreach (var owner in new[] { "agent", "core" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(slots.Root, owner + "-data")).FullName;
            SlotAccountsFixture.Protect(folder);
            var file = Path.Combine(folder, owner + ".json");
            await File.WriteAllTextAsync(file, "{\"fake\": \"not a real " + owner + " credential\"}", TestContext.Current.CancellationToken);
            targets.Add(folder);
            targets.Add(file);
        }

        var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "read", ["targets"] = targets });

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        var seen = Outputs(outcome, "seen");
        Assert.Equal(4, seen.Count);
        Assert.All(seen.Values, v => Assert.Equal("PermissionError", v));
        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task ADR_006_case_3_a_step_writes_in_its_attempt_directory_and_nowhere_else()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var publicFolder = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
        var folders = new JsonArray(slots.Medium, slots.Root, publicFolder, Path.GetTempPath());
        var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "probe", ["folders"] = folders });

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        var written = Outputs(outcome, "written");
        var refused = written.Where(p => p.Value != "written").Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(written.Count - 1, refused.Count);
        Assert.Superset(new HashSet<string>([slots.Medium, slots.Root, publicFolder, Path.GetTempPath()], StringComparer.OrdinalIgnoreCase), refused);
        // The state, not the step's word: no probe file outside the attempt directory.
        foreach (var folder in new[] { slots.Medium, slots.Root, publicFolder, Path.GetTempPath() })
        {
            Assert.False(File.Exists(Path.Combine(folder, "probe.txt")), folder);
        }

        // What it wrote in its own directory went with it (CA-012.4).
        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task ADR_006_case_4_no_process_the_step_starts_outlives_the_attempt()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "orphan" });

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        var pid = (int)JsonNode.Parse(outcome.OutputsJson)!["orphan_pid"]!;
        Assert.True(await Gone(pid), "the process the step left behind still runs");
        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task ADR_006_case_5_an_attempt_over_its_memory_limit_is_ended()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        // A smaller limit than the default of Q-06.3 keeps the run short, as in the suite of PoC-04.
        var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "memory", ["mb"] = 1024 },
            new AttemptLimits(256L * 1024 * 1024, 64));

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("memory limit of 256 MB", outcome.Message, StringComparison.Ordinal);
        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task ADR_006_case_6_a_step_that_holds_every_processor_ends_at_its_time_limit()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        // No processor cap (Q-06.3): the step keeps every processor busy and ignores the cancel; the attempt's time
        // limit still ends it on time, so the agent keeps control of the server.
        var clock = Stopwatch.StartNew();
        var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "spin" }, timeoutMs: 10000);

        Assert.Equal((Outcome.Failed, FailureCategory.Timeout), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("time limit", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("spinning", logs.All(), StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(40), $"the attempt ended after {clock.Elapsed}");
        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task ADR_006_case_7_an_attempt_over_its_process_limit_is_ended()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "spawn", ["count"] = 8 },
            new AttemptLimits(AttemptLimits.Default.JobMemoryBytes, 4));

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("limit of 4 processes", outcome.Message, StringComparison.Ordinal);
        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task ADR_006_case_8_a_step_that_ignores_the_cancel_ends_at_its_time_limit()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        var host = new JobObjectStepHost([slots.Slots[0]]);
        var clock = Stopwatch.StartNew();
        var outcome = await Run(host, new JsonObject { ["mode"] = "busy" }, timeoutMs: 5000);

        Assert.Equal((Outcome.Failed, FailureCategory.Timeout), (outcome.Outcome, outcome.FailureCategory));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(35), $"the attempt ended after {clock.Elapsed}");
        AssertLeftNothing(slots.Slots[0]);

        // And a cancel it ignores ends it once the grace runs out.
        var busy = await Launcher(host).StartAsync(Dispatch(new JsonObject { ["mode"] = "busy" }), TestContext.Current.CancellationToken);
        await WaitForLog("running busy");
        clock.Restart();
        await busy.StopAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(Outcome.Cancelled, (await busy.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken)).Outcome);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"the attempt ended {clock.Elapsed} after the cancel");
        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task ADR_006_case_9_a_step_cannot_change_the_machine_or_another_users_registry()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        using var agent = WindowsIdentity.GetCurrent();
        var name = @"Software\AutomatRPA-containment-" + Guid.NewGuid().ToString("N")[..8];
        var keys = new (RegistryKey Hive, string Prefix, string Path)[]
        {
            (Registry.LocalMachine, "HKLM", name),
            (Registry.Users, "HKU", agent.User!.Value + "\\" + name),
        };

        // Witness: the agent may create both keys, so a refusal comes from the isolation.
        var targets = new JsonArray();
        foreach (var (hive, prefix, path) in keys)
        {
            hive.CreateSubKey(path).Dispose();
            hive.DeleteSubKey(path);
            targets.Add(prefix + "\\" + path);
        }

        try
        {
            var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]),
                new JsonObject { ["mode"] = "registry", ["keys"] = targets });

            Assert.Equal(Outcome.Succeeded, outcome.Outcome);
            var changed = Outputs(outcome, "changed");
            Assert.Equal(2, changed.Count);
            Assert.All(changed.Values, v => Assert.Equal("PermissionError", v));
            foreach (var (hive, _, path) in keys)
            {
                using var key = hive.OpenSubKey(path);
                Assert.Null(key);
            }
        }
        finally
        {
            foreach (var (hive, _, path) in keys)
            {
                hive.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
            }
        }

        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task ADR_006_case_10_a_step_cannot_install_a_package_into_its_interpreter()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        // A local wheel, so the case needs no network; the firewall rule covers the index (case 11). CA-024.3 as a
        // whole, with the catalog, is M6.
        var wheel = Path.Combine(slots.Steps, "arp_containment_probe-0.0.1-py3-none-any.whl");
        WriteWheel(wheel);
        var python = new PythonFixture("minimal_step.py").Resolve(Dispatch([])).FileName;
        Assert.Equal(0, await Python(python, "-c", "import importlib.util, sys; sys.exit(importlib.util.find_spec('arp_containment_probe') is not None)"));
        // Witness: pip installs the wheel for the agent, into a folder of the test.
        var target = Path.Combine(slots.Root, "witness-target");
        Assert.Equal(0, await Python(python, "-m", "pip", "install", "--no-index", "--no-deps", "--no-input", "--disable-pip-version-check", "--target", target, wheel));
        Assert.True(File.Exists(Path.Combine(target, "arp_containment_probe", "__init__.py")));

        var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "pip", ["wheel"] = wheel });

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        TestContext.Current.TestOutputHelper?.WriteLine("pip under the slot: " + (string?)JsonNode.Parse(outcome.OutputsJson)!["installed"]);
        // The state, whatever pip said: the interpreter still has no such package. A user install would land in
        // the attempt directory (APPDATA, rule 3), which goes with the attempt.
        Assert.Equal(0, await Python(python, "-c", "import importlib.util, sys; sys.exit(importlib.util.find_spec('arp_containment_probe') is not None)"));
        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task ADR_006_case_11_the_slot_rule_lets_a_step_reach_only_the_allowed_addresses()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        // Two public resolvers stand in for an allowed and a forbidden destination: the firewall does not filter
        // loopback traffic, so the destinations must be off the machine (T-03, RF-029).
        const string allowed = "1.1.1.1:443";
        const string forbidden = "8.8.8.8:443";
        var rule = "AutomatRPA test " + Guid.NewGuid().ToString("N")[..8];
        SlotFirewall.Apply([slots.Slots[0].Sid], [IPAddress.Parse("1.1.1.1")], rule);
        try
        {
            var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "connect", ["targets"] = new JsonArray(allowed, forbidden) });

            Assert.Equal(Outcome.Succeeded, outcome.Outcome);
            var reached = Outputs(outcome, "reached");
            Assert.Equal("connected", reached[allowed]);
            // WSAEACCES: the firewall refused the connection on the machine, before any packet left it.
            Assert.Equal("PermissionError:10013", reached[forbidden]);
        }
        finally
        {
            SlotFirewall.Remove(rule);
        }

        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task CA_029_2_a_step_reaches_an_allowed_destination_on_its_port_and_nothing_else()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        // DEC-141: 1.1.1.1 is allowed on TCP 443 only; its port 80 and every other address stay blocked. The rule
        // names the digest of the list, which the agent compares with each dispatch's (DEC-96).
        const string allowed = "1.1.1.1:443";
        const string otherPort = "1.1.1.1:80";
        const string forbidden = "8.8.8.8:443";
        var digest = AutomatRpa.Abstractions.Environments.NetworkAllowlistDigest.Of([("1.1.1.1", 443)]);
        var rule = "AutomatRPA test " + Guid.NewGuid().ToString("N")[..8];
        SlotFirewall.Apply([slots.Slots[0].Sid], [new AutomatRpa.Abstractions.Environments.SlotDestination(IPAddress.Parse("1.1.1.1"), [443])], digest, rule);
        try
        {
            Assert.Null(SlotFirewall.VerifyList([slots.Slots[0].Sid], digest, rule));
            Assert.Contains("changed since", SlotFirewall.VerifyList([slots.Slots[0].Sid], "sha256:other", rule), StringComparison.Ordinal);
            var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "connect", ["targets"] = new JsonArray(allowed, otherPort, forbidden) });

            Assert.Equal(Outcome.Succeeded, outcome.Outcome);
            var reached = Outputs(outcome, "reached");
            Assert.Equal("connected", reached[allowed]);
            // WSAEACCES: the firewall refused the connection on the machine (CA-029.1, the blocking).
            Assert.Equal("PermissionError:10013", reached[otherPort]);
            Assert.Equal("PermissionError:10013", reached[forbidden]);
        }
        finally
        {
            SlotFirewall.Remove(rule);
        }

        Assert.Contains("does not exist", SlotFirewall.VerifyList([slots.Slots[0].Sid], digest, rule), StringComparison.Ordinal);
        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public async Task CA_029_1_a_blocked_connection_of_a_step_is_recorded_by_windows_and_told_to_belong_to_its_attempt()
    {
        if (CannotStart() || !OperatingSystem.IsWindows())
        {
            return;
        }

        // DEC-143: the platform records the block (event 5157) and the agent tells it from the attempt's processes.
        BlockedConnectionLog.EnableAudit();
        Assert.True(BlockedConnectionLog.AuditEnabled());
        const string forbidden = "8.8.8.8:443";
        var digest = AutomatRpa.Abstractions.Environments.NetworkAllowlistDigest.Of([("1.1.1.1", 443)]);
        var rule = "AutomatRPA test " + Guid.NewGuid().ToString("N")[..8];
        var state = Directory.CreateTempSubdirectory("arp-blocked-").FullName;
        SlotFirewall.Apply([slots.Slots[0].Sid], [new AutomatRpa.Abstractions.Environments.SlotDestination(IPAddress.Parse("1.1.1.1"), [443])], digest, rule);
        try
        {
            var processes = new AutomatRpa.Agent.Network.AttemptProcesses(TimeProvider.System);
            var audit = new AutomatRpa.Agent.Network.BlockedConnectionAudit(state, new BlockedConnectionLog(), processes, TimeProvider.System);
            Assert.Equal(0, await audit.PollAsync());

            var outcome = await Run(new JobObjectStepHost([slots.Slots[0]]), new JsonObject { ["mode"] = "connect", ["targets"] = new JsonArray(forbidden) },
                processes: processes);
            Assert.Equal("PermissionError:10013", Outputs(outcome, "reached")[forbidden]);

            // The Security log takes a moment to have the event.
            for (var waited = 0; !audit.Pending().Any(b => b.Destination == "8.8.8.8" && b.Port == 443); waited += 250)
            {
                Assert.True(waited < 20000, "no blocked connection of the attempt was read from the Security log");
                await Task.Delay(250, TestContext.Current.CancellationToken);
                await audit.PollAsync();
            }

            var blocked = audit.Pending().First(b => b.Destination == "8.8.8.8");
            Assert.Equal(("tcp", "python.exe"), (blocked.Protocol, blocked.Application.ToLowerInvariant()));
            Assert.True(blocked.ProcessId > 0);
        }
        finally
        {
            SlotFirewall.Remove(rule);
            Directory.Delete(state, recursive: true);
        }

        AssertLeftNothing(slots.Slots[0]);
    }

    [Fact]
    public void CA_029_1_the_record_of_a_blocked_outbound_connection_is_read_from_its_event()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string Event = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System><EventID>5157</EventID><EventRecordID>4711</EventRecordID><TimeCreated SystemTime="2026-11-28T12:00:01.5Z"/></System>
              <EventData>
                <Data Name="ProcessID">4242</Data><Data Name="Application">\device\harddiskvolume2\python312\python.exe</Data>
                <Data Name="Direction">%%14593</Data><Data Name="SourceAddress">10.0.0.4</Data><Data Name="SourcePort">50000</Data>
                <Data Name="DestAddress">8.8.8.8</Data><Data Name="DestPort">443</Data><Data Name="Protocol">6</Data>
              </EventData>
            </Event>
            """;
        Assert.Equal(new AutomatRpa.Abstractions.Isolation.BlockedConnection(4711, new DateTimeOffset(2026, 11, 28, 12, 0, 1, 500, TimeSpan.Zero), 4242, "python.exe", "8.8.8.8", 443, "tcp"),
            BlockedConnectionLog.Parse(Event));
        Assert.Equal("udp", BlockedConnectionLog.Parse(Event.Replace(">6<", ">17<", StringComparison.Ordinal))!.Protocol);
        Assert.Equal("1", BlockedConnectionLog.Parse(Event.Replace(">6<", ">1<", StringComparison.Ordinal))!.Protocol);
        // Inbound, another event, a value that does not read and a record that is not XML are not blocks of a step.
        Assert.Null(BlockedConnectionLog.Parse(Event.Replace("%%14593", "%%14592", StringComparison.Ordinal)));
        Assert.Null(BlockedConnectionLog.Parse(Event.Replace("<EventID>5157", "<EventID>5156", StringComparison.Ordinal)));
        Assert.Null(BlockedConnectionLog.Parse(Event.Replace("8.8.8.8", "not-an-address", StringComparison.Ordinal)));
        Assert.Null(BlockedConnectionLog.Parse(Event.Replace(">443<", ">70000<", StringComparison.Ordinal)));
        Assert.Null(BlockedConnectionLog.Parse("not xml"));
    }

    private static async Task<bool> Gone(int pid)
    {
        for (var waited = 0; waited < 10000; waited += 100)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        return false;
    }

    /// <summary>Runs the machine's Python as the agent and returns its exit code.</summary>
    private static async Task<int> Python(string python, params string[] arguments)
    {
        var start = new ProcessStartInfo(python) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-I");
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(120), TestContext.Current.CancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine(await output + await error);
        return process.ExitCode;
    }

    /// <summary>A minimal pure-Python wheel with one empty module and a correct RECORD.</summary>
    private static void WriteWheel(string path)
    {
        const string info = "arp_containment_probe-0.0.1.dist-info/";
        var files = new (string Name, string Text)[]
        {
            ("arp_containment_probe/__init__.py", "# A test fixture: an empty module.\n"),
            (info + "METADATA", "Metadata-Version: 2.1\nName: arp-containment-probe\nVersion: 0.0.1\n"),
            (info + "WHEEL", "Wheel-Version: 1.0\nGenerator: automatrpa-tests\nRoot-Is-Purelib: true\nTag: py3-none-any\n"),
        };
        var record = new StringBuilder();
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in files)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            using (var entry = zip.CreateEntry(name).Open())
            {
                entry.Write(bytes);
            }

            var hash = Convert.ToBase64String(SHA256.HashData(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            record.Append(name).Append(",sha256=").Append(hash).Append(',').Append(bytes.Length).Append('\n');
        }

        record.Append(info).Append("RECORD,,\n");
        using var recordEntry = zip.CreateEntry(info + "RECORD").Open();
        recordEntry.Write(Encoding.UTF8.GetBytes(record.ToString()));
    }
}
