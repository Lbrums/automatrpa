namespace AutomatRpa.Abstractions.Isolation;

/// <summary>The limits of one attempt's processes (ADR-006, rule 4; Q-06.3). Time stays with the step's time
/// limit (RF-003).</summary>
/// <param name="JobMemoryBytes">The memory of all the attempt's processes together.</param>
/// <param name="ActiveProcesses">How many of the attempt's processes may run at once.</param>
public sealed record AttemptLimits(long JobMemoryBytes, int ActiveProcesses)
{
    /// <summary>The defaults of Q-06.3: 2 GB and 64 processes.</summary>
    public static AttemptLimits Default { get; } = new(2L * 1024 * 1024 * 1024, 64);

    /// <summary>The files in the attempt directory together (RF-010, P-05, provisional DEC-147), default 4 GiB: over
    /// it the agent ends the attempt as a permanent failure. 0 sets no quota.</summary>
    public long DiskBytes { get; init; } = 4L << 30;
}

/// <summary>What to start for an attempt. Never a shell command line (DEC-89): a program and its arguments.</summary>
/// <param name="FileName">The interpreter or the executable.</param>
/// <param name="Arguments">Each passed as one argument.</param>
/// <param name="WorkingDirectory">The attempt directory. The host creates it, with the permissions its isolation
/// needs (ADR-006, rule 5); the caller removes it after the attempt (CA-012.4).</param>
/// <param name="Limits">The attempt's limits.</param>
public sealed record StepStart(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory, AttemptLimits Limits);

/// <summary>A started step process with its three pipes. Disposing it ends whatever is left of it.</summary>
public interface IHostedStep : IDisposable
{
    /// <summary>The process's standard input.</summary>
    StreamWriter Input { get; }

    /// <summary>The process's standard output.</summary>
    StreamReader Output { get; }

    /// <summary>The process's standard error.</summary>
    StreamReader ErrorOutput { get; }

    /// <summary>The process has ended.</summary>
    bool HasExited { get; }

    /// <summary>The exit code, once it has ended.</summary>
    int ExitCode { get; }

    /// <summary>Why the platform ended the attempt for a limit (memory, processes), or null.</summary>
    string? LimitExceeded { get; }

    /// <summary>Completes when the process has ended.</summary>
    Task WaitForExitAsync(CancellationToken cancellation = default);

    /// <summary>Ends the process and everything it started.</summary>
    void Kill();

    /// <summary>The ids of every process the attempt ran, its own and those it started, kept after they end, so a
    /// blocked connection the system records can be told to belong to the attempt (RF-029, CA-029.1, DEC-143).
    /// Empty when the host does not know them.</summary>
    IReadOnlyCollection<int> ProcessIds => [];
}

/// <summary>Starts the processes of attempts (ADR-006): on Windows, inside a Job Object (and, with the slot
/// accounts, under the slot's Low integrity token); elsewhere, as plain child processes for development.</summary>
public interface IStepHost
{
    /// <summary>Creates the attempt directory and starts <paramref name="start"/> in it; throws when it cannot
    /// start.</summary>
    IHostedStep Start(StepStart start);
}
