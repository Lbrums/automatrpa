using System.Diagnostics;
using System.Text;
using AutomatRpa.Abstractions.Isolation;

namespace AutomatRpa.Agent.Steps;

/// <summary>Plain child processes, without the isolation of ADR-006: for development on Linux, which is not a
/// supported platform (DEC-45). The limits are not applied.</summary>
public sealed class PlainStepHost : IStepHost
{
    /// <inheritdoc />
    public IHostedStep Start(StepStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        Directory.CreateDirectory(start.WorkingDirectory);
        var info = new ProcessStartInfo(start.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = start.WorkingDirectory,
            CreateNoWindow = true,
        };
        foreach (var argument in start.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return new Hosted(Process.Start(info) ?? throw new InvalidOperationException("the step process did not start"));
    }

    private sealed class Hosted(Process process) : IHostedStep
    {
        private readonly int id = process.Id;

        public StreamWriter Input => process.StandardInput;

        public StreamReader Output => process.StandardOutput;

        public StreamReader ErrorOutput => process.StandardError;

        public bool HasExited => process.HasExited;

        public int ExitCode => process.ExitCode;

        public string? LimitExceeded => null;

        // Only the step's own process: the plain host of development knows nothing of what it starts.
        public IReadOnlyCollection<int> ProcessIds => [id];

        public Task WaitForExitAsync(CancellationToken cancellation = default) => process.WaitForExitAsync(cancellation);

        public void Kill()
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It has already exited.
            }
        }

        public void Dispose() => process.Dispose();
    }
}
