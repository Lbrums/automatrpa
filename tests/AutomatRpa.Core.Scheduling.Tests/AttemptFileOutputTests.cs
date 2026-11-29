using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>Table and artifact outputs reach the run (RF-010, CA-010.3, CA-004.6, DEC-39): the agent uploads the
/// files of the current attempt, the result names them with their size and hash, and the core loads each table into
/// <c>run.db</c> with its rows checked against the manifest's columns, registers each artifact and moves its file,
/// all before the states commit (Data model D3).</summary>
public sealed class AttemptFileOutputTests
{
    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Chunks(byte[] bytes)
    {
        for (var offset = 0; offset < bytes.Length; offset += 256 * 1024)
        {
            await Task.Yield();
            yield return bytes.AsMemory(offset, Math.Min(256 * 1024, bytes.Length - offset));
        }
    }

    private static Task<AttemptFileStatus> Upload(SessionDatabase db, AttemptRef attempt, string path, byte[] bytes, AttemptFileLimits? limits = null, string? sha = null) =>
        new RunStoreFiles(db.Connection, db.Data, limits).PutAsync(new AttemptKey(attempt.AttemptId, attempt.DispatchSeq), path, bytes.Length, sha ?? Sha256(bytes), Chunks(bytes),
            TestContext.Current.CancellationToken);

    private static FileEntry Entry(string path, byte[] bytes) => new() { Path = path, SizeBytes = bytes.Length, Sha256 = Sha256(bytes) };

    /// <summary>Rows of the test table: n, label, amount, ok; about 70 bytes each.</summary>
    private static byte[] Table(int rows, Func<int, string>? row = null)
    {
        var text = new StringBuilder();
        for (var i = 1; i <= rows; i++)
        {
            text.Append(row?.Invoke(i) ?? string.Create(CultureInfo.InvariantCulture, $"[{i},\"label {i} {new string('x', 40)}\",\"{i}.50\",{(i % 2 == 0 ? "true" : "false")}]")).Append('\n');
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static AgentMessage Result(string id, AttemptRef attempt, string outputs, params FileEntry[] files)
    {
        var message = SessionDatabase.Result(id, attempt, outputsJson: outputs);
        message.Result.Files.AddRange(files);
        return message;
    }

    private static string StepRun(SessionDatabase db, AttemptRef a) => (string)db.Scalar($"SELECT step_run_id FROM attempts WHERE id = '{a.AttemptId}'")!;

    private static (string? State, string? Category) Step(SessionDatabase db, AttemptRef a) =>
        ((string?)db.Scalar($"SELECT s.state FROM step_runs s JOIN attempts a ON a.step_run_id = s.id WHERE a.id = '{a.AttemptId}'"),
         (string?)db.Scalar($"SELECT s.failure_category FROM step_runs s JOIN attempts a ON a.step_run_id = s.id WHERE a.id = '{a.AttemptId}'"));

    [Fact]
    public async Task CA_010_3_a_table_above_the_message_limit_is_delivered_as_an_artifact_without_author_action()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.WithFiles);
        var table = Table(30000);
        var report = new byte[] { 0, 1, 2, 3, 255 };
        Assert.True(table.Length > 2 * 1024 * 1024, "the table is above the inline limit and the message limit");

        Assert.Equal(AttemptFileStatus.Accepted, await Upload(db, attempt, "rows.jsonl", table));
        Assert.Equal(AttemptFileStatus.Accepted, await Upload(db, attempt, "out/report.bin", report));
        var result = Result("r-1", attempt, """{"rows":{"path":"rows.jsonl","row_count":30000},"report":{"path":"out/report.bin"},"text":"done"}""",
            Entry("rows.jsonl", table), Entry("out/report.bin", report));
        var ack = db.Hub.Receive(session, result);

        Assert.Equal(AckStatus.Accepted, ack.Single().ResultAck.Status);
        Assert.Equal(("succeeded", (string?)null), Step(db, attempt));
        var runDirectory = db.Data.RunDirectory("runs/run");
        using (var store = db.OpenRunStore())
        {
            var outputs = store.Outputs(StepRun(db, attempt));
            var tableName = outputs["rows"].TableName!;
            Assert.Matches("^t_[0-9]+$", tableName);
            Assert.Equal(30000L, (long)JsonNode.Parse(outputs["rows"].ValueJson)!["row_count"]!);
            Assert.Equal(30000L, store.Tables(StepRun(db, attempt))["rows"].RowCount);
            var rows = store.TableRows(tableName);
            Assert.Equal(30000, rows.Count);
            Assert.Equal(new object?[] { 2L, "label 2 " + new string('x', 40), "2.50", 1L }, rows[1]);
            Assert.Contains("\"name\":\"amount\",\"type\":\"decimal\"", store.Tables(StepRun(db, attempt))["rows"].ColumnsJson, StringComparison.Ordinal);

            var artifactId = outputs["report"].ArtifactId!;
            Assert.Equal(artifactId, (string?)JsonNode.Parse(outputs["report"].ValueJson)!["artifact_id"]);
            var artifact = store.Artifacts()[artifactId];
            Assert.Equal(("report", "file", 5L, Sha256(report)), (artifact.Name, artifact.Kind, artifact.SizeBytes, artifact.Sha256));
            Assert.Equal(report, File.ReadAllBytes(Path.Combine(runDirectory, "artifacts", artifactId)));
            Assert.Equal("\"done\"", outputs["text"].ValueJson);
        }

        // The staging folder is gone, and the same result sent again changes nothing (ADR-007 rule 7).
        Assert.False(Directory.Exists(Path.Combine(runDirectory, "attempt-files", Guid.Parse(attempt.AttemptId).ToString("N"))));
        Assert.Equal(AckStatus.Duplicate, db.Hub.Receive(session, result).Single().ResultAck.Status);
        using var again = db.OpenRunStore();
        Assert.Single(again.Tables(StepRun(db, attempt)));
    }

