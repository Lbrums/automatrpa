using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Automatos.Poc.Common;
using Automatos.Poc.Verifier;

namespace Automatos.Poc.Harness;

// PoC-01 Track C (capacity, RNF-014). Disposable code (DEC-50).
//
//  ramp   closed-loop load: at each level N, N workers each keep exactly one
//         run in flight (submit, wait until final, submit again). A level runs
//         a warm-up and then a measured window; the ramp stops at the first
//         saturation criterion of the PoC-01 plan.
//  burst  200 submissions of the 200 "published" flows inside one minute
//         (RNF-014 acceptance), then drain and full invariant verification.
//
// Server counters (CPU, memory, disk queue, processes, handles) come from an
// external collector CSV (Collect-Counters.ps1 / collect_counters.py), so the
// harness itself stays OS-neutral.
public sealed record LoadOptions
{
    public required string OutDir { get; init; }
    public string Mix { get; init; } = "mixed";
    public IReadOnlyList<int> Levels { get; init; } = [1, 2, 5, 10, 20, 30, 40];
    public double WarmupMinutes { get; init; } = 1;
    public double LevelMinutes { get; init; } = 15;
    public string? CountersCsv { get; init; }
    public double CpuLimitPct { get; init; } = 85;
    public double MemLimitPct { get; init; } = 90;
    public long DispatchP95LimitMs { get; init; } = 2000;
    public long ApiP95LimitMs { get; init; } = 500;
    public int Seed { get; init; } = 2026;
    public int DrainTimeoutSec { get; init; } = 900;
    public int BurstRuns { get; init; } = 200;
    public double BurstSeconds { get; init; } = 60;
}

public sealed class Load(Cluster cluster, LoadOptions o)
{
    private readonly Random _rng = new(o.Seed);
    private readonly RunWatcher _watcher = new(cluster);
    private readonly ApiProbe _api = new(cluster);
    private ProcessSampler? _procs;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _runLabel = new();

    private string Out(string name) => Path.Combine(o.OutDir, name);

    private async Task StartAsync()
    {
        Directory.CreateDirectory(o.OutDir);
        cluster.StartCore();
        await cluster.WaitReadyAsync(TimeSpan.FromSeconds(120));
        for (var i = 0; i < cluster.AgentCount; i++) cluster.StartAgent(i);
        await cluster.WaitReadyAsync(TimeSpan.FromSeconds(120), s => s.ConnectedAgents >= cluster.AgentCount);
        _procs = new ProcessSampler(cluster, Out("process-samples.csv"));
        _watcher.Start();
        _api.Start();
    }

    // Weighted choice: mixed = 50% W1, 25% W2, 25% W3 (PoC-01 plan).
    private string PickFlow()
    {
        lock (_rng)
            return o.Mix switch
            {
                "w1" or "w2" or "w3" => $"flow-{o.Mix}",
                "mixed" => _rng.NextDouble() switch { < 0.5 => "flow-w1", < 0.75 => "flow-w2", _ => "flow-w3" },
                "published" => TestFlows.PublishedNames[_rng.Next(TestFlows.PublishedNames.Count)],
                _ => throw new ArgumentException($"unknown mix '{o.Mix}' (w1, w2, w3, mixed, published)"),
            };
    }

