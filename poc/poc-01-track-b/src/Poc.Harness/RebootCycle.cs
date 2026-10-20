using System.Diagnostics;
using System.Text.Json;
using Automatos.Poc.Common;

namespace Automatos.Poc.Harness;

// Server reboot series (approved: 20 reboots per database per Windows
// version). Each invocation handles one boot: it measures recovery after the
// previous reboot, verifies the invariants, runs load for a while, records that
// a reboot is pending and triggers it. A scheduled task at system start-up
// re-invokes it (see scripts/windows/Register-RebootCycle.ps1).
// --simulate replaces the reboot with a forced kill of every component plus a
// database restart, so the logic can be exercised on Linux (not a reboot).
public sealed class RebootCycle(ClusterOptions co, CampaignOptions o, int cycles, string? rebootCmd, bool simulate)
{
    private sealed record State(int Cycle, long PendingSinceMs);

    private string StatePath => Path.Combine(co.WorkDir, "reboot-state.json");

    private State Load() => File.Exists(StatePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath))! : new State(0, 0);

    private void Save(State s)
    {
        var tmp = StatePath + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            fs.Write(JsonSerializer.SerializeToUtf8Bytes(s));
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, StatePath, overwrite: true);
    }

    public async Task<int> RunAsync()
    {
        var csv = new CsvOut(o.CsvPath, co.DbKind, o.Seed);
        var rng = new Random(o.Seed + Load().Cycle);
        while (true)
        {
            var state = Load();
            using var cluster = new Cluster(co);
            var campaign = new Campaign(cluster, o);
            var workload = new Workload(cluster, rng);
            using var stop = new CancellationTokenSource();

            var started = Stopwatch.StartNew();
            await cluster.WithDbAsync(db => { using var c = db.Open(); return 0; }, TimeSpan.FromMinutes(10));
            cluster.StartCore();
            var status = await cluster.WaitReadyAsync(TimeSpan.FromMinutes(5));
            var ready = started.ElapsedMilliseconds;
            for (var i = 0; i < cluster.AgentCount; i++) cluster.StartAgent(i);
            var load = Task.Run(() => workload.RunAsync(stop.Token));

            if (state.PendingSinceMs > 0)
            {
                long? progress = null;
                try
                {
                    await cluster.WaitReadyAsync(TimeSpan.FromMinutes(5), s => s.AcceptedResultsSinceStart > 0);
                    progress = started.ElapsedMilliseconds;
                }
                catch (TimeoutException) { }
                var report = await campaign.VerifyAsync(quiesced: false);
                var downtime = Clock.NowMs() - state.PendingSinceMs;
                csv.Write(new InjectionRow(state.Cycle, Faults.Reboot, Environment.MachineName, DateTimeOffset.FromUnixTimeMilliseconds(state.PendingSinceMs),
                    downtime, ready, progress, report, $"{(simulate ? "simulated" : "real")} reboot; harness_start_to_core_ready_ms={ready}; core_start_to_ready_ms={status.ReadyAtUnixMs - status.StartedAtUnixMs}"));
                Console.WriteLine($"[reboot {state.Cycle}/{cycles}] downtime={downtime}ms ready={ready}ms progress={progress}ms {report.Summary()}");
                state = state with { PendingSinceMs = 0 };
                Save(state);
            }

            if (state.Cycle >= cycles)
            {
                await stop.CancelAsync();
                try { await load; } catch (OperationCanceledException) { }
                var final = await campaign.DrainAndVerifyAsync(o.DrainTimeoutSec);
                csv.Write(final with { Seq = cycles + 1 });
                Console.WriteLine($"final (quiesced): {final.Report.Summary()}");
                return final.Report.Ok ? 0 : 1;
            }

            await Task.Delay(rng.Next(10_000, 30_000));
            Save(state with { Cycle = state.Cycle + 1, PendingSinceMs = Clock.NowMs() });

            if (!simulate)
            {
                Console.WriteLine($"rebooting (cycle {state.Cycle + 1}/{cycles}): {rebootCmd}");
                Shell.Run(rebootCmd ?? throw new InvalidOperationException("--reboot-cmd required"));
                await Task.Delay(TimeSpan.FromMinutes(10)); // the reboot ends this process
                return 2;
            }

            // Simulation: everything dies at once, as in a power cut.
            await stop.CancelAsync();
            for (var i = 0; i < cluster.AgentCount; i++) cluster.KillAgent(i);
            cluster.KillCore();
            if (o.DbStopCmd is not null) Shell.Run(o.DbStopCmd);
            if (o.DbStartCmd is not null) Shell.Run(o.DbStartCmd);
        }
    }
}
