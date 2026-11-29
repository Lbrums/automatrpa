using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Isolation;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Tests;

/// <summary>The agent's side of the step contract (ADR-007 Part 2, DEC-89, RF-004) for steps that break it: only a
/// step written by hand can, so these run <c>Steps/minimal_step.py</c>. What every step must do is in the
/// conformance suite, <see cref="StepConformanceTests"/>.</summary>
public sealed class StepProcessTests : IDisposable
{
    // Limits are wide unless a test is about them: on a loaded Windows runner, starting Python alone can take
    // seconds, and the silence limit counts from the start of the process.
    private readonly string root = Directory.CreateTempSubdirectory("arp-steps-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // A killed process may still hold its directory for a moment on Windows.
        }
    }

    private StepProcessLauncher Launcher(AttemptLimits? limits = null) =>
        new(new PythonFixture("minimal_step.py"), root, new StepLogs(), TimeProvider.System, limits: limits);

    private static Dispatch Dispatch(string mode, uint heartbeatTimeoutMs = 60000, JsonObject? extra = null) => new()
    {
        Attempt = new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 1 },
        RunId = "run-1",
        StepRunId = "step-1",
        AttemptNumber = 1,
        StepType = new StepTypeRef { Name = "test.minimal", Version = "1.0.0" },
        InputsJson = With(extra ?? [], mode).ToJsonString(),
        TimeoutMs = 120000,
        HeartbeatTimeoutMs = heartbeatTimeoutMs,
        CancelGraceMs = 2000,
    };

    private static JsonObject With(JsonObject inputs, string mode)
    {
        inputs["mode"] = mode;
        return inputs;
    }

    private async Task<StepOutcome> Run(string mode, uint heartbeatTimeoutMs = 60000, JsonObject? extra = null) =>
        await (await Launcher().StartAsync(Dispatch(mode, heartbeatTimeoutMs, extra), TestContext.Current.CancellationToken))
            .Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);

    [Fact]
    public async Task CA_004_3_a_step_of_another_protocol_version_is_ended_before_it_starts()
    {
        var outcome = await Run("wrong_version");

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("protocol version 2", outcome.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no_hello", "the first protocol message of a step is hello")]
    [InlineData("garbage", "not a JSON object")]
    [InlineData("error_internal", "unexpected protocol message 'error'")]
    public async Task ADR_007_a_step_that_breaks_the_contract_fails_as_permanent(string mode, string reason)
    {
        var outcome = await Run(mode);

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains(reason, outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RF_010_a_step_that_fills_its_attempt_directory_over_its_disk_quota_fails_as_permanent()
    {
        var launcher = Launcher(AttemptLimits.Default with { DiskBytes = 2L << 20 });
        var outcome = await (await launcher.StartAsync(Dispatch("fill", extra: new JsonObject { ["mb"] = 4 }), TestContext.Current.CancellationToken))
            .Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("over its disk quota", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RF_003_a_step_that_ends_without_a_result_fails_with_its_exit_code()
    {
        var outcome = await Run("crash");

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("exit code 3", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_004_5_a_step_silent_for_the_configured_time_ends_as_a_timeout()
    {
        var outcome = await Run("silent", heartbeatTimeoutMs: 1000);

        Assert.Equal((Outcome.Failed, FailureCategory.Timeout), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("heartbeat", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_004_5_the_silence_limit_counts_from_the_hello_not_from_the_process_start()
    {
        // DEC-95: a start slower than the silence limit is not silence.
        var outcome = await Run("late_hello", heartbeatTimeoutMs: 1000, extra: new JsonObject { ["delay"] = "2.5" });

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
    }

    [Theory]
    [InlineData(1000u, 60000)]
    [InlineData(90000u, 90000)]
    public void DEC_95_a_step_has_at_least_a_minute_to_say_hello(uint heartbeatTimeoutMs, int expectedMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), StepProcessLauncher.StartLimit(new Dispatch { HeartbeatTimeoutMs = heartbeatTimeoutMs }));
    }

    [Fact]
    public async Task ADR_007_a_step_that_reported_and_lingers_is_closed_and_keeps_its_result()
    {
        var outcome = await Run("result_then_linger");

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        Assert.Equal("{\"done\":true}", outcome.OutputsJson);
    }

    [Fact]
    public async Task ADR_007_an_attempt_id_that_is_not_a_uuid_names_no_folder()
    {
        var dispatch = Dispatch("echo");
        dispatch.Attempt.AttemptId = "../outside";

        await Assert.ThrowsAsync<ArgumentException>(() => Launcher().StartAsync(dispatch, TestContext.Current.CancellationToken));
    }
}