    public async Task<int> RampAsync()
    {
        var workload = new Workload(cluster, new Random(o.Seed ^ 0x10ad));
        await StartAsync();
        var ramp = new StreamWriter(Out("ramp.csv"), append: false) { AutoFlush = true };
        await ramp.WriteLineAsync(LevelStats.Header);
        Console.WriteLine($"ramp mix={o.Mix} levels={string.Join(",", o.Levels)} warmup={o.WarmupMinutes}m measure={o.LevelMinutes}m db={cluster.Options.DbKind}");

        foreach (var level in o.Levels)
        {
            var levelStart = Clock.NowMs();
            var from = levelStart + (long)(o.WarmupMinutes * 60_000);
            var to = from + (long)(o.LevelMinutes * 60_000);
            using var stop = new CancellationTokenSource();
            var workers = Enumerable.Range(0, level).Select(w => Task.Run(() => WorkerAsync(workload, $"L{level}w{w}", stop.Token))).ToArray();
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, to - Clock.NowMs())));
            await stop.CancelAsync();
            // Workers finish the run they have in flight; levels never overlap.
            await Task.WhenAny(Task.WhenAll(workers), Task.Delay(TimeSpan.FromSeconds(o.DrainTimeoutSec)));

            var stats = await LevelStats.ComputeAsync(cluster, level, from, to, _api, o.CountersCsv, Out("process-samples.csv"));
            var reasons = stats.StopReasons(o);
            await ramp.WriteLineAsync(stats.ToCsv(string.Join(";", reasons)));
            Console.WriteLine(stats.Summary() + (reasons.Count > 0 ? $"  STOP: {string.Join(", ", reasons)}" : ""));
            if (reasons.Count > 0) break;
        }

        return await FinishAsync();
    }

    private async Task WorkerAsync(Workload workload, string id, CancellationToken stop)
    {
        var n = 0;
        while (!stop.IsCancellationRequested)
        {
            var runId = await workload.SubmitAsync($"{id}-{++n}-{Guid.NewGuid():N}", PickFlow(), Priority.Normal, CancellationToken.None);
            _runLabel[runId] = id[1..id.IndexOf('w')];
            await _watcher.WaitFinalAsync(runId);
        }
    }

    public async Task<int> BurstAsync()
    {
        var workload = new Workload(cluster, new Random(o.Seed ^ 0xb5));
        await StartAsync();
        var flows = TestFlows.PublishedNames.Take(o.BurstRuns).OrderBy(_ => _rng.Next()).ToList();
        var offsets = flows.Select(_ => (long)(_rng.NextDouble() * o.BurstSeconds * 1000)).OrderBy(x => x).ToList();
        Console.WriteLine($"burst runs={flows.Count} within {o.BurstSeconds}s, global limit {cluster.Options.GlobalLimit}");

        var t0 = Clock.NowMs();
        var peak = new PeakSampler(cluster);
        var submits = flows.Select((flow, i) => Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, t0 + offsets[i] - Clock.NowMs())));
            var sw = Stopwatch.StartNew();
            var runId = await workload.SubmitAsync($"burst-{i:000}-{Guid.NewGuid():N}", flow, Priority.Normal, CancellationToken.None);
            _runLabel[runId] = "burst";
            return (runId, flow, submitMs: sw.ElapsedMilliseconds, sentAt: Clock.NowMs());
        })).ToArray();
        var submitted = await Task.WhenAll(submits);
        var lastSubmit = Clock.NowMs();
        await Task.WhenAny(Task.WhenAll(submitted.Select(s => _watcher.WaitFinalAsync(s.runId))), Task.Delay(TimeSpan.FromSeconds(o.DrainTimeoutSec)));
        var allDone = Clock.NowMs();
        await peak.StopAsync();

        var rows = await RunRows.ReadAsync(cluster, t0 - 1, allDone + 1);
        await using (var w = new StreamWriter(Out("burst-runs.csv")))
        {
            await w.WriteLineAsync("run_id,flow,status,enqueued_at,dispatched_at,finished_at,dispatch_ms,duration_ms,submit_rpc_ms");
            foreach (var s in submitted)
            {
                var r = rows.FirstOrDefault(x => x.RunId == s.runId);
                await w.WriteLineAsync(string.Join(",", s.runId, s.flow, r?.Status, r?.EnqueuedAt, r?.DispatchedAt, r?.FinishedAt, r?.DispatchMs, r?.DurationMs, s.submitMs));
            }
        }
        var dispatch = rows.Where(r => r.DispatchMs is not null).Select(r => r.DispatchMs!.Value).ToList();
        var summary = new Dictionary<string, object?>
        {
            ["submitted"] = submitted.Length,
            ["distinct_runs"] = submitted.Select(s => s.runId).Distinct().Count(),
            ["submit_window_s"] = Math.Round((lastSubmit - t0) / 1000.0, 1),
            ["runs_final"] = rows.Count(r => RunStatus.IsFinal(r.Status)),
            ["runs_succeeded"] = rows.Count(r => r.Status == RunStatus.Succeeded),
            ["max_running"] = peak.MaxRunning,
            ["max_queued"] = peak.MaxQueued,
            ["submit_rpc_ms_p95"] = Stats.Pct(submitted.Select(s => s.submitMs).ToList(), 95),
            ["dispatch_ms_p50"] = Stats.Pct(dispatch, 50),
            ["dispatch_ms_p95"] = Stats.Pct(dispatch, 95),
            ["dispatch_ms_max"] = dispatch.Count > 0 ? dispatch.Max() : null,
            ["all_final_after_s"] = Math.Round((allDone - t0) / 1000.0, 1),
        };
        await File.WriteAllTextAsync(Out("burst-summary.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        foreach (var (k, v) in summary) Console.WriteLine($"  {k}: {v}");
        return await FinishAsync();
    }

    private async Task<int> FinishAsync()
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < o.DrainTimeoutSec && cluster.Count($"status IN ('{RunStatus.Queued}', '{RunStatus.Running}')") > 0)
            await Task.Delay(1000);
        var ledger = new LedgerReader(cluster.LedgerDir);
        var report = await cluster.WithDbAsync(db => InvariantVerifier.Verify(db, ledger.Read, InvariantVerifier.ReadJournal(cluster.JournalPath),
            new VerifyOptions { Quiesced = true, MaxAttempts = cluster.Options.MaxAttempts }), TimeSpan.FromSeconds(120));
        // One row per run; the analysis joins it with the resource figures the
        // load steps report in the agent log (attempt_finished outputs).
        var all = await RunRows.ReadAsync(cluster, 0, long.MaxValue);
        await using (var w = new StreamWriter(Out("runs.csv")))
        {
            await w.WriteLineAsync("run_id,label,flow,workload,status,enqueued_at,dispatched_at,finished_at,dispatch_ms,duration_ms,failure_category");
            foreach (var r in all)
                await w.WriteLineAsync(string.Join(",", r.RunId, _runLabel.GetValueOrDefault(r.RunId, ""), r.Flow, TestFlows.LoadKind(r.Flow),
                    r.Status, r.EnqueuedAt, r.DispatchedAt, r.FinishedAt, r.DispatchMs, r.DurationMs, r.FailureCategory));
        }
        await _api.StopAsync(Out("api-latency.csv"));
        _watcher.Stop();
        if (_procs is not null) await _procs.StopAsync();
        var line = $"final (quiesced, drained in {sw.Elapsed.TotalSeconds:F0}s): {report.Summary()}";
        await File.WriteAllTextAsync(Out("verification.txt"), line + Environment.NewLine +
            string.Join(Environment.NewLine, report.Stats.Select(kv => $"{kv.Key}: {kv.Value}")) + Environment.NewLine);
        Console.WriteLine(line);
        return report.Ok ? 0 : 1;
    }
}

