using Automatos.Poc.Common;

namespace Automatos.Poc.Core;

// Timing and limit values are PROVISIONAL PoC values approved for Track B;
// they are not product defaults.
public sealed record CoreOptions
{
    public required string DbKind { get; init; }
    public required string DbTarget { get; init; }
    public required string Listen { get; init; }
    public required string CertDir { get; init; }
    public int HeartbeatMs { get; init; } = 2000;
    public int LostMs { get; init; } = 10000;
    public int LeaseMs { get; init; } = 7000;
    public int ReconcileGraceMs { get; init; } = 3000;
    public int GlobalLimit { get; init; } = 6;
    public int FlowLimit { get; init; } = 3;
    public int MaxAttempts { get; init; } = 5;
    public long DefaultMaxWaitMs { get; init; } = 3_600_000;
    public int StepTimeoutMs { get; init; } = 30_000;
    public int StepSleepMinMs { get; init; } = 200;
    public int StepSleepMaxMs { get; init; } = 1500;
    public int TickMs { get; init; } = 100;
    // Track C workload inputs: the support machine (test web app and simulated
    // API) and the W3 dataset on the agent machine.
    public string SupportUrl { get; init; } = "http://127.0.0.1:8080";
    public string DatasetPath { get; init; } = "";
    // Verifier self-test only: accepts results without the ownership check, to
    // prove the invariant verifier detects the resulting violations.
    public bool UnsafeSkipOwnershipCheck { get; init; }

    public static CoreOptions FromArgs(Args a) => new()
    {
        DbKind = a.Required("db"),
        DbTarget = a.Required("db-target"),
        Listen = a.Get("listen", "127.0.0.1:7443"),
        CertDir = a.Required("certs"),
        HeartbeatMs = a.Int("heartbeat-ms", 2000),
        LostMs = a.Int("lost-ms", 10000),
        LeaseMs = a.Int("lease-ms", 7000),
        ReconcileGraceMs = a.Int("reconcile-grace-ms", 3000),
        GlobalLimit = a.Int("global-limit", 6),
        FlowLimit = a.Int("flow-limit", 3),
        MaxAttempts = a.Int("max-attempts", 5),
        DefaultMaxWaitMs = a.Long("default-max-wait-ms", 3_600_000),
        StepTimeoutMs = a.Int("step-timeout-ms", 30_000),
        StepSleepMinMs = a.Int("step-sleep-min-ms", 200),
        StepSleepMaxMs = a.Int("step-sleep-max-ms", 1500),
        TickMs = a.Int("tick-ms", 100),
        SupportUrl = a.Get("support-url", "http://127.0.0.1:8080"),
        DatasetPath = a.Get("dataset", ""),
        UnsafeSkipOwnershipCheck = a.Flag("unsafe-skip-ownership-check"),
    };
}