    [Fact]
    public async Task RF_010_a_result_recorded_again_after_a_crash_finds_its_table_and_artifacts_already_stored()
    {
        // Data model D3, section 8.2: the core wrote the run store and fell before the states committed. The agent
        // sends the result again; the staged files are gone, the run store has them.
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.WithFiles);
        var table = Table(10);
        await Upload(db, attempt, "rows.jsonl", table);
        await Upload(db, attempt, "report.bin", [7]);
        var outputs = """{"rows":{"path":"rows.jsonl","row_count":10},"report":{"path":"report.bin"},"text":"t"}""";
        using (PlatformDatabase.BeginShared(db.Connection))
        {
            // The platform transaction never commits: the crash.
            db.Hub.Receive(session, Result("r-1", attempt, outputs, Entry("rows.jsonl", table), Entry("report.bin", [7])));
        }

        Assert.Equal(("running", (string?)null), Step(db, attempt));

        var ack = db.Hub.Receive(session, Result("r-1", attempt, outputs, Entry("rows.jsonl", table), Entry("report.bin", [7])));

        Assert.Equal(AckStatus.Accepted, ack.Single().ResultAck.Status);
        Assert.Equal(("succeeded", (string?)null), Step(db, attempt));
        using var store = db.OpenRunStore();
        Assert.Equal(10L, store.Tables(StepRun(db, attempt))["rows"].RowCount);
        Assert.Single(store.Artifacts());
    }

    [Fact]
    public async Task CA_004_6_a_table_row_of_the_wrong_type_fails_the_attempt_as_permanent_with_its_row_and_column()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.WithFiles);
        var table = Table(3, i => i == 2 ? "[\"FAKE-personal-value\",\"b\",\"1.00\",true]" : $"[{i},\"a\",\"1.00\",false]");
        var report = new byte[] { 1 };
        await Upload(db, attempt, "rows.jsonl", table);
        await Upload(db, attempt, "report.bin", report);

        db.Hub.Receive(session, Result("r-1", attempt, """{"rows":{"path":"rows.jsonl","row_count":3},"report":{"path":"report.bin"},"text":"t"}""",
            Entry("rows.jsonl", table), Entry("report.bin", report)));

        Assert.Equal(("failed", "permanent"), Step(db, attempt));
        using var store = db.OpenRunStore();
        var error = store.Error(attempt.AttemptId)!;
        Assert.Equal("outputs_mismatch", error.Message);
        var problem = JsonNode.Parse(error.DetailsJson)!["problems"]![0]!;
        Assert.Equal(("rows", "wrong_type", 2L, 1L), ((string?)problem["output"], (string?)problem["kind"], (long)problem["row"]!, (long)problem["column"]!));
        // Never the value (T-09), and nothing of the step's outputs was kept.
        Assert.DoesNotContain("FAKE-personal-value", error.DetailsJson, StringComparison.Ordinal);
        Assert.Empty(store.Outputs(StepRun(db, attempt)));
        Assert.Empty(store.Tables(StepRun(db, attempt)));
        Assert.Empty(store.Artifacts());
    }

    [Theory]
    [InlineData("[1,\"a\",\"1.00\"]", 3, "wrong_arity")]
    [InlineData("[1,\"a\",\"1,00\",true]", 3, "wrong_type")]
    [InlineData("{\"n\":1}", 3, "not_a_row")]
    [InlineData("[1,\"a\",\"1.00\",true]", 7, "row_count")]
    public async Task CA_004_6_rows_that_do_not_match_the_columns_or_the_row_count_fail_as_permanent(string second, int announced, string kind)
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.WithFiles);
        var table = Table(3, i => i == 2 ? second : $"[{i},\"a\",\"1.00\",false]");
        await Upload(db, attempt, "rows.jsonl", table);
        await Upload(db, attempt, "report.bin", [1]);

        db.Hub.Receive(session, Result("r-1", attempt, $$"""{"rows":{"path":"rows.jsonl","row_count":{{announced}}},"report":{"path":"report.bin"},"text":"t"}""",
            Entry("rows.jsonl", table), Entry("report.bin", [1])));

        Assert.Equal(("failed", "permanent"), Step(db, attempt));
        using var store = db.OpenRunStore();
        Assert.Equal(kind, (string?)JsonNode.Parse(store.Error(attempt.AttemptId)!.DetailsJson)!["problems"]![0]!["kind"]);
    }

    [Fact]
    public async Task CA_010_3_an_output_over_the_inline_limit_arrives_as_an_artifact_checked_as_its_declared_type()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.WithFiles);
        var text = Encoding.UTF8.GetBytes(JsonValue.Create(new string('y', 2 * 1024 * 1024)).ToJsonString());
        var table = Table(1);
        await Upload(db, attempt, "rows.jsonl", table);
        await Upload(db, attempt, "report.bin", [1]);
        await Upload(db, attempt, "automatrpa-output-text.json", text);
        var result = Result("r-1", attempt,
            """{"rows":{"path":"rows.jsonl","row_count":1},"report":{"path":"report.bin"},"text":{"path":"automatrpa-output-text.json","name":"text","media_type":"application/json"}}""",
            Entry("rows.jsonl", table), Entry("report.bin", [1]), Entry("automatrpa-output-text.json", text));
        result.Result.SpilledOutputs.Add("text");

        db.Hub.Receive(session, result);

        Assert.Equal(("succeeded", (string?)null), Step(db, attempt));
        using var store = db.OpenRunStore();
        var output = store.Outputs(StepRun(db, attempt))["text"];
        Assert.Equal("artifact", output.Type);
        Assert.Equal(text, File.ReadAllBytes(Path.Combine(db.Data.RunDirectory("runs/run"), "artifacts", output.ArtifactId!)));
        Assert.Equal("application/json", store.Artifacts()[output.ArtifactId!].MediaType);
    }

    [Fact]
    public async Task CA_010_3_an_output_delivered_as_an_artifact_that_is_not_of_its_type_fails_as_permanent()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.WithFiles);
        var notText = "12345"u8.ToArray();
        var table = Table(1);
        await Upload(db, attempt, "rows.jsonl", table);
        await Upload(db, attempt, "report.bin", [1]);
        await Upload(db, attempt, "big.json", notText);
        var result = Result("r-1", attempt, """{"rows":{"path":"rows.jsonl","row_count":1},"report":{"path":"report.bin"},"text":{"path":"big.json"}}""",
            Entry("rows.jsonl", table), Entry("report.bin", [1]), Entry("big.json", notText));
        result.Result.SpilledOutputs.Add("text");

        db.Hub.Receive(session, result);

        Assert.Equal(("failed", "permanent"), Step(db, attempt));
    }

    [Fact]
    public void RF_010_a_result_naming_a_file_that_was_not_uploaded_fails_as_internal()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.WithFiles);
        var table = Table(1);

        db.Hub.Receive(session, Result("r-1", attempt, """{"rows":{"path":"rows.jsonl","row_count":1},"report":{"path":"report.bin"},"text":"t"}""",
            Entry("rows.jsonl", table), Entry("report.bin", [1])));

        Assert.Equal(("failed", "internal"), Step(db, attempt));
        using var store = db.OpenRunStore();
        Assert.Equal("attempt_files_missing", store.Error(attempt.AttemptId)!.Message);
    }

    [Fact]
    public async Task RF_010_an_upload_is_checked_against_its_size_hash_path_and_limits_and_only_the_owner_may_upload()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.WithFiles);
        var bytes = "content"u8.ToArray();

        Assert.Equal(AttemptFileStatus.Invalid, await Upload(db, attempt, "a.bin", bytes, sha: new string('0', 64)));
        Assert.Equal(AttemptFileStatus.Invalid, await Upload(db, attempt, "../a.bin", bytes));
        Assert.Equal(AttemptFileStatus.Invalid, await Upload(db, attempt, ".hidden", bytes));
        Assert.Equal(AttemptFileStatus.TooLarge, await Upload(db, attempt, "a.bin", bytes, new AttemptFileLimits { MaxFileBytes = 3 }));
        Assert.Equal(AttemptFileStatus.Accepted, await Upload(db, attempt, "a.bin", bytes, new AttemptFileLimits { MaxAttemptBytes = 10 }));
        Assert.Equal(AttemptFileStatus.TooLarge, await Upload(db, attempt, "b.bin", bytes, new AttemptFileLimits { MaxAttemptBytes = 10 }));
        // The same path again replaces the copy: it does not count twice.
        Assert.Equal(AttemptFileStatus.Accepted, await Upload(db, attempt, "a.bin", bytes, new AttemptFileLimits { MaxAttemptBytes = 10 }));
        Assert.Equal(AttemptFileStatus.Stale, await Upload(db, new AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 99 }, "a.bin", bytes));

        // Rule 6: only the current attempt of the agent takes files.
        var key = new AttemptKey(attempt.AttemptId, attempt.DispatchSeq);
        Assert.True(db.Hub.OwnsAttempt("agent-a", key));
        Assert.False(db.Hub.OwnsAttempt("agent-b", key));
        Assert.False(db.Hub.OwnsAttempt("agent-a", key with { DispatchSeq = attempt.DispatchSeq + 1 }));
    }

    [Fact]
    public async Task RF_010_a_file_that_takes_its_run_over_the_run_disk_quota_is_refused()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.WithFiles);
        var run = db.Data.RunDirectory("runs/run");
        var used = Directory.EnumerateFiles(run, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        var bytes = "content"u8.ToArray();
        var limits = new AttemptFileLimits { MaxRunBytes = used + bytes.Length };

        Assert.Equal(AttemptFileStatus.Accepted, await Upload(db, attempt, "a.bin", bytes, limits));
        // The same path again replaces its copy; another file goes over the run's quota.
        Assert.Equal(AttemptFileStatus.Accepted, await Upload(db, attempt, "a.bin", bytes, limits));
        Assert.Equal(AttemptFileStatus.TooLarge, await Upload(db, attempt, "b.bin", bytes, limits));
        Assert.Equal(AttemptFileStatus.Accepted, await Upload(db, attempt, "b.bin", bytes, new AttemptFileLimits { MaxRunBytes = 0 }));
    }

    [Fact]
    public async Task RF_010_a_failed_attempt_keeps_none_of_its_files()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.WithFiles);
        await Upload(db, attempt, "rows.jsonl", Table(1));
        var failure = Result("r-1", attempt, "{}", Entry("rows.jsonl", Table(1)));
        failure.Result.Outcome = Outcome.Failed;
        failure.Result.FailureCategory = FailureCategory.Transient;

        db.Hub.Receive(session, failure);

        Assert.False(Directory.Exists(Path.Combine(db.Data.RunDirectory("runs/run"), "attempt-files", Guid.Parse(attempt.AttemptId).ToString("N"))));
    }
}