// Completes one task per run when the run reaches a final state; a single
// query every 200 ms serves every worker.
public sealed class RunWatcher(Cluster cluster)
{
    private readonly Dictionary<string, TaskCompletionSource> _waiting = new();
    private readonly CancellationTokenSource _stop = new();

    public Task WaitFinalAsync(string runId)
    {
        lock (_waiting)
        {
            if (!_waiting.TryGetValue(runId, out var tcs))
                _waiting[runId] = tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return tcs.Task;
        }
    }

    public void Start() => _ = Task.Run(async () =>
    {
        while (!_stop.IsCancellationRequested)
        {
            string[] ids;
            lock (_waiting) ids = _waiting.Keys.ToArray();
            if (ids.Length > 0)
            {
                try
                {
                    var final = new List<string>();
                    foreach (var chunk in ids.Chunk(200))
                        final.AddRange(await cluster.WithDbAsync(db =>
                        {
                            using var c = db.Open();
                            var names = chunk.Select((_, i) => $"@p{i}").ToArray();
                            return c.Query(null, $"SELECT run_id, status FROM runs WHERE run_id IN ({string.Join(",", names)})",
                                    r => (Id: r.GetString(0), Status: r.GetString(1)),
                                    chunk.Select((id, i) => (names[i], (object?)id)).ToArray())
                                .Where(x => RunStatus.IsFinal(x.Status)).Select(x => x.Id).ToList();
                        }, TimeSpan.FromSeconds(30)));
                    lock (_waiting)
                        foreach (var id in final)
                            if (_waiting.Remove(id, out var tcs)) tcs.TrySetResult();
                }
                catch (Exception e) { Console.Error.WriteLine($"run watcher: {e.Message}"); }
            }
            try { await Task.Delay(200, _stop.Token); } catch (OperationCanceledException) { }
        }
    });

    public void Stop() => _stop.Cancel();
}

