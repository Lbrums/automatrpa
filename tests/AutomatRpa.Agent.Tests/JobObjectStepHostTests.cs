using System.Diagnostics;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Isolation;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Platform.Windows;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Agent.Tests;

/// <summary>The Job Object of each attempt (ADR-006, rules 3, 4 and 6; RNF-004): the limits end the attempt and
/// say why, nothing the step started outlives it, and its environment holds nothing of the agent's. Windows
/// Server only; the steps are <c>Steps/minimal_step.py</c>.</summary>
public sealed class JobObjectStepHostTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("arp-job-").FullName;
    private readonly StepLogs logs = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // A killed process may still hold its directory for a moment.
        }
    }

    private async Task<StepOutcome?> Run(string mode, AttemptLimits limits, JsonObject? inputs = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Job Objects are Windows only");
            return null;
        }

        inputs ??= [];
        inputs["mode"] = mode;
        var launcher = new StepProcessLauncher(new PythonFixture("minimal_step.py"), root, logs, TimeProvider.System, new JobObjectStepHost(), limits);
        var dispatch = new Dispatch
        {
            Attempt = new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 1 },
            InputsJson = inputs.ToJsonString(),
            TimeoutMs = 120000,
            HeartbeatTimeoutMs = 60000,
            CancelGraceMs = 2000,
        };
        var process = await launcher.StartAsync(dispatch, TestContext.Current.CancellationToken);
        return await process.Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RNF_004_an_attempt_over_its_memory_limit_is_ended_and_says_so()
    {
        var outcome = await Run("memory", new AttemptLimits(128L * 1024 * 1024, 64), new JsonObject { ["mb"] = 512 });
        if (outcome is null)
        {
            return;
        }

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("memory limit of 128 MB", outcome.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public async Task RNF_004_an_attempt_over_its_process_limit_is_ended_and_says_so()
    {
        var outcome = await Run("spawn", new AttemptLimits(AttemptLimits.Default.JobMemoryBytes, 3), new JsonObject { ["count"] = 6 });
        if (outcome is null)
        {
            return;
        }

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("limit of 3 processes", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADR_006_a_process_the_step_leaves_behind_ends_with_the_attempt()
    {
        var outcome = await Run("orphan", AttemptLimits.Default);
        if (outcome is null)
        {
            return;
        }

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        var pid = (int)JsonNode.Parse(outcome.OutputsJson)!["orphan_pid"]!;
        var gone = false;
        for (var waited = 0; !gone && waited < 10000; waited += 100)
        {
            try
            {
                using var orphan = Process.GetProcessById(pid);
                gone = orphan.HasExited;
            }
            catch (ArgumentException)
            {
                gone = true;
            }

            if (!gone)
            {
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
        }

        Assert.True(gone, "the process the step left behind still runs");
    }

    [Fact]
    public async Task ADR_006_the_step_environment_is_built_from_nothing_and_points_to_the_attempt_directory()
    {
        var outcome = await Run("environment", AttemptLimits.Default);
        if (outcome is null)
        {
            return;
        }

        var outputs = JsonNode.Parse(outcome.OutputsJson)!;
        var names = outputs["names"]!.AsArray().Select(n => ((string)n!).ToUpperInvariant()).ToHashSet();
        Assert.Subset(new HashSet<string>
        {
            "APPDATA", "COMSPEC", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "NUMBER_OF_PROCESSORS", "OS", "PATH", "PATHEXT", "PROCESSOR_ARCHITECTURE",
            "SYSTEMDRIVE", "SYSTEMROOT", "TEMP", "TMP", "USERPROFILE", "WINDIR",
        }, names);
        // Nothing of the agent's own environment, such as its user name or the CI's variables.
        Assert.DoesNotContain("USERNAME", names);
        Assert.DoesNotContain("GITHUB_ACTIONS", names);
        Assert.Equal((string)outputs["cwd"]!, (string)outputs["temp"]!, ignoreCase: true);
    }

    [Theory]
    [InlineData(new[] { "-I", "a b", "" }, "\"C:\\p y\\python.exe\" -I \"a b\" \"\"")]
    [InlineData(new[] { "say \"hi\"", "end\\", "c:\\dir\\" }, "\"C:\\p y\\python.exe\" \"say \\\"hi\\\"\" end\\ c:\\dir\\")]
    [InlineData(new[] { "trail\\ space" }, "\"C:\\p y\\python.exe\" \"trail\\ space\"")]
    public void ADR_006_arguments_are_quoted_as_the_c_runtime_reads_them(string[] arguments, string expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the Windows command line is Windows only");
            return;
        }

        Assert.Equal(expected, JobObjectStepHost.CommandLine("C:\\p y\\python.exe", arguments));
    }
}
