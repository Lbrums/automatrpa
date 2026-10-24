using Automatos.Poc.Common;
using Automatos.Poc.Harness;

var a = new Args(args);
var command = a.Positional.FirstOrDefault() ?? "help";

ClusterOptions ClusterFrom(Args x) => new()
{
    DbKind = x.Required("db"),
    DbTarget = x.Required("db-target"),
    WorkDir = Path.GetFullPath(x.Required("work")),
    CorePort = x.Int("core-port", 7443),
    AgentCount = x.Int("agents", 2),
    Slots = x.Int("slots", 4),
    UseProxy = x.Get("net-mode", "proxy") == "proxy",
    Python = x.Get("python"),
    HeartbeatMs = x.Int("heartbeat-ms", 2000),
    LostMs = x.Int("lost-ms", 10000),
    LeaseMs = x.Int("lease-ms", 7000),
    GlobalLimit = x.Int("global-limit", 6),
    FlowLimit = x.Int("flow-limit", 3),
    MaxAttempts = x.Int("max-attempts", 5),
    CoreHost = x.Get("core-host", "127.0.0.1"),
    UnsafeSkipOwnershipCheck = x.Flag("unsafe-skip-ownership-check"),
    StepTimeoutMs = x.Int("step-timeout-ms", 30_000),
    SupportUrl = x.Get("support-url", "http://127.0.0.1:8080"),
    DatasetPath = x.Get("dataset") is { } ds ? Path.GetFullPath(ds) : "",
    StepPriority = x.Get("step-priority", "normal"),
};

CampaignOptions CampaignFrom(Args x, ClusterOptions co) => new()
{
    Injections = x.Int("injections", 1000),
    Seed = x.Int("seed", Random.Shared.Next()),
    Faults = (x.Get("faults") ?? (co.DbKind == "postgres" ? "core_crash,agent_crash,network_loss,database_restart" : "core_crash,agent_crash,network_loss"))
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
    IntervalMinMs = x.Int("interval-min-ms", 2000),
    IntervalMaxMs = x.Int("interval-max-ms", 6000),
    OutageMinMs = x.Int("outage-min-ms", 500),
    OutageMaxMs = x.Int("outage-max-ms", 15000),
    DbStopCmd = x.Get("db-stop-cmd"),
    DbStartCmd = x.Get("db-start-cmd"),
    NetMode = x.Get("net-mode", "proxy"),
    NetDownCmd = x.Get("net-down-cmd"),
    NetUpCmd = x.Get("net-up-cmd"),
    CsvPath = Path.GetFullPath(x.Get("csv") ?? Path.Combine(x.Required("work"), "campaign.csv")),
    DrainTimeoutSec = x.Int("drain-timeout-sec", 600),
};

LoadOptions LoadFrom(Args x) => new()
{
    OutDir = Path.GetFullPath(x.Get("out") ?? Path.Combine(x.Required("work"), "results")),
    Mix = x.Get("mix", "mixed"),
    Levels = x.Get("levels", "1,2,5,10,20,30,40").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToList(),
    WarmupMinutes = double.Parse(x.Get("warmup-minutes", "1"), System.Globalization.CultureInfo.InvariantCulture),
    LevelMinutes = double.Parse(x.Get("level-minutes", "15"), System.Globalization.CultureInfo.InvariantCulture),
    CountersCsv = x.Get("counters") is { } cc ? Path.GetFullPath(cc) : null,
    CpuLimitPct = x.Int("cpu-limit", 85),
    MemLimitPct = x.Int("mem-limit", 90),
    DispatchP95LimitMs = x.Int("dispatch-p95-limit-ms", 2000),
    ApiP95LimitMs = x.Int("api-p95-limit-ms", 500),
    Seed = x.Int("seed", 2026),
    DrainTimeoutSec = x.Int("drain-timeout-sec", 900),
    BurstRuns = x.Int("burst-runs", 200),
    BurstSeconds = x.Int("burst-seconds", 60),
};

switch (command)
{
    case "ramp":
    case "burst":
    {
        var co = ClusterFrom(a);
        using var cluster = new Cluster(co);
        var load = new Load(cluster, LoadFrom(a));
        return command == "ramp" ? await load.RampAsync() : await load.BurstAsync();
    }
    case "campaign":
    {
        var co = ClusterFrom(a);
        var o = CampaignFrom(a, co);
        using var cluster = new Cluster(co);
        return await new Campaign(cluster, o).RunAsync();
    }
    case "reboot-cycle":
    {
        var co = ClusterFrom(a);
        var o = CampaignFrom(a, co);
        return await new RebootCycle(co, o, a.Int("cycles", 20), a.Get("reboot-cmd"), a.Flag("simulate")).RunAsync();
    }
    default:
        Console.WriteLine("""
            PoC-01 Track B harness (disposable code, DEC-50)

              campaign      --db sqlite|postgres --db-target <file|connstring> --work <dir> [--injections 1000] [--seed N]
                            [--faults core_crash,agent_crash,network_loss,database_restart]
                            [--db-stop-cmd <cmd> --db-start-cmd <cmd>] [--net-mode proxy|command --net-down-cmd <cmd> --net-up-cmd <cmd>]
                            [--csv <file>] [--python <exe>] [--core-port 7443]
              reboot-cycle  same cluster options + --cycles 20 (--reboot-cmd <cmd> | --simulate)

            PoC-01 Track C (capacity, RNF-014): use --agents 1 --slots <max level> --global-limit <max level> --flow-limit <max level>
              ramp          same cluster options + --support-url <url> --dataset <csv> --step-timeout-ms 300000
                            [--mix w1|w2|w3|mixed|published] [--levels 1,2,5,10,20,30,40] [--warmup-minutes 1] [--level-minutes 15]
                            [--counters <collector csv>] [--cpu-limit 85] [--mem-limit 90] [--dispatch-p95-limit-ms 2000]
                            [--api-p95-limit-ms 500] [--out <dir>]   (24 h soak: --levels 20 --level-minutes 1440)
              burst         same as ramp + [--burst-runs 200] [--burst-seconds 60]
            """);
        return command == "help" ? 0 : 2;
}