// Public-API read latency (RNF-014: p95 <= 500 ms). The PoC has no public
// HTTP API; the admin GetStatus call (gRPC, mTLS, one database read) stands in.
public sealed class ApiProbe(Cluster cluster)
{
    private readonly List<(long At, long Ms, bool Ok)> _samples = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public void Start() => _loop = Task.Run(async () =>
    {
        while (!_stop.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            var ok = await cluster.TryStatusAsync() is not null;
            lock (_samples) _samples.Add((Clock.NowMs(), sw.ElapsedMilliseconds, ok));
            try { await Task.Delay(1000, _stop.Token); } catch (OperationCanceledException) { }
        }
    });

    public List<(long At, long Ms, bool Ok)> Window(long from, long to)
    {
        lock (_samples) return _samples.Where(s => s.At >= from && s.At < to).ToList();
    }

    public async Task StopAsync(string csvPath)
    {
        _stop.Cancel();
        if (_loop is not null) await _loop;
        await using var w = new StreamWriter(csvPath);
        await w.WriteLineAsync("t_ms,latency_ms,ok");
        lock (_samples)
            foreach (var s in _samples) w.WriteLine($"{s.At},{s.Ms},{(s.Ok ? 1 : 0)}");
    }
}

// Core and agent process memory, handles, threads and CPU time every 5 s
// (RNF-014: core memory stable over 24 h).
public sealed class ProcessSampler
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public ProcessSampler(Cluster cluster, string csvPath)
    {
        _loop = Task.Run(async () =>
        {
            await using var w = new StreamWriter(csvPath, append: false) { AutoFlush = true };
            await w.WriteLineAsync("t_ms,process,pid,working_set_mb,private_mb,handles,threads,cpu_s");
            while (!_stop.IsCancellationRequested)
            {
                var targets = new List<(string, int?)> { ("core", cluster.CorePid) };
                for (var i = 0; i < cluster.AgentCount; i++) targets.Add((cluster.AgentId(i), cluster.AgentPid(i)));
                foreach (var (name, pid) in targets)
                {
                    if (pid is null) continue;
                    try
                    {
                        using var p = Process.GetProcessById(pid.Value);
                        await w.WriteLineAsync(string.Join(",", Clock.NowMs(), name, pid,
                            (p.WorkingSet64 / 1048576.0).ToString("F1", CultureInfo.InvariantCulture),
                            (p.PrivateMemorySize64 / 1048576.0).ToString("F1", CultureInfo.InvariantCulture),
                            p.HandleCount, p.Threads.Count, p.TotalProcessorTime.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)));
                    }
                    catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
                }
                try { await Task.Delay(5000, _stop.Token); } catch (OperationCanceledException) { }
            }
        });
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        await _loop;
    }
}

// Peak queued and running runs during a burst.
public sealed class PeakSampler
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    public long MaxRunning { get; private set; }
    public long MaxQueued { get; private set; }

    public PeakSampler(Cluster cluster)
    {
        _loop = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                MaxRunning = Math.Max(MaxRunning, cluster.Count($"status = '{RunStatus.Running}'"));
                MaxQueued = Math.Max(MaxQueued, cluster.Count($"status = '{RunStatus.Queued}'"));
                try { await Task.Delay(500, _stop.Token); } catch (OperationCanceledException) { }
            }
        });
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        await _loop;
    }
}

public sealed record RunRow(string RunId, string Flow, string Status, long EnqueuedAt, long? DispatchedAt, long? StartedAt, long? FinishedAt, string? FailureCategory)
{
    // Time a run waited for its first dispatch: with closed-loop workers and
    // a global limit equal to the level, a free slot always exists.
    public long? DispatchMs => DispatchedAt - EnqueuedAt;
    public long? DurationMs => FinishedAt - DispatchedAt;
}

public static class RunRows
{
    public static Task<List<RunRow>> ReadAsync(Cluster cluster, long from, long to) =>
        cluster.WithDbAsync(db =>
        {
            using var c = db.Open();
            return c.Query(null, """
                SELECT r.run_id, r.flow, r.status, r.enqueued_at,
                       (SELECT MIN(a.dispatched_at) FROM attempts a WHERE a.run_id = r.run_id),
                       r.started_at, r.finished_at,
                       (SELECT MAX(a.failure_category) FROM attempts a WHERE a.run_id = r.run_id)
                FROM runs r WHERE r.enqueued_at >= @a AND r.enqueued_at < @b
                """,
                r => new RunRow(r.GetString(0), r.GetString(1), r.GetString(2), r.L(3), r.NL(4), r.NL(5), r.NL(6), r.IsDBNull(7) ? null : r.GetString(7)),
                ("@a", from), ("@b", to));
        }, TimeSpan.FromSeconds(60));
}

