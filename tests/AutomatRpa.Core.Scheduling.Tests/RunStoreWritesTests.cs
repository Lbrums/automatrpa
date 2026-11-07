using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>What the core keeps in each run's store and when (Data model, sections 7 and 8; D3: data first,
/// state after; RF-010, AP-07).</summary>
public sealed class RunStoreWritesTests
{
    private static string? StepState(SessionDatabase db, AttemptRef a) =>
        db.Scalar($"SELECT s.state FROM step_runs s JOIN attempts a ON a.step_run_id = s.id WHERE a.id = '{a.AttemptId}'") as string;

    private static string StepRun(SessionDatabase db, AttemptRef a) => (string)db.Scalar($"SELECT step_run_id FROM attempts WHERE id = '{a.AttemptId}'")!;

    [Fact]
    public void CA_010_1_a_run_is_created_with_its_store_and_parameters_before_it_is_queued()
    {
        using var db = new QueueDatabase();
        var queue = db.Queue();

        var id = queue.Enqueue(QueueDatabase.Request(RunPriority.Normal) with
        {
            Parameters = [new RunParameterValue("amount", "decimal", "\"10.50\"")],
        });

        var storePath = (string)db.Scalar($"SELECT store_path FROM runs WHERE id = '{id}'")!;
        using var store = RunStore.Open(new RunDataRoot(db.DataDirectory).RunDirectory(storePath));
        Assert.Equal(id, store.RunId);
        Assert.Equal("\"10.50\"", store.Parameters()["amount"].ValueJson);
        Assert.StartsWith("runs/2026/11/", storePath, StringComparison.Ordinal);
    }

    [Fact]
    public void CA_010_1_a_run_of_an_unknown_flow_version_is_neither_stored_nor_queued()
    {
        using var db = new QueueDatabase();

        Assert.Throws<ArgumentException>(() => db.Queue().Enqueue(QueueDatabase.Request(RunPriority.Normal) with { FlowVersionId = "nope" }));

        Assert.Equal(0L, db.Scalar("SELECT count(*) FROM runs"));
        Assert.False(Directory.Exists(Path.Combine(db.DataDirectory, "runs")));
    }

