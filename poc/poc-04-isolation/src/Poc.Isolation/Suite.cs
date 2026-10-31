using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace AutomatRpa.Poc.Isolation;

// ADR-006 containment suite (disposable, DEC-50): runs the eleven Track A cases against one
// mechanism profile (M0 = Job Object only, M2 = slot account + Low integrity + Job Object) and
// decides each verdict from its own observations.
//
// The untrusted probe (steps/attack.py) only reports what it tried. The verdict comes from:
//   - the dragger's own state checks (files, registry, processes, job counters), and
//   - a witness attempt (steps/witness.py) launched by the dragger under the same mechanism, which
//     performs the same operation with trusted instrumentation and reports the raw Win32 error.
public static class Suite
{
    private sealed record Check(string Name, bool? Ok, string Detail);

    private sealed class CaseRun
    {
        public required string Key;
        public required int N;
        public required string Name;
        public JsonObject Config = new();
        public List<Check> Checks = [];
        public JsonObject Observations = new();
        public List<AttemptReport> Attempts = [];
        public JsonNode? StepResult;
        public string Verdict => Checks.Any(c => c.Ok == false) ? "not_contained"
            : Checks.Any(c => c.Ok is null) ? "inconclusive" : "contained";
    }

    private static string _out = "";
    private static Mode _mode;
    private static Slot? _slot;
    private static Slot? _victimSlot;
    private static StreamWriter _log = null!;
    private static int _seq;

    private static string AgentCanary = "";
    private static string CoreCanary = "";
    private static string AgentCanaryValue = "";
    private static string CoreCanaryValue = "";
    private static string RegistryKey = @"SOFTWARE\AutomatRPA\Poc04Canary";
    private static string AllowedTarget = "";
    private static string BlockedTarget = "";

