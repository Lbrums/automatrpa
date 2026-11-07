using AutomatRpa.Abstractions.Runs;

namespace AutomatRpa.Core.Scheduling.Dispatch;

/// <summary>The installation-wide limit of concurrent runs (RF-008, DEC-63).</summary>
public sealed record DispatchLimits
{
    /// <summary>Most runs the installer default allows (DEC-70).</summary>
    public const int InstallerMaximum = 20;

    /// <summary>Creates the limits.</summary>
    public DispatchLimits(int globalLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(globalLimit, 1);
        GlobalLimit = globalLimit;
    }

    /// <summary>Most runs of the installation running at once.</summary>
    public int GlobalLimit { get; }

    /// <summary>The installer default: 1.25 runs per vCPU, rounded down, at least 1 and at most 20 (DEC-70,
    /// RNF-014). The administrator can change it.</summary>
    public static DispatchLimits InstallerDefault(int processorCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(processorCount, 1);
        return new DispatchLimits(Math.Clamp(processorCount * 5 / 4, 1, InstallerMaximum));
    }
}

/// <summary>Takes runs out of the queue while the global limit allows (RF-008, CA-008.1). The queue decides the
/// order and checks the limit atomically; this module owns the policy (Architecture v0, "Fluxo de execução de uma etapa", step 2).
/// The per-flow limit, overlap policies and maximum wait (CA-008.2, CA-008.5, CA-008.6) come with M4.</summary>
public sealed class RunDispatcher(IRunQueueStore queue, DispatchLimits limits)
{
    /// <summary>Starts every run that fits under the limit now, in queue order.</summary>
    /// <returns>The runs started, in the order they left the queue.</returns>
    public IReadOnlyList<DispatchedRun> DispatchAvailable()
    {
        var started = new List<DispatchedRun>();
        while (queue.StartNext(limits.GlobalLimit) is { } run)
        {
            started.Add(run);
        }

        return started;
    }
}