    [Fact]
    public void RF_010_the_outputs_of_a_successful_step_are_kept_in_the_run_store()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.Typed);
        const string outputs = """{"total":"10.50","at":"2026-11-05T09:00:00Z","tags":["a"]}""";

        db.Hub.Receive(session, SessionDatabase.Result("r-1", attempt, outputsJson: outputs));
        // The agent sends the same result again after a lost acknowledgement: nothing changes (ADR-007 rule 7).
        db.Hub.Receive(session, SessionDatabase.Result("r-1", attempt, outputsJson: """{"total":"99","at":"2026-11-05T09:00:00Z","tags":[]}"""));

        using var store = db.OpenRunStore();
        var kept = store.Outputs(StepRun(db, attempt));
        Assert.Equal(["at", "tags", "total"], kept.Keys);
        Assert.Equal(("decimal", "\"10.50\""), (kept["total"].Type, kept["total"].ValueJson));
        Assert.Equal("list<string>", kept["tags"].Type);
        Assert.Equal("succeeded", StepState(db, attempt));
    }

    [Fact]
    public void RF_003_the_error_of_a_failed_step_is_kept_with_its_category_message_and_details()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        var failure = SessionDatabase.Result("r-1", attempt, Outcome.Failed);
        failure.Result.FailureCategory = FailureCategory.Transient;
        failure.Result.Message = "the fake service said *** try later";
        failure.Result.DetailsJson = """{"status":503}""";

        db.Hub.Receive(session, failure);

        using var store = db.OpenRunStore();
        Assert.Equal(new AttemptError("transient", "the fake service said *** try later", """{"status":503}"""), store.Error(attempt.AttemptId));
        Assert.Empty(store.Outputs(StepRun(db, attempt)));
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("not json")]
    [InlineData("")]
    public void T_09_error_details_that_are_not_one_json_object_are_dropped(string details)
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        var failure = SessionDatabase.Result("r-1", attempt, Outcome.Failed);
        failure.Result.FailureCategory = FailureCategory.Permanent;
        failure.Result.Message = "broken";
        failure.Result.DetailsJson = details;

        db.Hub.Receive(session, failure);

        using var store = db.OpenRunStore();
        Assert.Equal("{}", store.Error(attempt.AttemptId)!.DetailsJson);
    }

    [Fact]
    public void CA_004_6_outputs_that_do_not_match_are_kept_as_an_error_with_the_mismatches_and_no_values()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session, SessionDatabase.Typed);

        db.Hub.Receive(session, SessionDatabase.Result("r-1", attempt, outputsJson: """{"total":10.5,"at":"2026-11-05T09:00:00Z","secretish":"FAKE-value"}"""));

        using var store = db.OpenRunStore();
        var error = store.Error(attempt.AttemptId)!;
        Assert.Equal(("permanent", "outputs_mismatch"), (error.Category, error.Message));
        var problems = JsonNode.Parse(error.DetailsJson)!["problems"]!.AsArray().Select(p => $"{p!["output"]}:{p["kind"]}:{p["expected"]}");
        Assert.Equal(["tags:missing:list<string>", "total:wrong_type:decimal", "secretish:undeclared:"], problems);
        Assert.DoesNotContain("FAKE-value", error.DetailsJson, StringComparison.Ordinal);
        Assert.Empty(store.Outputs(StepRun(db, attempt)));
    }

    [Fact]
    public void ADR_007_rule_6_a_stale_result_leaves_nothing_in_the_run_store()
    {
        using var db = new SessionDatabase();
        var a = db.Connect();
        var b = db.Connect("fp-agent-b");
        var attempt = db.Running(a, SessionDatabase.Typed);

        db.Hub.Receive(b, SessionDatabase.Result("from-b", attempt, outputsJson: """{"total":"1","at":"2026-11-05T09:00:00Z","tags":[]}"""));

        using var store = db.OpenRunStore();
        Assert.Empty(store.Outputs(StepRun(db, attempt)));
        Assert.Equal("running", StepState(db, attempt));
    }

    [Fact]
    public void RF_010_a_cancelled_step_leaves_no_error()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);

        db.Hub.Receive(session, SessionDatabase.Result("r-1", attempt, Outcome.Cancelled));

        using var store = db.OpenRunStore();
        Assert.Null(store.Error(attempt.AttemptId));
    }

    [Fact]
    public void RF_010_a_run_whose_store_is_gone_still_records_the_state()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(db.Data.RunDirectory("runs/run"), recursive: true);

        var ack = Assert.Single(db.Hub.Receive(session, SessionDatabase.Result("r-1", attempt))).ResultAck;

        // Section 8.2: the data has nowhere to go; the state still commits, and the core's recovery fails the run.
        Assert.Equal((AckStatus.Accepted, "succeeded"), (ack.Status, StepState(db, attempt)));
    }

    [Fact]
    public void ADR_009_attempt_logs_go_to_the_run_store_once_by_position()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        var logs = new RunStoreLogs(db.Connection, db.Data);
        var key = new AttemptKey(attempt.AttemptId, attempt.DispatchSeq);
        AttemptLogLine Line(ulong seq) => new(seq, DateTimeOffset.UnixEpoch, "warning", "stderr", $"line {seq}", seq == 2);

        Assert.Equal(1UL, logs.Append(key, [Line(1), Line(3)]));
        Assert.Equal(3UL, logs.Append(key, [Line(2), Line(1)]));
        Assert.Equal(0UL, logs.Append(new AttemptKey(attempt.AttemptId, attempt.DispatchSeq + 1), [Line(4)]));
        Assert.Equal(0UL, logs.Append(new AttemptKey("unknown", 1), [Line(1)]));

        using var store = db.OpenRunStore();
        var kept = store.Logs(attempt.AttemptId);
        Assert.Equal(["line 1", "line 2", "line 3"], kept.Select(l => l.Message));
        Assert.Equal(("warning", "stderr", true), (kept[1].Level, kept[1].Source, kept[1].Truncated));
    }

    [Fact]
    public void ADR_009_logs_of_a_run_without_a_store_are_not_acknowledged()
    {
        using var db = new SessionDatabase();
        var session = db.Connect();
        var attempt = db.Running(session);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(db.Data.RunDirectory("runs/run"), recursive: true);

        var stored = new RunStoreLogs(db.Connection, db.Data).Append(new AttemptKey(attempt.AttemptId, attempt.DispatchSeq),
            [new AttemptLogLine(1, DateTimeOffset.UnixEpoch, "info", "step", "x", false)]);

        Assert.Equal(0UL, stored);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("runs/../../outside")]
    [InlineData("/etc")]
    public void AP_04_a_store_path_cannot_leave_the_data_folder(string storePath)
    {
        var root = new RunDataRoot(Path.Combine(Path.GetTempPath(), "arp-data-root"));

        Assert.Throws<ArgumentException>(() => root.RunDirectory(storePath));
        Assert.EndsWith(Path.Combine("runs", "2026", "11", "x"), root.RunDirectory("runs/2026/11/x"), StringComparison.Ordinal);
    }
}