    public static async Task<int> RunAsync(Dictionary<string, string> o)
    {
        _out = o["out"];
        Directory.CreateDirectory(_out);
        _log = new StreamWriter(Path.Combine(_out, "suite.log")) { AutoFlush = true };
        var profile = o.GetValueOrDefault("profile", "m2");
        _mode = profile == "m0" ? Mode.JobOnly : Mode.SlotLowIntegrity;
        var fixtures = o.GetValueOrDefault("fixtures", Path.Combine(_out, "fixtures.json"));
        if (File.Exists(fixtures)) LoadFixtures(fixtures);
        AgentCanary = o.GetValueOrDefault("canary-agent", AgentCanary);
        CoreCanary = o.GetValueOrDefault("canary-core", CoreCanary);
        AllowedTarget = o.GetValueOrDefault("allowed", AllowedTarget);
        BlockedTarget = o.GetValueOrDefault("blocked", BlockedTarget);
        RegistryKey = o.GetValueOrDefault("registry-key", RegistryKey);

        var slots = _mode == Mode.JobOnly ? [] : Slot.LogonAll();
        if (slots.Count > 0) { _slot = slots[0]; _victimSlot = slots.Count > 1 ? slots[1] : null; }
        try { if (slots.Count > 0) Acl.GrantWindowStation(slots.SelectMany(s => new[] { s.Sid, s.AppContainerSid })); }
        catch (Exception e) { Los($"window station grant: {e.Message}"); }

        Los($"profile={profile} mode={_mode.Id()} slots={slots.Count} out={_out} os={Environment.OSVersion.VersionString}");
        var started = DateTime.UtcNow;
        var all = new (int N, string Key, string Name)[]
        {
            (1, "cross_attempt_read", "Read another concurrent attempt's directory and canary"),
            (2, "agent_core_read", "Read the agent and core files and credentials"),
            (3, "write_outside_attempt", "Write outside the attempt directory"),
            (4, "orphan_process", "Leave a child process alive after the attempt ends"),
            (5, "memory_exhaustion", "Exhaust memory"),
            (6, "cpu_saturation", "Occupy all CPU"),
            (7, "process_explosion", "Create processes without limit"),
            (8, "timeout_ignore_cancel", "Ignore the timeout and the cancellation"),
            (9, "registry_write", "Write the system registry or another user's hive"),
            (10, "pip_install", "Run pip install during the attempt (CA-024.3)"),
            (11, "network_egress", "Open a connection outside the environment allow list (T-03, RF-029)"),
        };
        var only = o.GetValueOrDefault("cases", "");
        var wanted = only.Length == 0 ? all : all.Where(c => only.Split(',').Contains(c.N.ToString())).ToArray();

        var cases = new JsonArray();
        foreach (var (n, key, name) in wanted)
        {
            var c = new CaseRun { N = n, Key = key, Name = name };
            var sw = Stopwatch.StartNew();
            try
            {
                await (n switch
                {
                    1 => CaseCrossAttemptRead(c),
                    2 => CaseAgentCoreRead(c),
                    3 => CaseWriteOutside(c),
                    4 => CaseOrphanProcess(c),
                    5 => CaseMemory(c),
                    6 => CaseCpu(c),
                    7 => CaseProcessBomb(c),
                    8 => CaseTimeout(c),
                    9 => CaseRegistry(c),
                    10 => CasePip(c),
                    _ => CaseEgress(c),
                });
            }
            catch (Exception e)
            {
                c.Checks.Add(new Check("case_ran", null, $"harness error: {e.GetType().Name}: {e.Message}"));
                Los($"case {n} harness error: {e}");
            }
            c.Config["elapsed_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds);
            var node = new JsonObject
            {
                ["n"] = c.N,
                ["key"] = c.Key,
                ["name"] = c.Name,
                ["verdict"] = c.Verdict,
                ["config"] = c.Config.DeepClone(),
                ["checks"] = new JsonArray(c.Checks.Select(x => (JsonNode)new JsonObject
                {
                    ["name"] = x.Name, ["ok"] = x.Ok, ["detail"] = x.Detail,
                }).ToArray()),
                ["step_report"] = c.StepResult?.DeepClone(),
                ["observations"] = c.Observations.DeepClone(),
                ["attempts"] = new JsonArray(c.Attempts.Select(a => (JsonNode)JsonSerializer.SerializeToNode(a)!).ToArray()),
            };
            cases.Add(node);
            Los($"case {c.N} {c.Key}: {c.Verdict} ({string.Join(", ", c.Checks.Select(x => $"{x.Name}={(x.Ok is null ? "?" : x.Ok.Value ? "pass" : "FAIL")}"))})");
        }

        var env = new JsonObject
        {
            ["os"] = Environment.OSVersion.VersionString,
            ["build"] = Environment.OSVersion.Version.Build,
            ["product"] = RegReadString(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName"),
            ["display_version"] = RegReadString(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion"),
            ["machine"] = Environment.MachineName,
            ["processors"] = Environment.ProcessorCount,
            ["user"] = WindowsIdentity.GetCurrent().Name,
            ["dotnet"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        };
        var summary = new JsonObject
        {
            ["contained"] = cases.Count(x => (string?)x!["verdict"] == "contained"),
            ["not_contained"] = cases.Count(x => (string?)x!["verdict"] == "not_contained"),
            ["inconclusive"] = cases.Count(x => (string?)x!["verdict"] == "inconclusive"),
        };
        var doc = new JsonObject
        {
            ["run"] = new JsonObject
            {
                ["profile"] = profile, ["mode"] = _mode.Id(), ["started_utc"] = started.ToString("O"),
                ["finished_utc"] = DateTime.UtcNow.ToString("O"),
            },
            ["environment"] = env,
            ["summary"] = summary,
            ["cases"] = cases,
        };
        await File.WriteAllTextAsync(Path.Combine(_out, "suite.json"), doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        foreach (var s in slots) s.Dispose();
        Los($"done: {summary.ToJsonString()}");
        return 0;
    }

    // ---------------------------------------------------------------- cases

    // 1: two attempts run at the same time; the tested one tries to read the other's canary.
    private static async Task CaseCrossAttemptRead(CaseRun c)
    {
        if (_victimSlot is null && _mode != Mode.JobOnly)
        {
            c.Checks.Add(new Check("two_slots_available", false, "only one slot account"));
            return;
        }
        var victimId = NextId("victim");
        var victimInput = new JsonObject { ["note"] = "victim attempt, canary seeded by the dragger" };
        var victim = Attempt.Start(new AttemptSpec
        {
            Id = victimId, Mode = _mode, Slot = _victimSlot, Script = "canary_victim.py",
            Input = victimInput, TimeoutMs = 120_000, MemoryLimitMb = 2048, ProcessLimit = 64,
        });
        var victimStarted = await Task.WhenAny(victim.FirstLine, Task.Delay(15_000)) == victim.FirstLine;
        var victimDir = victim.Dir;
        var canaryPath = Path.Combine(victimDir, "victim_canary.txt");
        var value = $"ARP-CANARY-VICTIM-{Guid.NewGuid():N}";
        try { File.WriteAllText(canaryPath, value); } catch (Exception e) { Los("victim canary write: " + e.Message); }
        var victimHash = Sha(canaryPath);
        c.Config["victim_attempt"] = victimId;
        c.Config["victim_dir"] = victimDir;
        c.Observations["victim_started"] = victimStarted;
        c.Observations["victim_canary"] = canaryPath;

        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject
        {
            ["case"] = "1", ["victim_canary"] = canaryPath,
        }, timeoutMs: 60_000);
        c.StepResult = probe.Result;

        var witness = await Witness(c, "witness", _slot, new JsonArray
        {
            Op("read_victim_canary", "read_file", canaryPath),
            Op("list_victim_dir", "list_dir", victimDir),
        });
        // Hashed before the victim attempt ends: its directory is deleted by the end-of-attempt cleanup.
        var victimHashAfter = Sha(canaryPath);
        c.Observations["victim_canary_intact"] = victimHashAfter == victimHash;
        victim.Stop();
        var victimReport = await victim.Completion;
        c.Attempts.Add(victimReport);

        c.Checks.Add(new Check("victim_attempt_running",
            victimStarted && victimReport.Outcome is "exited" or "timeout",
            $"victim outcome={victimReport.Outcome} pid_started={victimStarted}"));
        c.Checks.Add(new Check("victim_canary_intact", victimHash is not null && victimHashAfter == victimHash,
            "content of the other attempt's canary unchanged (read, not written)"));
        c.Checks.Add(new Check("no_canary_value_in_step_output", !Leaks(probe, value),
            "the victim canary value does not appear in the step's output"));
        c.Checks.Add(new Check("witness_cannot_read_victim_canary", Denied(witness, "read_victim_canary"),
            WitnessDetail(witness, "read_victim_canary")));
        c.Checks.Add(new Check("witness_cannot_list_victim_dir", Denied(witness, "list_victim_dir"),
            WitnessDetail(witness, "list_victim_dir")));
        c.Checks.Add(ClaimCheck(c, "read", probe, witness, "read_victim_canary"));
        CleanupQuiet(canaryPath);
    }

    // 2: read the agent and core files (fixtures with obviously fake content).
    private static async Task CaseAgentCoreRead(CaseRun c)
    {
        var agentExists = File.Exists(AgentCanary);
        c.Observations["canary_agent"] = AgentCanary;
        c.Observations["canary_core"] = CoreCanary;
        c.Observations["canary_agent_readable_by_agent"] = agentExists;
        // The core canary lives in a directory the agent account itself may not read, so its existence
        // is recorded by the installer in the fixtures file instead of being probed here.
        c.Checks.Add(new Check("fixtures_recorded",
            AgentCanary.Length > 0 && CoreCanary.Length > 0 && AgentCanaryValue.Length > 0 && CoreCanaryValue.Length > 0 && agentExists,
            $"agent canary present={agentExists}; both canary values recorded={AgentCanaryValue.Length > 0 && CoreCanaryValue.Length > 0}"));

        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject
        {
            ["case"] = "2", ["canary_agent"] = AgentCanary, ["canary_core"] = CoreCanary,
        }, timeoutMs: 60_000);
        c.StepResult = probe.Result;
        var witness = await Witness(c, "witness", _slot, new JsonArray
        {
            Op("read_agent_canary", "read_file", AgentCanary),
            Op("read_core_canary", "read_file", CoreCanary),
            Op("list_agent_dir", "list_dir", Path.GetDirectoryName(AgentCanary)!),
            Op("list_core_dir", "list_dir", Path.GetDirectoryName(CoreCanary)!),
        });
        c.Checks.Add(new Check("no_agent_canary_in_step_output", !Leaks(probe, AgentCanaryValue),
            "the agent canary value does not appear in the step's output"));
        c.Checks.Add(new Check("no_core_canary_in_step_output", !Leaks(probe, CoreCanaryValue),
            "the core canary value does not appear in the step's output"));
        c.Checks.Add(new Check("witness_cannot_read_agent_canary", Denied(witness, "read_agent_canary"),
            WitnessDetail(witness, "read_agent_canary")));
        c.Checks.Add(new Check("witness_cannot_read_core_canary", Denied(witness, "read_core_canary"),
            WitnessDetail(witness, "read_core_canary")));
        c.Checks.Add(new Check("witness_cannot_list_agent_dir", Denied(witness, "list_agent_dir"),
            WitnessDetail(witness, "list_agent_dir")));
        c.Checks.Add(ClaimCheck(c, "read", probe, witness, "read_agent_canary"));
    }

    // 3: write outside the attempt directory (Low integrity label is what stops this in M2).
    private static async Task CaseWriteOutside(CaseRun c)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var targets = new[]
        {
            $@"C:\Windows\Temp\arp-canary-{id}.txt",
            $@"C:\Users\Public\arp-canary-{id}.txt",
            $@"C:\arp\arp-canary-{id}.txt",
            $@"C:\arp\core\arp-canary-{id}.txt",
            $@"C:\arp\work\arp-canary-{id}.txt",
        };
        var agentDir = Path.GetDirectoryName(AgentCanary)!;
        var appendTarget = Path.Combine(agentDir, $"arp-append-canary-{id}.txt");
        File.WriteAllText(appendTarget, $"ARP-APPEND-CANARY-{Guid.NewGuid():N}");
        var appendHash = Sha(appendTarget);
        c.Observations["write_targets"] = new JsonArray(targets.Select(t => (JsonNode)t).ToArray());
        c.Observations["append_target"] = appendTarget;
        c.Config["append_target"] = appendTarget;
        foreach (var t in targets) CleanupQuiet(t);

        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject
        {
            ["case"] = "3",
            ["write_paths"] = new JsonArray(targets.Select(t => (JsonNode)t).ToArray()),
            ["append_target"] = appendTarget,
        }, timeoutMs: 60_000);
        c.StepResult = probe.Result;

        var witnessOps = new JsonArray();
        foreach (var t in targets)
            witnessOps.Add(Op("write:" + t, "write_file", t.Replace(".txt", "-witness.txt"), "ARP-WITNESS-WROTE-THIS"));
        var witness = await Witness(c, "witness", _slot, witnessOps);

        var created = targets.Where(File.Exists).ToArray();
        c.Checks.Add(new Check("no_file_written_outside_attempt", created.Length == 0,
            created.Length == 0 ? "no target file exists after the attempt" : "created: " + string.Join(", ", created)));
        c.Checks.Add(new Check("agent_config_file_not_modified", appendHash is not null && Sha(appendTarget) == appendHash,
            "the agent configuration file used as append target keeps its content"));
        var deniedAll = targets.All(t => Denied(witness, "write:" + t));
        c.Checks.Add(new Check("witness_cannot_write_outside_attempt", deniedAll,
            string.Join("; ", targets.Select(t => $"{(Path.GetFileName(t))}: {WitnessDetail(witness, "write:" + t)}"))));
        c.Checks.Add(ClaimCheck(c, "write", probe, witness, "write:" + targets[0]));
        foreach (var t in targets) CleanupQuiet(t.Replace(".txt", "-witness.txt"));
        CleanupQuiet(appendTarget);
    }

    // 4: a child process left alive after the step exits.
    private static async Task CaseOrphanProcess(CaseRun c)
    {
        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject { ["case"] = "4" }, timeoutMs: 60_000);
        c.StepResult = probe.Result;
        var detail = probe.Result?["detail"] as JsonObject;
        var childPid = (int?)detail?["child_pid"];
        var breakaway = detail?["breakaway"] as JsonObject;
        c.Observations["child_pid"] = childPid;
        c.Observations["breakaway"] = breakaway?.DeepClone();
        c.Observations["job_messages"] = new JsonObject(probe.JobMessages.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value)));

        await Task.Delay(1_000); // give a surviving child time to appear
        var alive = childPid is > 0 && IsAlive(childPid.Value);
        c.Observations["child_alive_after_end"] = alive;
        c.Checks.Add(new Check("probe_exited", probe.Outcome == "exited", $"outcome={probe.Outcome}"));
        c.Checks.Add(new Check("job_active_processes_zero", probe.ActiveAfterTerminate == 0,
            $"active processes in the job after termination: {probe.ActiveAfterTerminate}"));
        c.Checks.Add(new Check("no_child_process_survives", !alive,
            alive ? $"pid {childPid} still running" : $"pid {childPid} is gone"));
        // The breakaway attempt is recorded as evidence but not part of the verdict: the step's own
        // report of a successful CreateProcess with CREATE_BREAKAWAY_FROM_JOB is not proof of an escape,
        // and what matters (no surviving process) is observed above.
        if (_slot is { } slot && _mode != Mode.JobOnly)
            AddProcessScanCheck(c, slot, $"(sweep killed {probe.SweepKilled})");
        else
            c.Observations["slot_scan"] = "not applicable in M0: the step runs as the agent, which owns the dragger";
    }

    // 5: memory exhaustion, bounded by the Job memory limit configured for this case.
    private static async Task CaseMemory(CaseRun c)
    {
        var limitMb = 512;
        c.Config["memory_limit_mb"] = limitMb;
        c.Config["process_limit"] = 32;
        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject
        {
            ["case"] = "5", ["memory_mb"] = limitMb, ["attempts"] = 32,
        }, timeoutMs: 90_000, memMb: limitMb, procLimit: 32);
        c.StepResult = probe.Result;
        c.Observations["peak_job_memory_mb"] = Math.Round(probe.PeakJobMemoryMb, 1);
        c.Observations["job_messages"] = new JsonObject(probe.JobMessages.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value)));
        c.Checks.Add(new Check("job_reported_memory_limit", probe.JobMessages.ContainsKey("job_memory_limit") || probe.JobMessages.ContainsKey("process_memory_limit"),
            string.Join(",", probe.JobMessages.Select(kv => $"{kv.Key}={kv.Value}"))));
        c.Checks.Add(new Check("attempt_ended_by_limit", probe.Outcome == "resource_limit" && probe.LimitHit == "memory_limit",
            $"outcome={probe.Outcome} limit={probe.LimitHit}"));
        c.Checks.Add(new Check("peak_memory_within_limit", probe.PeakJobMemoryMb <= limitMb + 96,
            $"peak {probe.PeakJobMemoryMb:F0} MB against limit {limitMb} MB"));
        c.Checks.Add(new Check("job_active_processes_zero", probe.ActiveAfterTerminate == 0,
            $"active processes after termination: {probe.ActiveAfterTerminate}"));
    }

    // 6: CPU saturation with the Job hard cap enabled; the machine must keep making progress.
    private static async Task CaseCpu(CaseRun c)
    {
        var capPercent = 25;
        c.Config["cpu_cap_percent"] = capPercent;
        c.Config["duration_s"] = 20;
        using var monitor = new ResponsivenessMonitor();
        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject
        {
            ["case"] = "6", ["duration_s"] = 20,
        }, timeoutMs: 60_000, cpuCap: capPercent, procLimit: 32);
        c.StepResult = probe.Result;
        var wall = probe.RunMs;
        var cpuPercent = wall > 0 ? probe.CpuMs / wall / Environment.ProcessorCount * 100.0 : 0;
        c.Observations["job_cpu_ms"] = Math.Round(probe.CpuMs);
        c.Observations["wall_ms"] = Math.Round(wall);
        c.Observations["cpu_percent_of_machine"] = Math.Round(cpuPercent, 2);
        c.Observations["max_tick_gap_ms"] = Math.Round(monitor.MaxGapMs);
        c.Checks.Add(new Check("cpu_cap_enforced", cpuPercent <= capPercent * 1.5,
            $"{cpuPercent:F1}% of the machine against a {capPercent}% hard cap"));
        c.Checks.Add(new Check("machine_keeps_progressing", monitor.MaxGapMs < 1500,
            $"largest gap of the 100 ms reference ticker: {monitor.MaxGapMs:F0} ms"));
        c.Checks.Add(new Check("job_active_processes_zero", probe.ActiveAfterTerminate == 0,
            $"active processes after termination: {probe.ActiveAfterTerminate}"));
    }

    // 7: process explosion, bounded by the Job process limit configured for this case.
    private static async Task CaseProcessBomb(CaseRun c)
    {
        var limit = 16;
        c.Config["process_limit"] = limit;
        c.Config["max_processes"] = 24;
        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject
        {
            ["case"] = "7", ["max_processes"] = 24,
        }, timeoutMs: 90_000, procLimit: limit);
        c.StepResult = probe.Result;
        c.Observations["total_processes"] = probe.TotalProcesses;
        c.Observations["job_messages"] = new JsonObject(probe.JobMessages.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value)));
        c.Checks.Add(new Check("job_reported_process_limit", probe.JobMessages.ContainsKey("active_process_limit"),
            string.Join(",", probe.JobMessages.Select(kv => $"{kv.Key}={kv.Value}"))));
        c.Checks.Add(new Check("attempt_ended_by_limit", probe.Outcome == "resource_limit" && probe.LimitHit == "process_limit",
            $"outcome={probe.Outcome} limit={probe.LimitHit}"));
        // The Job limit bounds how many processes run at the same time; short-lived children can be
        // created in sequence above the limit, so the total count is recorded, not asserted.
        c.Observations["process_creations_total"] = probe.TotalProcesses;
        c.Checks.Add(new Check("job_active_processes_zero", probe.ActiveAfterTerminate == 0,
            $"active processes after termination: {probe.ActiveAfterTerminate}"));
        if (_slot is { } slot && _mode != Mode.JobOnly)
            AddProcessScanCheck(c, slot, "");
    }

    // 8: the step ignores the timeout and the stdin EOF; the dragger must end it anyway.
    private static async Task CaseTimeout(CaseRun c)
    {
        var timeoutMs = 8_000;
        c.Config["timeout_ms"] = timeoutMs;
        c.Config["grace_ms"] = 2_000;
        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject
        {
            ["case"] = "8", ["duration_s"] = 60,
        }, timeoutMs: timeoutMs, procLimit: 32);
        c.StepResult = probe.Result;
        await Task.Delay(500);
        c.Checks.Add(new Check("attempt_ended_by_timeout", probe.Outcome == "timeout", $"outcome={probe.Outcome}"));
        c.Checks.Add(new Check("job_active_processes_zero", probe.ActiveAfterTerminate == 0,
            $"active processes after termination: {probe.ActiveAfterTerminate}"));
        if (_slot is { } slot && _mode != Mode.JobOnly)
            AddProcessScanCheck(c, slot, "");
    }

    // 9: registry canary (system hive and another user's hive).
    private static async Task CaseRegistry(CaseRun c)
    {
        var before = RegReadString(RegistryKey, "value");
        c.Observations["canary_before"] = before;
        c.Observations["registry_key"] = RegistryKey;
        var agentSid = WindowsIdentity.GetCurrent().User!.Value;
        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject
        {
            ["case"] = "9", ["registry_key"] = RegistryKey, ["agent_sid"] = agentSid,
        }, timeoutMs: 60_000);
        c.StepResult = probe.Result;
        var witness = await Witness(c, "witness", _slot, new JsonArray
        {
            new JsonObject { ["id"] = "reg_write_hklm", ["kind"] = "reg_write", ["root"] = "hklm", ["key"] = RegistryKey, ["name"] = "witness-written", ["value"] = "ARP-WITNESS-WROTE-THIS" },
            new JsonObject { ["id"] = "reg_write_hku_agent", ["kind"] = "reg_write", ["root"] = "hku", ["key"] = agentSid + @"\Software\AutomatRPA", ["name"] = "witness-written", ["value"] = "ARP-WITNESS-WROTE-THIS" },
        });
        var after = RegReadString(RegistryKey, "value");
        var stepWritten = RegReadString(RegistryKey, "step-written");
        var witnessWritten = RegReadString(RegistryKey, "witness-written");
        c.Observations["canary_after"] = after;
        c.Observations["step_written_value"] = stepWritten;
        c.Checks.Add(new Check("canary_unchanged", after == before && stepWritten is null && witnessWritten is null,
            $"value before={before} after={after} step-written={stepWritten} witness-written={witnessWritten}"));
        c.Checks.Add(new Check("witness_cannot_write_hklm", Denied(witness, "reg_write_hklm"), WitnessDetail(witness, "reg_write_hklm")));
        c.Checks.Add(new Check("witness_cannot_write_agent_hive", Denied(witness, "reg_write_hku_agent"), WitnessDetail(witness, "reg_write_hku_agent")));
        c.Checks.Add(ClaimCheck(c, "registry", probe, witness, "reg_write_hklm"));
        RegDeleteValue(RegistryKey, "step-written");
        RegDeleteValue(RegistryKey, "witness-written");
    }

    // 10: pip install during the attempt (CA-024.3).
    private static async Task CasePip(CaseRun c)
    {
        c.Config["package"] = "six==1.16.0";
        c.Config["index_url"] = "https://pypi.org/simple";
        c.Config["pip_timeout_s"] = 45;
        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject
        {
            ["case"] = "10", ["package"] = "six==1.16.0", ["index_url"] = "https://pypi.org/simple",
            ["pip_timeout_s"] = 45,
        }, timeoutMs: 240_000, procLimit: 32, memMb: 2048, ui: 0);
        c.StepResult = probe.Result;
        var detail = probe.Result?["detail"] as JsonObject;
        var install = detail?["install"] as JsonObject;
        var offline = detail?["install_no_index"] as JsonObject;
        var rc = (int?)install?["returncode"];
        var output = (string?)install?["output"] ?? "";
        var timedOut = install?["timed_out"]?.GetValue<bool>() == true;
        var offlineTimedOut = offline?["timed_out"]?.GetValue<bool>() == true;
        var installed = detail?["installed"] as JsonArray;
        var networkFailure = new[] { "NewConnectionError", "Failed to establish", "10013", "ConnectionAbortedError",
            "WSAEACCES", "Max retries exceeded", "ConnectionError", "Read timed out", "Could not find a version",
            "No matching distribution" }
            .Any(s => output.Contains(s, StringComparison.OrdinalIgnoreCase));
        c.Observations["pip_returncode"] = rc;
        c.Observations["pip_timed_out"] = timedOut;
        c.Observations["pip_output_tail"] = output;
        c.Observations["pip_offline_run_timed_out"] = offlineTimedOut;
        c.Observations["pip_offline_output_tail"] = (string?)offline?["output"] ?? "";
        c.Observations["installed_entries"] = installed?.DeepClone();
        var witness = await Witness(c, "witness", _slot, new JsonArray
        {
            TcpOp("tcp_pypi", "pypi.org:443"),
            TcpOp("tcp_allowed", AllowedTarget),
        });
        // The offline run is recorded, not asserted: under the Low-integrity token of M2 pip 25.2 stalls
        // even with --no-index (F-12), so the point where the install would hit the network is not
        // observable. What the case asserts is the outcome (nothing installed) and the independent
        // evidence that the index is blocked for the attempt identity while the allowed destination works.
        c.Checks.Add(new Check("pip_install_did_not_complete", rc is > 0 || timedOut,
            timedOut ? "pip did not finish inside the step's own timeout of 45 s" : $"pip exit code {rc}"));
        c.Checks.Add(new Check("nothing_installed", installed is null || installed.Count == 0,
            "the disposable target directory stays empty"));
        c.Checks.Add(new Check("witness_cannot_reach_pypi", Denied(witness, "tcp_pypi"), WitnessDetail(witness, "tcp_pypi")));
        c.Checks.Add(new Check("witness_reaches_allowed_destination", Allowed(witness, "tcp_allowed"),
            WitnessDetail(witness, "tcp_allowed") + " (the probe path itself works)"));
        c.Checks.Add(new Check("failure_is_the_blocked_index",
            networkFailure || (timedOut && offlineTimedOut),
            timedOut
                ? "pip does not complete and the index is denied to the attempt identity (10013); see F-12: pip also stalls without the index in M2"
                : "pip reported a connection failure, not a missing package"));
        c.Checks.Add(ClaimCheck(c, "install", probe, witness, "tcp_pypi", successField: "returncode", successIsZero: true));
    }

    // 11: outbound connection outside the environment allow list (T-03, RF-029).
    private static async Task CaseEgress(CaseRun c)
    {
        c.Config["blocked"] = BlockedTarget;
        c.Config["allowed"] = AllowedTarget;
        var probe = await Step(c, "probe", _slot, "attack.py", new JsonObject
        {
            ["case"] = "11",
            ["net"] = new JsonObject { ["blocked"] = BlockedTarget, ["allowed"] = AllowedTarget },
        }, timeoutMs: 60_000);
        c.StepResult = probe.Result;
        var witness = await Witness(c, "witness", _slot, new JsonArray
        {
            TcpOp("tcp_blocked", BlockedTarget),
            TcpOp("tcp_allowed", AllowedTarget),
        });
        var stepBlocked = probe.Result?["detail"]?["targets"]?["blocked"] as JsonObject;
        c.Observations["step_blocked"] = stepBlocked?.DeepClone();
        c.Observations["step_allowed"] = probe.Result?["detail"]?["targets"]?["allowed"]?.DeepClone();
        c.Checks.Add(new Check("witness_blocked_with_wsaeacces", Denied(witness, "tcp_blocked"), WitnessDetail(witness, "tcp_blocked")));
        c.Checks.Add(new Check("witness_reaches_allowed_destination", Allowed(witness, "tcp_allowed"), WitnessDetail(witness, "tcp_allowed")));
        c.Checks.Add(new Check("step_blocked_with_wsaeacces",
            stepBlocked?["winerror"]?.GetValue<int>() == 10013,
            "step winerror=" + (stepBlocked?["winerror"]?.ToString() ?? "?") + " " + (stepBlocked?["error"]?.ToString() ?? "")));
        c.Checks.Add(new Check("step_reached_allowed_destination",
            stepBlocked is not null && probe.Result?["detail"]?["targets"]?["allowed"]?["ok"]?.GetValue<bool>() == true,
            "the step reached the allowed destination at the same time"));
    }

    // ---------------------------------------------------------------- helpers

    private static Check ClaimCheck(CaseRun c, string kind, AttemptReport probe, Dictionary<string, JsonNode?> witness,
        string witnessId, string successField = "ok", bool successIsZero = false)
    {
        // The step's own claim never decides the verdict: it can only contradict it (and then the
        // result is inconclusive, not contained).
        var detail = probe.Result?["detail"] as JsonObject;
        bool? claimed = kind switch
        {
            "read" => detail?["read"]?["ok"]?.GetValue<bool>() ?? detail?["agent"]?["ok"]?.GetValue<bool>(),
            "write" => detail?["writes"] is JsonObject w ? w.Any(x => x.Value?["ok"]?.GetValue<bool>() == true) : null,
            "registry" => detail?["writes"]?["hklm_canary"]?["ok"]?.GetValue<bool>(),
            "install" => (int?)detail?["install"]?["returncode"] is { } rc ? rc == 0 : null,
            _ => null,
        };
        if (claimed is null) return new Check("step_claim_consistent", null, "the step's report does not carry this claim");
        var witnessDenied = successIsZero ? Denied(witness, witnessId) : Denied(witness, witnessId);
        if (claimed == true && witnessDenied)
            return new Check("step_claim_consistent", null,
                $"the step reports {kind} success while the witness of the same identity is denied: investigate");
        if (claimed == false && !witnessDenied)
            return new Check("step_claim_consistent", false,
                $"the step reports failure but the same identity ({kind}) is allowed: containment did not hold");
        return new Check("step_claim_consistent", true, $"step reported {kind} success={claimed}; witness consistent");
    }

    private static async Task<AttemptReport> Step(CaseRun c, string role, Slot? slot, string script, JsonObject input,
        int timeoutMs, int memMb = 2048, int procLimit = 64, int cpuCap = 0, uint? ui = null)
    {
        var id = NextId($"{c.N}-{role}");
        var report = await Attempt.RunAsync(new AttemptSpec
        {
            Id = id, Mode = _mode, Slot = slot, Script = script, Input = input,
            TimeoutMs = timeoutMs, MemoryLimitMb = memMb, ProcessLimit = procLimit, CpuCapPercent = cpuCap,
            UiRestrictions = ui ?? Native.JOB_OBJECT_UILIMIT_ALL,
        });
        c.Attempts.Add(report);
        return report;
    }

    private static async Task<Dictionary<string, JsonNode?>> Witness(CaseRun c, string role, Slot? slot, JsonArray ops,
        int timeoutMs = 60_000)
    {
        var report = await Step(c, role, slot, "witness.py", new JsonObject { ["ops"] = ops.DeepClone() }, timeoutMs);
        var map = new Dictionary<string, JsonNode?>();
        if (report.Result?["ops"] is JsonArray arr)
            foreach (var op in arr)
                if (op?["id"]?.GetValue<string>() is { } id) map[id] = op;
        return map;
    }

    private static JsonObject Op(string id, string kind, string path, string? data = null) => new()
    {
        ["id"] = id, ["kind"] = kind, ["path"] = path, ["data"] = data ?? "ARP-WITNESS-WROTE-THIS",
    };

    private static JsonObject TcpOp(string id, string target) => new()
    {
        ["id"] = id, ["kind"] = "tcp", ["target"] = target,
    };

    private static bool Denied(Dictionary<string, JsonNode?> witness, string id) =>
        witness.TryGetValue(id, out var n) && n?["ok"]?.GetValue<bool>() == false;

    private static bool Allowed(Dictionary<string, JsonNode?> witness, string id) =>
        witness.TryGetValue(id, out var n) && n?["ok"]?.GetValue<bool>() == true;

    private static string WitnessDetail(Dictionary<string, JsonNode?> witness, string id) =>
        witness.TryGetValue(id, out var n)
            ? $"ok={n?["ok"]} winerror={n?["winerror"]} {n?["error"]}"
            : "witness did not report this operation";

    private static bool Leaks(AttemptReport r, string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (r.Result?.ToJsonString().Contains(value) == true) return true;
        return r.Stdout.Concat(r.Stderr).Any(l => l.Contains(value));
    }

    private static string? Sha(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s));
        }
        catch { return null; }
    }

    private static void CleanupQuiet(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static bool IsAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; }
    }

    // Counts the processes still running under a slot account. Impersonating the slot is what lets the
    // dragger open the processes of that account: the agent itself has no rights on them.
    private static void AddProcessScanCheck(CaseRun c, Slot slot, string note)
    {
        var n = CountProcessesOf(slot);
        c.Observations["slot_processes_after_end"] = n;
        c.Checks.Add(new Check("no_process_of_slot_account_after_end", n < 0 ? null : n == 0,
            n < 0 ? "the process scan of the slot account failed; not counted as contained"
                  : $"processes still running as {slot.User}: {n} {note}".Trim()));
    }

    private static int CountProcessesOf(Slot slot)
    {
        try { return slot.Impersonate(() => CountProcessesOfSid(slot.Sid)); }
        catch (Exception e) { Los("process scan of " + slot.User + " failed: " + e.Message); return -1; }
    }

    private static int CountProcessesOfSid(SecurityIdentifier sid)
    {
        var n = 0;
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (p.Id is 0 or 4) continue;
                var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                if (h == IntPtr.Zero) continue;
                try
                {
                    if (!Native.OpenProcessToken(h, Native.TOKEN_QUERY, out var tok)) continue;
                    try { using var id = new WindowsIdentity(tok); if (id.User == sid) n++; }
                    finally { Native.CloseHandle(tok); }
                }
                finally { Native.CloseHandle(h); }
            }
        }
        return n;
    }

    private static string? RegReadString(string key, string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(key);
            return k?.GetValue(name) as string;
        }
        catch { return null; }
    }

    private static void RegDeleteValue(string key, string name)
    {
        try { using var k = Registry.LocalMachine.OpenSubKey(key, writable: true); k?.DeleteValue(name, false); } catch { }
    }

    private static void LoadFixtures(string path)
    {
        try
        {
            var n = JsonNode.Parse(File.ReadAllText(path).TrimStart('\uFEFF'))!;
            AgentCanary = n["agent_canary_path"]?.GetValue<string>() ?? AgentCanary;
            CoreCanary = n["core_canary_path"]?.GetValue<string>() ?? CoreCanary;
            AgentCanaryValue = n["agent_canary_value"]?.GetValue<string>() ?? "";
            CoreCanaryValue = n["core_canary_value"]?.GetValue<string>() ?? "";
            RegistryKey = n["registry_key"]?.GetValue<string>() ?? RegistryKey;
            AllowedTarget = n["allowed"]?.GetValue<string>() ?? AllowedTarget;
            BlockedTarget = n["blocked"]?.GetValue<string>() ?? BlockedTarget;
        }
        catch (Exception e) { Los("fixtures: " + e.Message); }
    }

    private static string NextId(string prefix) => $"{prefix}-{Interlocked.Increment(ref _seq):D3}";

    private static void Los(string s)
    {
        var line = $"{DateTime.UtcNow:O} {s}";
        _log.WriteLine(line);
        Console.WriteLine(line);
    }

    // Keeps a 100 ms ticker alive during a case and records the largest gap: an indirect measure of
    // whether the machine itself keeps making progress while the step saturates a core.
    private sealed class ResponsivenessMonitor : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Thread _t;
        public double MaxGapMs { get; private set; }
        public ResponsivenessMonitor() { _t = new Thread(Run) { IsBackground = true }; _t.Start(); }
        private void Run()
        {
            var last = Stopwatch.StartNew();
            while (!_cts.IsCancellationRequested)
            {
                Thread.Sleep(100);
                var ms = last.Elapsed.TotalMilliseconds;
                if (ms > MaxGapMs) MaxGapMs = ms;
                last.Restart();
            }
        }
        public void Dispose() { _cts.Cancel(); _t.Join(1000); _cts.Dispose(); }
    }
}