public static class Stats
{
    public static long? Pct(IReadOnlyList<long> values, double p)
    {
        if (values.Count == 0) return null;
        var s = values.OrderBy(v => v).ToList();
        var k = (s.Count - 1) * p / 100;
        var lo = (int)Math.Floor(k);
        var hi = Math.Min(lo + 1, s.Count - 1);
        return (long)Math.Round(s[lo] + (s[hi] - s[lo]) * (k - lo));
    }
}

public sealed record LevelStats
{
    public int Level { get; init; }
    public long From { get; init; }
    public long To { get; init; }
    public int Runs { get; init; }
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public double CompletedPerMin { get; init; }
    public long? DispatchP50 { get; init; }
    public long? DispatchP95 { get; init; }
    public long? DispatchMax { get; init; }
    public long? DurationP50 { get; init; }
    public long? DurationP95 { get; init; }
    public long? ApiP50 { get; init; }
    public long? ApiP95 { get; init; }
    public int ApiErrors { get; init; }
    public double? CpuAvg { get; init; }
    public double? CpuP95 { get; init; }
    public double? MemMax { get; init; }
    public double? DiskQueueAvg { get; init; }
    public double? ProcessesMax { get; init; }
    public double? HandlesMax { get; init; }
    public double? CorePrivateMbMax { get; init; }
    public double? AgentPrivateMbMax { get; init; }
    public string FailureCategories { get; init; } = "";

    public const string Header = "level,from_utc,to_utc,runs,succeeded,failed,completed_per_min,dispatch_p50_ms,dispatch_p95_ms,dispatch_max_ms," +
        "duration_p50_ms,duration_p95_ms,api_p50_ms,api_p95_ms,api_errors,cpu_avg_pct,cpu_p95_pct,mem_max_pct,disk_queue_avg," +
        "processes_max,handles_max,core_private_mb_max,agent_private_mb_max,failure_categories,stop_reasons";

    public static async Task<LevelStats> ComputeAsync(Cluster cluster, int level, long from, long to, ApiProbe api, string? countersCsv, string processCsv)
    {
        var rows = await RunRows.ReadAsync(cluster, from, to);
        var done = rows.Where(r => r.FinishedAt is { } f && f < to + 600_000).ToList();
        var dispatch = rows.Where(r => r.DispatchMs is not null).Select(r => r.DispatchMs!.Value).ToList();
        var duration = done.Where(r => r.DurationMs is not null).Select(r => r.DurationMs!.Value).ToList();
        var apiWindow = api.Window(from, to);
        var counters = Counters.Read(countersCsv, from, to);
        var procs = ProcessRows(processCsv, from, to);
        return new LevelStats
        {
            Level = level, From = from, To = to,
            Runs = rows.Count,
            Succeeded = rows.Count(r => r.Status == RunStatus.Succeeded),
            Failed = rows.Count(r => r.Status == RunStatus.Failed),
            CompletedPerMin = Math.Round(rows.Count(r => r.FinishedAt is { } f && f >= from && f < to) / ((to - from) / 60_000.0), 2),
            DispatchP50 = Stats.Pct(dispatch, 50), DispatchP95 = Stats.Pct(dispatch, 95), DispatchMax = dispatch.Count > 0 ? dispatch.Max() : null,
            DurationP50 = Stats.Pct(duration, 50), DurationP95 = Stats.Pct(duration, 95),
            ApiP50 = Stats.Pct(apiWindow.Where(s => s.Ok).Select(s => s.Ms).ToList(), 50),
            ApiP95 = Stats.Pct(apiWindow.Select(s => s.Ms).ToList(), 95),
            ApiErrors = apiWindow.Count(s => !s.Ok),
            CpuAvg = counters.Avg("cpu_pct"), CpuP95 = counters.P95("cpu_pct"), MemMax = counters.Max("mem_used_pct"),
            DiskQueueAvg = counters.Avg("disk_queue"), ProcessesMax = counters.Max("processes"), HandlesMax = counters.Max("handles"),
            CorePrivateMbMax = procs.Where(p => p.Name == "core").Select(p => (double?)p.PrivateMb).Max(),
            AgentPrivateMbMax = procs.Where(p => p.Name != "core").Select(p => (double?)p.PrivateMb).Max(),
            FailureCategories = string.Join(";", rows.Where(r => r.Status == RunStatus.Failed).GroupBy(r => r.FailureCategory ?? "none").Select(g => $"{g.Key}:{g.Count()}")),
        };
    }

