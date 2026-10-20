using System.Diagnostics;
using System.Globalization;
using Automatos.Poc.Common;
using Automatos.Poc.Verifier;

namespace Automatos.Poc.Harness;

public static class Faults
{
    public const string Core = "core_crash";
    public const string Agent = "agent_crash";
    public const string Network = "network_loss";
    public const string Database = "database_restart";
    public const string Reboot = "server_reboot";
}

public sealed record CampaignOptions
{
    public int Injections { get; init; } = 1000;
    public int Seed { get; init; }
    public IReadOnlyList<string> Faults { get; init; } = [Harness.Faults.Core, Harness.Faults.Agent, Harness.Faults.Network];
    public int IntervalMinMs { get; init; } = 2000;
    public int IntervalMaxMs { get; init; } = 6000;
    public int OutageMinMs { get; init; } = 500;
    public int OutageMaxMs { get; init; } = 15000;
    public string? DbStopCmd { get; init; }
    public string? DbStartCmd { get; init; }
    // "proxy" (single machine, not representative) or "command" (firewall).
    public string NetMode { get; init; } = "proxy";
    public string? NetDownCmd { get; init; }
    public string? NetUpCmd { get; init; }
    public required string CsvPath { get; init; }
    public int DrainTimeoutSec { get; init; } = 600;
}

public sealed record InjectionRow(int Seq, string Fault, string Target, DateTimeOffset InjectedAt, long DurationMs,
    long? ReadyMs, long? FirstProgressMs, VerifyReport Report, string Detail);

public sealed class CsvOut
{
    private readonly string _path;
    private readonly string _db;
    private readonly int _seed;

    public static readonly string Header = string.Join(",",
        new[] { "seq", "seed", "db", "fault", "target", "injected_at_utc", "duration_ms" }
            .Concat(Inv.All).Concat(["recovery_ready_ms", "recovery_first_progress_ms", "runs", "runs_final", "attempts_interrupted", "results_rejected_stale", "detail"]));

    public CsvOut(string path, string db, int seed)
    {
        _path = path;
        _db = db;
        _seed = seed;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (!File.Exists(path)) File.WriteAllText(path, Header + "\n");
    }

    public void Write(InjectionRow r)
    {
        var cells = new List<string>
        {
            r.Seq.ToString(), _seed.ToString(), _db, r.Fault, r.Target, r.InjectedAt.ToString("O", CultureInfo.InvariantCulture), r.DurationMs.ToString(),
        };
        cells.AddRange(Inv.All.Select(i => r.Report.Violations[i].Count == 0 ? "ok" : $"FAIL({r.Report.Violations[i].Count})"));
        cells.Add(r.ReadyMs?.ToString() ?? "");
        cells.Add(r.FirstProgressMs?.ToString() ?? "");
        cells.Add(r.Report.Stats.GetValueOrDefault("runs").ToString());
        cells.Add(r.Report.Stats.GetValueOrDefault("runs_final").ToString());
        cells.Add(r.Report.Stats.GetValueOrDefault("attempts_interrupted").ToString());
        cells.Add(r.Report.Stats.GetValueOrDefault("results_rejected_stale").ToString());
        var detail = r.Detail + (r.Report.Ok ? "" : " | " + string.Join(" ; ", r.Report.Violations.SelectMany(v => v.Value.Take(3))));
        cells.Add("\"" + detail.Replace("\"", "'") + "\"");
        File.AppendAllText(_path, string.Join(",", cells) + "\n");
    }
}

public sealed class Campaign(Cluster cluster, CampaignOptions o)
{
    private readonly Random _rng = new(o.Seed);
    private readonly LedgerReader _ledger = new(cluster.LedgerDir);

    public async Task<int> RunAsync()
    {
        var csv = new CsvOut(o.CsvPath, cluster.Options.DbKind, o.Seed);
        Console.WriteLine($"campaign db={cluster.Options.DbKind} seed={o.Seed} injections={o.Injections} faults={string.Join(",", o.Faults)}");
        cluster.StartCore();
        await cluster.WaitReadyAsync(TimeSpan.FromSeconds(120));
        for (var i = 0; i < cluster.AgentCount; i++) cluster.StartAgent(i);

        var workload = new Workload(cluster, new Random(o.Seed ^ 0x5eed));
        using var stop = new CancellationTokenSource();
        var load = Task.Run(() => workload.RunAsync(stop.Token));
        await Task.Delay(5000);

        var violations = 0;
        for (var seq = 1; seq <= o.Injections; seq++)
        {
            await Task.Delay(_rng.Next(o.IntervalMinMs, o.IntervalMaxMs));
            var fault = o.Faults[_rng.Next(o.Faults.Count)];
            var row = await InjectAsync(seq, fault);
            violations += row.Report.Total;
            csv.Write(row);
            Console.WriteLine($"[{seq}/{o.Injections}] {fault} {row.Target} dur={row.DurationMs}ms ready={row.ReadyMs} progress={row.FirstProgressMs} {row.Report.Summary()}");
        }

        await stop.CancelAsync();
        try { await load; } catch (OperationCanceledException) { }
        var final = await DrainAndVerifyAsync(o.DrainTimeoutSec);
        violations += final.Report.Total;
        csv.Write(final with { Seq = o.Injections + 1 });
        Console.WriteLine($"final (quiesced): {final.Report.Summary()}");
        foreach (var (k, v) in final.Report.Stats) Console.WriteLine($"  {k}: {v}");
        Console.WriteLine($"total invariant violations: {violations}");
        return violations == 0 ? 0 : 1;
    }

