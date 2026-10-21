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

switch (command)
{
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
            """);
        return command == "help" ? 0 : 2;
}