    private static List<(string Name, double PrivateMb)> ProcessRows(string path, long from, long to)
    {
        var list = new List<(string, double)>();
        if (!File.Exists(path)) return list;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(fs);
        r.ReadLine();
        while (r.ReadLine() is { } line)
        {
            var f = line.Split(',');
            if (f.Length < 5 || !long.TryParse(f[0], out var t) || t < from || t >= to) continue;
            list.Add((f[1], double.Parse(f[4], CultureInfo.InvariantCulture)));
        }
        return list;
    }

    public List<string> StopReasons(LoadOptions o)
    {
        var reasons = new List<string>();
        if (Failed > 0) reasons.Add($"failed runs ({FailureCategories})");
        if (DispatchP95 > o.DispatchP95LimitMs) reasons.Add($"dispatch p95 {DispatchP95} ms > {o.DispatchP95LimitMs}");
        if (ApiP95 > o.ApiP95LimitMs) reasons.Add($"api p95 {ApiP95} ms > {o.ApiP95LimitMs}");
        if (CpuAvg > o.CpuLimitPct) reasons.Add($"cpu avg {CpuAvg:F1}% > {o.CpuLimitPct}%");
        if (MemMax > o.MemLimitPct) reasons.Add($"memory {MemMax:F1}% > {o.MemLimitPct}%");
        return reasons;
    }

    private static string Utc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static string F(double? v) => v?.ToString("F1", CultureInfo.InvariantCulture) ?? "";

    public string ToCsv(string stopReasons) => string.Join(",",
        Level, Utc(From), Utc(To), Runs, Succeeded, Failed, CompletedPerMin.ToString(CultureInfo.InvariantCulture),
        DispatchP50, DispatchP95, DispatchMax, DurationP50, DurationP95, ApiP50, ApiP95, ApiErrors,
        F(CpuAvg), F(CpuP95), F(MemMax), F(DiskQueueAvg), F(ProcessesMax), F(HandlesMax), F(CorePrivateMbMax), F(AgentPrivateMbMax),
        $"\"{FailureCategories}\"", $"\"{stopReasons}\"");

    public string Summary() =>
        $"[level {Level}] runs={Runs} ok={Succeeded} failed={Failed} completed/min={CompletedPerMin} dispatch p95={DispatchP95}ms " +
        $"duration p50={DurationP50}ms api p95={ApiP95}ms cpu avg={F(CpuAvg)}% mem max={F(MemMax)}% core private max={F(CorePrivateMbMax)}MB";
}

// Server counters written by the external collector:
//   t_ms,cpu_pct,mem_used_pct,disk_queue,processes,handles
public sealed class Counters
{
    private readonly Dictionary<string, List<double>> _values = new();

    public static Counters Read(string? path, long from, long to)
    {
        var c = new Counters();
        if (path is null || !File.Exists(path)) return c;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(fs, Encoding.UTF8);
        var header = r.ReadLine()?.Trim('﻿').Split(',');
        if (header is null) return c;
        while (r.ReadLine() is { } line)
        {
            var f = line.Split(',');
            if (f.Length != header.Length || !long.TryParse(f[0], out var t) || t < from || t >= to) continue;
            for (var i = 1; i < f.Length; i++)
                if (double.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                {
                    if (!c._values.TryGetValue(header[i], out var list)) c._values[header[i]] = list = new List<double>();
                    list.Add(v);
                }
        }
        return c;
    }

    public double? Avg(string k) => _values.TryGetValue(k, out var l) && l.Count > 0 ? l.Average() : null;
    public double? Max(string k) => _values.TryGetValue(k, out var l) && l.Count > 0 ? l.Max() : null;

    public double? P95(string k)
    {
        if (!_values.TryGetValue(k, out var l) || l.Count == 0) return null;
        var s = l.OrderBy(v => v).ToList();
        return s[(int)Math.Min(s.Count - 1, Math.Ceiling(0.95 * s.Count) - 1)];
    }
}
