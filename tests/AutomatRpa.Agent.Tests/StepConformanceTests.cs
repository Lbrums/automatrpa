using System.Diagnostics;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Isolation;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Protocol.Agent.V1;
using Google.Protobuf;

namespace AutomatRpa.Agent.Tests;

/// <summary>The conformance suite of the step contract (RF-004, ADR-007 Part 2, DEC-89; step-contract.md section
/// 4): the same sequences, run by the real <see cref="StepProcessLauncher"/>, against a step written with the
/// Python SDK (CA-004.1), against a minimal step that speaks the contract by hand, without any SDK, and against a
/// minimal step in another language, JavaScript on Node.js, also without any SDK (CA-004.2).
/// A new SDK passes when a step written with it passes every case here.</summary>
public abstract class StepConformanceTests : IDisposable
{
    private const string FakeToken = "FAKE-token-0123456789";

    private readonly string root = Directory.CreateTempSubdirectory("arp-conformance-").FullName;
    private readonly StepLogs logs = new();

    /// <summary>The attempts' root folder of the suite.</summary>
    private protected string Root => root;

    /// <summary>What the launcher wrote to the attempts' logs.</summary>
    private protected StepLogs Logs => logs;

    /// <summary>A dispatch of the suite, with its fake credential.</summary>
    private protected static Dispatch NewDispatch(JsonObject inputs) => Dispatch(inputs);

    /// <summary>The step file under test, in the test output's <c>Steps</c> folder.</summary>
    protected abstract string StepFile { get; }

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

