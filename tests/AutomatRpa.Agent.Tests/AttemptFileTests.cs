using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Protocol.Agent.V1;
using Google.Protobuf;
using Grpc.Core;

namespace AutomatRpa.Agent.Tests;

/// <summary>The files a step leaves for the core (RF-010, CA-010.3, DEC-89): the agent copies every file its table
/// and artifact outputs and its kept artifacts name out of the attempt directory, checks each path again, masks the
/// table rows, and moves inline outputs over the limit to files; they wait in the outbox with the result and are
/// uploaded before it goes out (ADR-007 rule 7).</summary>
public sealed class AttemptFileTests : IDisposable
{
    private const string FakeToken = "FAKE-token-0123456789";

    private readonly string root = Directory.CreateTempSubdirectory("arp-files-").FullName;
    private readonly StepLogs logs = new();

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string Attempts => Path.Combine(root, "attempts");

    private string Staging => Path.Combine(root, "staging");

    private async Task<StepOutcome> Run(JsonObject inputs, IReadOnlyDictionary<string, string>? outputTypes = null)
    {
        var launcher = new StepProcessLauncher(new TypedFixture("sdk_step.py", outputTypes), Attempts, logs, TimeProvider.System, filesRoot: Staging);
        var dispatch = new Dispatch
        {
            Attempt = new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 1 },
            RunId = "run-1",
            StepRunId = "step-1",
            AttemptNumber = 1,
            StepType = new StepTypeRef { Name = "test.files", Version = "1.0.0" },
            InputsJson = inputs.ToJsonString(),
            TimeoutMs = 120000,
            HeartbeatTimeoutMs = 60000,
            CancelGraceMs = 2000,
        };
        dispatch.Credentials.Add(new Credential { Name = "auth", Kind = "token", ValueJson = ByteString.CopyFromUtf8($$"""{"token":"{{FakeToken}}"}""") });
        var process = await launcher.StartAsync(dispatch, TestContext.Current.CancellationToken);
        return await process.Completion.WaitAsync(TimeSpan.FromSeconds(150), TestContext.Current.CancellationToken);
    }

    private static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task RF_010_the_files_of_table_and_artifact_outputs_leave_the_attempt_directory_with_the_result()
    {
        var outcome = await Run(new JsonObject { ["mode"] = "table", ["rows"] = 30000 },
            new Dictionary<string, string> { ["rows"] = "table", ["report"] = "artifact" });

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        Assert.Equal(["out/report.bin", "rows.jsonl", "shot.png"], outcome.Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Attempts));
        foreach (var file in outcome.Files)
        {
            var staged = Path.Combine(outcome.FilesDirectory!, AttemptFileCollector.StagedName(file.Path));
            Assert.Equal((file.SizeBytes, file.Sha256), (new FileInfo(staged).Length, Sha256(staged)));
        }

        // A table is text the step wrote: masked like the outputs (CA-011.4); binary files are copied as they are.
        var table = File.ReadAllLines(Path.Combine(outcome.FilesDirectory!, AttemptFileCollector.StagedName("rows.jsonl")));
        Assert.Equal(30000, table.Length);
        Assert.True(table.Sum(l => l.Length) > 1024 * 1024);
        Assert.DoesNotContain(table, l => l.Contains(FakeToken, StringComparison.Ordinal));
        Assert.Equal("""[1,"row 1 xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx","***"]""", table[0]);
        Assert.Equal(1024, outcome.Files.Single(f => f.Path == "shot.png").SizeBytes);
        var kept = JsonNode.Parse(outcome.ArtifactsJson)!.AsArray();
        Assert.Equal("screen", (string?)kept[0]!["name"]);
        Assert.Equal(30000, (long)JsonNode.Parse(outcome.OutputsJson)!["rows"]!["row_count"]!);
    }

    [Fact]
    public async Task CA_010_3_an_inline_output_over_the_limit_becomes_an_artifact_without_author_action()
    {
        var outcome = await Run(new JsonObject { ["mode"] = "big_output" }, new Dictionary<string, string> { ["text"] = "string", ["small"] = "int" });

        Assert.Equal(Outcome.Succeeded, outcome.Outcome);
        Assert.Equal(["text"], outcome.SpilledOutputs);
        var outputs = JsonNode.Parse(outcome.OutputsJson)!;
        Assert.Equal(1, (int)outputs["small"]!);
        var path = (string)outputs["text"]!["path"]!;
        Assert.Equal("application/json", (string?)outputs["text"]!["media_type"]);
        Assert.True(Encoding.UTF8.GetByteCount(outcome.OutputsJson) < 1024);
        var staged = Path.Combine(outcome.FilesDirectory!, AttemptFileCollector.StagedName(path));
        Assert.Equal(2 * 1024 * 1024, ((string)JsonNode.Parse(File.ReadAllText(staged))!).Length);
    }

    [Theory]
    [InlineData("../outside.bin")]
    [InlineData("/etc/hostname")]
    [InlineData("missing.bin")]
    [InlineData(".hidden")]
    public async Task RF_010_a_file_path_outside_the_attempt_directory_fails_the_attempt_as_permanent(string path)
    {
        File.WriteAllText(Path.Combine(root, "outside.bin"), "not the step's");

        var outcome = await Run(new JsonObject { ["mode"] = "escape", ["escape_path"] = path }, new Dictionary<string, string> { ["report"] = "artifact" });

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Empty(outcome.Files);
        Assert.False(Directory.Exists(Staging) && Directory.EnumerateFileSystemEntries(Staging).Any());
    }

    [Fact]
    public async Task RF_010_a_link_that_leaves_the_attempt_directory_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            // Creating a symbolic link needs a privilege the test account may lack; the attribute check is the same.
            return;
        }

        var outside = Path.Combine(root, "secret.bin");
        File.WriteAllText(outside, "not the step's");

        var outcome = await Run(new JsonObject { ["mode"] = "link", ["outside"] = outside }, new Dictionary<string, string> { ["report"] = "artifact" });

        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (outcome.Outcome, outcome.FailureCategory));
        Assert.Contains("link.bin", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RF_010_the_files_wait_in_the_outbox_and_are_uploaded_before_the_result_even_after_a_restart()
    {
        var state = Path.Combine(root, "state");
        var launcher = new FakeLauncher();
        var uploader = new FakeUploader { Failure = new RpcException(new Status(StatusCode.Unavailable, "down")) };
        // One store per state folder, as in the agent: opening another one sweeps the files of a result not yet written.
        var outbox = new AgentStateStore(state);
        var runner = new AttemptRunner(launcher, outbox, 2, TimeProvider.System, uploader: uploader);
        var sent = new Sent();
        await runner.OnSessionAsync(sent.Send, TestContext.Current.CancellationToken);
        var dispatch = new Dispatch { Attempt = new AttemptRef { AttemptId = "attempt-1", DispatchSeq = 1 }, StepRunId = "step-1" };
        await runner.OnDispatchAsync(dispatch, true, sent.Send, TestContext.Current.CancellationToken);

        launcher.Started["attempt-1"].Finish(StagedOutcome(Path.Combine(root, "staged-1"), "rows.jsonl", "[1]\n"));
        await Until(() => runner.DeliveriesEnded == 1);
        Assert.Single(outbox.Pending());

        // The core could not be reached: nothing went out, the result and its file stay.
        Assert.Equal([AgentMessage.BodyOneofCase.Started], sent.Kinds());
        Assert.False(Directory.Exists(Path.Combine(root, "staged-1")));

        // The agent restarts; at the next session the file goes first, then the result.
        uploader.Failure = null;
        var restarted = new AttemptRunner(new FakeLauncher(), new AgentStateStore(state), 2, TimeProvider.System, uploader: uploader);
        var again = new Sent();
        await restarted.OnSessionAsync(again.Send, TestContext.Current.CancellationToken);
        await Until(() => again.Kinds().Contains(AgentMessage.BodyOneofCase.Result));

        var result = again.Messages.Single(m => m.BodyCase == AgentMessage.BodyOneofCase.Result).Result;
        Assert.Equal("[1]\n", uploader.Uploaded["rows.jsonl"]);
        Assert.Equal(["rows.jsonl"], result.Files.Select(f => f.Path));
        Assert.Equal(Outcome.Succeeded, result.Outcome);

        await restarted.OnResultAckAsync(new ResultAck { ResultId = result.ResultId, Status = AckStatus.Accepted }, TestContext.Current.CancellationToken);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(state, "outbox")));
    }

    [Fact]
    public async Task RF_010_a_file_over_the_cores_limit_turns_the_result_into_a_permanent_failure()
    {
        var state = Path.Combine(root, "state");
        var launcher = new FakeLauncher();
        var uploader = new FakeUploader { Failure = new RpcException(new Status(StatusCode.ResourceExhausted, "too large")) };
        var runner = new AttemptRunner(launcher, new AgentStateStore(state), 2, TimeProvider.System, uploader: uploader);
        var sent = new Sent();
        await runner.OnSessionAsync(sent.Send, TestContext.Current.CancellationToken);
        await runner.OnDispatchAsync(new Dispatch { Attempt = new AttemptRef { AttemptId = "attempt-2", DispatchSeq = 2 }, StepRunId = "step-2" }, true, sent.Send,
            TestContext.Current.CancellationToken);

        launcher.Started["attempt-2"].Finish(StagedOutcome(Path.Combine(root, "staged-2"), "big.bin", "data"));
        await Until(() => sent.Kinds().Contains(AgentMessage.BodyOneofCase.Result));

        var result = sent.Messages.Single(m => m.BodyCase == AgentMessage.BodyOneofCase.Result).Result;
        Assert.Equal((Outcome.Failed, FailureCategory.Permanent), (result.Outcome, result.FailureCategory));
        Assert.Empty(result.Files);
        Assert.Null(new AgentStateStore(state).FilesOf(result.ResultId));
    }

    private static StepOutcome StagedOutcome(string folder, string path, string content)
    {
        Directory.CreateDirectory(folder);
        var staged = Path.Combine(folder, AttemptFileCollector.StagedName(path));
        File.WriteAllText(staged, content);
        return new StepOutcome(Outcome.Succeeded, OutputsJson: $$$"""{"rows":{"path":"{{{path}}}","row_count":1}}""")
        {
            Files = [new FileEntry { Path = path, SizeBytes = new FileInfo(staged).Length, Sha256 = Sha256(staged) }],
            FilesDirectory = folder,
        };
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(condition());
    }

    private sealed class FakeUploader : IAttemptFileUploader
    {
        public Exception? Failure { get; set; }

        public Dictionary<string, string> Uploaded { get; } = new(StringComparer.Ordinal);

        public Task<AckStatus> UploadAsync(AttemptRef attempt, FileEntry file, string localPath, CancellationToken cancellation)
        {
            if (Failure is { } failure)
            {
                throw failure;
            }

            lock (Uploaded)
            {
                Uploaded[file.Path] = File.ReadAllText(localPath);
            }

            return Task.FromResult(AckStatus.Accepted);
        }
    }
}

/// <summary>The Python fixture with the output types a manifest would give.</summary>
internal sealed class TypedFixture(string stepFile, IReadOnlyDictionary<string, string>? outputTypes) : IStepProgramResolver
{
    public StepProgram Resolve(Dispatch dispatch) => new PythonFixture(stepFile).Resolve(dispatch) with { OutputTypes = outputTypes };
}
