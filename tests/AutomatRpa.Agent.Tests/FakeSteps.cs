using AutomatRpa.Agent.Attempts;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Tests;

/// <summary>A step process the test ends when it wants.</summary>
internal sealed class FakeProcess : IStepProcess
{
    private readonly TaskCompletionSource<StepOutcome> done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<StepOutcome> Completion => done.Task;

    public List<TimeSpan> StopRequests { get; } = [];

    public void Finish(StepOutcome outcome) => done.TrySetResult(outcome);

    public Task StopAsync(TimeSpan grace)
    {
        StopRequests.Add(grace);
        done.TrySetResult(new StepOutcome(Outcome.Cancelled));
        return Task.CompletedTask;
    }
}

/// <summary>Starts <see cref="FakeProcess"/>es, or fails to start when asked.</summary>
internal sealed class FakeLauncher : IStepLauncher
{
    public Dictionary<string, FakeProcess> Started { get; } = new(StringComparer.Ordinal);

    public bool FailNext { get; set; }

    /// <summary>When set, a start waits for it, like a process that is slow to start.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public async Task<IStepProcess> StartAsync(Dispatch dispatch, CancellationToken cancellation)
    {
        if (Gate is { } gate)
        {
            await gate.Task.ConfigureAwait(false);
        }

        if (FailNext)
        {
            FailNext = false;
            throw new InvalidOperationException("cannot start");
        }

        var process = new FakeProcess();
        Started[dispatch.Attempt.AttemptId] = process;
        return process;
    }
}

/// <summary>Collects what the agent sends.</summary>
internal sealed class Sent
{
    public List<AgentMessage> Messages { get; } = [];

    public bool Broken { get; set; }

    public Task Send(AgentMessage message)
    {
        if (Broken)
        {
            throw new IOException("the stream broke");
        }

        lock (Messages)
        {
            Messages.Add(message);
        }

        return Task.CompletedTask;
    }

    public List<AgentMessage.BodyOneofCase> Kinds()
    {
        lock (Messages)
        {
            return [.. Messages.Select(m => m.BodyCase)];
        }
    }
}