        GC.SuppressFinalize(this);
    }

    /// <summary>On Windows the suite runs every step inside a Job Object, as the agent does (ADR-006).</summary>
    private static IStepHost NativeHost() => OperatingSystem.IsWindows()
        ? new AutomatRpa.Platform.Windows.JobObjectStepHost() : new PlainStepHost();

    private StepProcessLauncher Launcher(IStepHost? host = null) =>
        new(StepFile.EndsWith(".js", StringComparison.Ordinal) ? new NodeFixture(StepFile) : new PythonFixture(StepFile), root, logs, TimeProvider.System, host ?? NativeHost());

    private static Dispatch Dispatch(JsonObject inputs, uint timeoutMs = 120000, uint heartbeatTimeoutMs = 60000)
    {
        inputs["value"] = "hello";
        var dispatch = new Dispatch
        {
            Attempt = new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 1 },
            RunId = "run-1",
            StepRunId = "step-1",
            AttemptNumber = 1,
            StepType = new StepTypeRef { Name = "test.conformance", Version = "1.0.0" },
            InputsJson = inputs.ToJsonString(),
            TimeoutMs = timeoutMs,
            HeartbeatTimeoutMs = heartbeatTimeoutMs,
            CancelGraceMs = 2000,
        };
        dispatch.Credentials.Add(new Credential { Name = "auth", Kind = "token", ValueJson = ByteString.CopyFromUtf8($$"""{"token":"{{FakeToken}}"}""") });
        return dispatch;
    }

    private async Task<StepOutcome> Run(string mode, uint timeoutMs = 120000, uint heartbeatTimeoutMs = 60000, JsonObject? extra = null)
    {
        var inputs = extra ?? [];
        inputs["mode"] = mode;
        var process = await Launcher().StartAsync(Dispatch(inputs, timeoutMs, heartbeatTimeoutMs), TestContext.Current.CancellationToken);
        return await process.Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CA_004_1_a_step_receives_its_inputs_and_returns_outputs_logs_and_progress()
    {
        var outcome = await Run("echo");

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        var outputs = JsonNode.Parse(outcome.OutputsJson)!;
        Assert.Equal(("hello", true), ((string?)outputs["echo"], (bool)outputs["work_dir_known"]!));
        var all = logs.All();
        Assert.Contains("Step:Info:token is ***", all, StringComparison.Ordinal);
        Assert.Contains("{\"attempt\":1}", all, StringComparison.Ordinal);
        Assert.Contains("Step:Info:progress 0.5 half", all, StringComparison.Ordinal);
        Assert.Contains("Stdout:Info:a plain stdout line", all, StringComparison.Ordinal);
        Assert.Contains("Stderr:Warning:a stderr line with ***", all, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("echo")]
    [InlineData("crash")]
    [InlineData("error_permanent")]
    public async Task CA_012_4_after_each_attempt_its_directory_is_gone(string mode)
    {
        var outcome = await Run(mode);

        Assert.NotEqual(Outcome.Unspecified, outcome.Outcome);
        // echo also writes a file in the directory before its result.
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public async Task CA_012_4_a_stopped_attempt_leaves_no_directory()
    {
        var inputs = new JsonObject { ["mode"] = "busy" };
        var process = await Launcher().StartAsync(Dispatch(inputs), TestContext.Current.CancellationToken);
        for (var waited = 0; !logs.All().Contains("running busy", StringComparison.Ordinal); waited += 50)
        {
            Assert.True(waited < 60000, "the step did not start: " + logs.All());
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        await process.StopAsync(TimeSpan.FromSeconds(1));
        var outcome = await process.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Cancelled, outcome.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public async Task CA_011_4_credential_values_are_masked_in_everything_the_step_writes()
    {
        var outcome = await Run("echo");

        Assert.DoesNotContain(FakeToken, outcome.OutputsJson, StringComparison.Ordinal);
        Assert.Equal("***", (string?)JsonNode.Parse(outcome.OutputsJson)!["leak"]);
        Assert.DoesNotContain(FakeToken, logs.All(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("error_transient", FailureCategory.Transient, "the fake service said try later")]
    [InlineData("error_permanent", FailureCategory.Permanent, "the fake service refused the input")]
    public async Task RF_003_a_step_reports_its_failure_as_transient_or_permanent(string mode, FailureCategory category, string message)
    {
        var outcome = await Run(mode);

        Assert.Equal((Outcome.Failed, category, message), (outcome.Outcome, outcome.FailureCategory, outcome.Message));
    }

    [Fact]
    public async Task RF_003_a_step_whose_code_breaks_fails_as_permanent()
    {
        var outcome = await Run("crash");

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
    }

    [Fact]
    public async Task CA_004_5_a_step_that_keeps_its_heartbeat_runs_longer_than_the_silence_limit()
    {
        // The silence counts from the start of the process: the limit leaves room for a slow Python start on a
        // loaded Windows runner, and the step runs well past it.
        var outcome = await Run("slow", heartbeatTimeoutMs: 6000, extra: new JsonObject { ["seconds"] = "12" });

        Assert.Equal((Outcome.Succeeded, string.Empty), (outcome.Outcome, outcome.Message));
        Assert.Equal("{\"done\":true}", outcome.OutputsJson);
    }

    [Fact]
    public async Task RF_003_a_step_that_keeps_running_past_its_time_limit_ends_as_a_timeout()
    {
        var outcome = await Run("busy", timeoutMs: 1500, heartbeatTimeoutMs: 5000);

        Assert.Equal((Outcome.Failed, FailureCategory.Timeout), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("time limit", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_003_3_a_step_past_its_time_limit_has_its_process_ended_and_the_attempt_is_a_timeout()
    {
        var observed = new ObservedHost(NativeHost());
        var inputs = new JsonObject { ["mode"] = "busy" };
        var process = await Launcher(observed).StartAsync(Dispatch(inputs, timeoutMs: 1500, heartbeatTimeoutMs: 5000), TestContext.Current.CancellationToken);
        var outcome = await process.Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);

        Assert.Equal((Outcome.Failed, FailureCategory.Timeout), (outcome.Outcome, outcome.FailureCategory));
        // The agent stops the attempt (stdin closed, then killed after the grace): the SDK ends at once, a step
        // without it is killed; either way no process of the attempt is left running.
        Assert.True(observed.Processes[0].KillCount > 0 || observed.Processes[0].ExitCodeAtDispose is not null, "the process of the step past its time limit was not ended");
    }

    [Fact]
    public async Task CA_003_6_a_secret_in_the_error_message_does_not_reach_the_recorded_error()
    {
        var outcome = await Run("error_secret");

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Equal("login refused for ***", outcome.Message);
        Assert.DoesNotContain(FakeToken, logs.All(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_004_4_a_cancelled_step_gets_its_grace_period_and_is_then_ended()
    {
        var observed = new ObservedHost(NativeHost());
        var graceful = await Launcher(observed).StartAsync(Dispatch(new JsonObject { ["mode"] = "graceful" }), TestContext.Current.CancellationToken);
        var stubborn = await Launcher(observed).StartAsync(Dispatch(new JsonObject { ["mode"] = "busy" }), TestContext.Current.CancellationToken);
        // Both steps must be running their code before the stop: the time measured is the stop, not the start of
        // a Python process, which can take seconds on a loaded Windows runner.
        for (var waited = 0; !(logs.All().Contains("running graceful", StringComparison.Ordinal) && logs.All().Contains("running busy", StringComparison.Ordinal)); waited += 50)
        {
            Assert.True(waited < 60000, "the steps did not start: " + logs.All());
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        // Use the product's default ten-second grace (DEC-92) and observe the actual process action:
        // wall-clock latency on a loaded Windows runner cannot prove whether a process was killed.
        await graceful.StopAsync(TimeSpan.FromSeconds(10)).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        var started = Stopwatch.GetTimestamp();
        await stubborn.StopAsync(TimeSpan.FromSeconds(1)).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        var stubbornTook = Stopwatch.GetElapsedTime(started);

        Assert.Equal(Outcome.Cancelled, (await graceful.Completion.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(Outcome.Cancelled, (await stubborn.Completion.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(0, observed.Processes[0].KillCount);
        Assert.Equal(0, observed.Processes[0].ExitCodeAtDispose);
        Assert.True(observed.Processes[1].KillCount > 0, "the non-cooperative process was not ended by the agent");
        Assert.True(stubbornTook >= TimeSpan.FromSeconds(0.9), $"the stubborn step was ended after {stubbornTook}, before its grace");
    }
    private sealed class ObservedHost(IStepHost inner) : IStepHost
    {
        public List<ObservedProcess> Processes { get; } = [];

        public IHostedStep Start(StepStart start)
        {
            var process = new ObservedProcess(inner.Start(start));
            Processes.Add(process);
            return process;
        }
    }

    private sealed class ObservedProcess(IHostedStep inner) : IHostedStep
    {
        private int kills;
        public int KillCount => Volatile.Read(ref kills);
        public int? ExitCodeAtDispose { get; private set; }
        public StreamWriter Input => inner.Input;
        public StreamReader Output => inner.Output;
        public StreamReader ErrorOutput => inner.ErrorOutput;
        public bool HasExited => inner.HasExited;
        public int ExitCode => inner.ExitCode;
        public string? LimitExceeded => inner.LimitExceeded;
        public IReadOnlyCollection<int> ProcessIds => inner.ProcessIds;
        public Task WaitForExitAsync(CancellationToken cancellation = default) => inner.WaitForExitAsync(cancellation);

        public void Kill()
        {
            Interlocked.Increment(ref kills);
            inner.Kill();
        }

        public void Dispose()
        {
            ExitCodeAtDispose = inner.HasExited ? inner.ExitCode : null;
            inner.Dispose();
        }
    }

}

/// <summary>CA-004.1: the Python SDK passes the conformance suite.</summary>
public sealed class PythonSdkConformanceTests : StepConformanceTests
{
    protected override string StepFile => "sdk_step.py";

    [Fact]
    public async Task RF_014_the_start_context_carries_the_allowed_folders_of_the_dispatch_to_the_sdk()
    {
        var processes = new AutomatRpa.Agent.Network.AttemptProcesses(TimeProvider.System);
        var launcher = new StepProcessLauncher(new PythonFixture(StepFile), Root, Logs, TimeProvider.System, new PlainStepHost(), processes: processes);
        var share = Path.Combine(Path.GetTempPath(), "fake-share");
        var dispatch = NewDispatch(new JsonObject { ["mode"] = "allowed" });
        dispatch.AllowedPaths.Add(share);
        var process = await launcher.StartAsync(dispatch, TestContext.Current.CancellationToken);
        var outcome = await process.Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);
        var without = await (await launcher.StartAsync(NewDispatch(new JsonObject { ["mode"] = "allowed" }), TestContext.Current.CancellationToken))
            .Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        Assert.Equal([share], JsonNode.Parse(outcome.OutputsJson)!["allowed"]!.AsArray().Select(p => (string)p!));
        Assert.Empty(JsonNode.Parse(without.OutputsJson)!["allowed"]!.AsArray());
        // The launcher told the attempt's processes, so a blocked connection can be tied to it (CA-029.1, DEC-143).
        Assert.True(processes.Any);
        Assert.Null(processes.Find(-1, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task CA_013_4_the_start_context_names_only_the_cataloged_browsers_of_the_version()
    {
        var folder = Path.Combine(Path.GetTempPath(), "fake-browsers", "0123");
        var launcher = new StepProcessLauncher(new BrowserFixture(StepFile, [new CatalogBrowser("chromium-headless-shell", "140.0", folder)]), Root, Logs, TimeProvider.System, new PlainStepHost());
        var outcome = await (await launcher.StartAsync(NewDispatch(new JsonObject { ["mode"] = "browsers" }), TestContext.Current.CancellationToken))
            .Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);
        var without = await (await new StepProcessLauncher(new PythonFixture(StepFile), Root, Logs, TimeProvider.System, new PlainStepHost())
            .StartAsync(NewDispatch(new JsonObject { ["mode"] = "browsers" }), TestContext.Current.CancellationToken))
            .Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        Assert.Equal(["chromium-headless-shell 140.0 " + folder], JsonNode.Parse(outcome.OutputsJson)!["browsers"]!.AsArray().Select(p => (string)p!));
        Assert.Empty(JsonNode.Parse(without.OutputsJson)!["browsers"]!.AsArray());
    }

    private sealed class BrowserFixture(string stepFile, IReadOnlyList<CatalogBrowser> browsers) : IStepProgramResolver
    {
        public StepProgram Resolve(Dispatch dispatch) => new PythonFixture(stepFile).Resolve(dispatch) with { Browsers = browsers };
    }
}

/// <summary>CA-004.2: a minimal step without any SDK passes the same suite, with no change to the agent.</summary>
public sealed class MinimalStepConformanceTests : StepConformanceTests
{
    protected override string StepFile => "minimal_step.py";
}

/// <summary>CA-004.2: a minimal step in another language, without any SDK, passes the same suite, with no change to
/// the core or the agent.</summary>
public sealed class JavaScriptStepConformanceTests : StepConformanceTests
{
    protected override string StepFile => "minimal_step.js";

    [Fact]
    public async Task CA_004_2_a_minimal_step_in_another_language_without_sdk_passes_the_suite_unchanged()
    {
        // The agent's own launcher and contract, untouched: only the program differs. The other cases of this
        // class run the whole suite on the same step.
        var launcher = new StepProcessLauncher(new NodeFixture(StepFile), Root, Logs, TimeProvider.System, new PlainStepHost());
        var process = await launcher.StartAsync(NewDispatch(new JsonObject { ["mode"] = "echo" }), TestContext.Current.CancellationToken);
        var outcome = await process.Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        Assert.Equal("hello", (string?)JsonNode.Parse(outcome.OutputsJson)!["echo"]);
        Assert.Contains("Stdout:Info:a plain stdout line", Logs.All(), StringComparison.Ordinal);
    }
}

/// <summary>Node.js of the machine, run on a JavaScript fixture step: no SDK and no package, only the step contract.
/// </summary>
internal sealed class NodeFixture(string stepFile) : IStepProgramResolver
{
    private static readonly string Node = PythonFixture.Find("node");

    public StepProgram Resolve(Dispatch dispatch) =>
        new(Node, [Path.Combine(AppContext.BaseDirectory, "Steps", stepFile)]);
}

/// <summary>The Python of the machine, run on a fixture step: the test environment's stand-in for the catalog
/// interpreter (RF-024). <c>-I</c> keeps the environment and the user's site packages out.</summary>
internal sealed class PythonFixture(string stepFile) : IStepProgramResolver
{
    private static readonly string Python = new[] { "python3", "python" }.First(Exists);

    /// <summary>The full path of a program on the PATH, so the step needs no PATH of its own.</summary>
    internal static string Find(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .SelectMany(d => new[] { Path.Combine(d, name + ".exe"), Path.Combine(d, name) })
            .FirstOrDefault(f => File.Exists(f) && !Directory.Exists(f))
            ?? throw new InvalidOperationException($"{name} is not on the PATH: the conformance suite needs it");

    public StepProgram Resolve(Dispatch dispatch) =>
        new(Python, ["-I", Path.Combine(AppContext.BaseDirectory, "Steps", stepFile)]);

    private static bool Exists(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .Any(d => File.Exists(Path.Combine(d, name)) || File.Exists(Path.Combine(d, name + ".exe")));
}

/// <summary>Collects what the launcher writes to the attempt's log.</summary>
internal sealed class StepLogs : IStepLogSink
{
    private readonly List<string> lines = [];

    public void Write(AttemptRef attempt, LogLevel level, LogSource source, string message, string fieldsJson)
    {
        lock (lines)
        {
            lines.Add($"{source}:{level}:{message} {fieldsJson}");
        }
    }

    public string All()
    {
        lock (lines)
        {
            return string.Join("\n", lines);
        }
    }
}