    public async Task<InjectionRow> DrainAndVerifyAsync(int timeoutSec)
    {
        // Make sure every component is back before draining.
        if (!cluster.CoreRunning) cluster.StartCore();
        for (var i = 0; i < cluster.AgentCount; i++)
        {
            cluster.Proxy(i)?.Unblock();
            if (!cluster.AgentRunning(i)) cluster.StartAgent(i);
        }
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < timeoutSec && cluster.Count($"status IN ('{RunStatus.Queued}', '{RunStatus.Running}')") > 0)
            await Task.Delay(1000);
        var report = await VerifyAsync(quiesced: true);
        return new InjectionRow(0, "final_quiesced", "-", DateTimeOffset.UtcNow, sw.ElapsedMilliseconds, null, null, report,
            $"drained in {sw.Elapsed.TotalSeconds:F0}s");
    }

    public Task<VerifyReport> VerifyAsync(bool quiesced) =>
        cluster.WithDbAsync(db => InvariantVerifier.Verify(db, _ledger.Read, InvariantVerifier.ReadJournal(cluster.JournalPath),
            new VerifyOptions { Quiesced = quiesced, MaxAttempts = cluster.Options.MaxAttempts }), TimeSpan.FromSeconds(60));

    public async Task<InjectionRow> InjectAsync(int seq, string fault)
    {
        var at = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();
        long? ready = null, progress = null;
        string target = "-", detail = "";
        switch (fault)
        {
            case Faults.Core:
            {
                target = "core";
                cluster.KillCore();
                var killedAt = Stopwatch.GetTimestamp();
                cluster.StartCore();
                var s = await cluster.WaitReadyAsync(TimeSpan.FromSeconds(120));
                ready = (long)Stopwatch.GetElapsedTime(killedAt).TotalMilliseconds;
                // Recovery = first accepted step result after the restart.
                try
                {
                    await cluster.WaitReadyAsync(TimeSpan.FromSeconds(120), x => x.AcceptedResultsSinceStart > 0);
                    progress = (long)Stopwatch.GetElapsedTime(killedAt).TotalMilliseconds;
                }
                catch (TimeoutException) { detail = "no progress within 120s after restart"; }
                detail += $" core_start_to_ready_ms={s.ReadyAtUnixMs - s.StartedAtUnixMs}";
                break;
            }
            case Faults.Agent:
            {
                var i = _rng.Next(cluster.AgentCount);
                target = cluster.AgentId(i);
                var down = _rng.Next(o.OutageMinMs, o.OutageMaxMs);
                cluster.KillAgent(i);
                await Task.Delay(down);
                cluster.StartAgent(i);
                detail = $"down_ms={down}";
                break;
            }
            case Faults.Network:
            {
                var i = _rng.Next(cluster.AgentCount);
                target = cluster.AgentId(i);
                var down = _rng.Next(o.OutageMinMs, o.OutageMaxMs);
                if (o.NetMode == "command")
                {
                    Shell.Run(Template(o.NetDownCmd!, i));
                    await Task.Delay(down);
                    Shell.Run(Template(o.NetUpCmd!, i));
                }
                else
                {
                    cluster.Proxy(i)!.Block();
                    await Task.Delay(down);
                    cluster.Proxy(i)!.Unblock();
                }
                detail = $"mode={o.NetMode} down_ms={down}";
                break;
            }
            case Faults.Database:
            {
                target = cluster.Options.DbKind;
                var down = _rng.Next(1000, 3000);
                Shell.Run(o.DbStopCmd ?? throw new InvalidOperationException("--db-stop-cmd required for database_restart"));
                await Task.Delay(down);
                Shell.Run(o.DbStartCmd ?? throw new InvalidOperationException("--db-start-cmd required for database_restart"));
                await cluster.WithDbAsync(db => { using var c = db.Open(); return 0; }, TimeSpan.FromSeconds(120));
                detail = $"down_ms={down}";
                break;
            }
            default:
                throw new ArgumentException($"unknown fault {fault}");
        }
        var duration = sw.ElapsedMilliseconds;
        await Task.Delay(500);
        var report = await VerifyAsync(quiesced: false);
        return new InjectionRow(seq, fault, target, at, duration, ready, progress, report, detail.Trim());
    }

    private string Template(string cmd, int agent) =>
        cmd.Replace("{agent}", cluster.AgentId(agent))
            .Replace("{port}", (cluster.Options.UseProxy ? cluster.Options.CorePort + 1 + agent : cluster.Options.CorePort).ToString())
            .Replace("{core_port}", cluster.Options.CorePort.ToString())
            .Replace("{agent_exe}", cmd.Contains("{agent_exe}") ? cluster.AgentExe(agent) : "");
}
