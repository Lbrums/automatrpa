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
/// order and checks the limits atomically, the global one and each flow's (CA-008.2), from the flow's settings,
/// which the orchestration module owns; this module owns the pass (Architecture v0, "Fluxo de execução de uma
/// etapa", step 2). Each pass first ends the queued runs past their maximum wait (CA-008.6), so that a run that
/// waited too long never starts.</summary>
public sealed class RunDispatcher(IRunQueueStore queue, DispatchLimits limits)
{
    /// <summary>Expires the overdue queued runs, then starts every run that fits under the limits now, in queue order.</summary>
    /// <returns>The runs started, in the order they left the queue.</returns>
    public IReadOnlyList<DispatchedRun> DispatchAvailable()
    {
        queue.ExpireOverdue();
        var started = new List<DispatchedRun>();
        while (queue.StartNext(limits.GlobalLimit) is { } run)
        {
            started.Add(run);
        }

        return started;
    }
}
