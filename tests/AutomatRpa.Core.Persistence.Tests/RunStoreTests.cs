using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Persistence.Tests;

/// <summary>The run store of one run (Data model, sections 7 and 8; AP-07, RF-010): creation, idempotent writes,
/// immutable outputs and exact log positions.</summary>
public sealed class RunStoreTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly string root = Directory.CreateTempSubdirectory("arp-runstore-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    private string Dir(string name = "run-1") => Path.Combine(root, "runs", "2026", "11", name);

    private RunStore Create(string run = "run-1", params RunParameter[] parameters) =>
        RunStore.Create(Dir(run), run, "sample", 3, At, parameters);

    [Fact]
    public void RF_010_a_run_store_is_created_with_the_schema_its_identity_and_its_parameters()
    {
        using (var store = Create("run-1", new RunParameter("amount", "decimal", "\"10.50\""), new RunParameter("dry", "bool", "true")))
        {
            Assert.Equal("run-1", store.RunId);
        }

        using var reopened = RunStore.Open(Dir());
        Assert.Equal(["amount", "dry"], reopened.Parameters().Keys);
        Assert.Equal("\"10.50\"", reopened.Parameters()["amount"].ValueJson);
        using var raw = new SqliteConnection($"Data Source={Path.Combine(Dir(), RunStore.FileName)}");
        raw.Open();
        using var version = raw.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Assert.Equal((long)RunStore.SchemaVersion, version.ExecuteScalar());
    }

    [Fact]
    public void ADR_007_creating_the_store_again_after_a_crash_changes_nothing()
    {
        Create("run-1", new RunParameter("amount", "decimal", "\"1\"")).Dispose();

        using var again = Create("run-1", new RunParameter("amount", "decimal", "\"999\""));

        Assert.Equal("\"1\"", again.Parameters()["amount"].ValueJson);
    }

    [Fact]
    public void RF_010_a_directory_that_holds_another_run_is_refused()
    {
        RunStore.Create(Dir(), "run-1", "sample", 1, At, []).Dispose();

        Assert.Throws<InvalidOperationException>(() => RunStore.Create(Dir(), "run-2", "sample", 1, At, []));
    }

    [Fact]
    public void RF_010_a_run_without_a_store_cannot_be_opened()
    {
        Assert.Throws<FileNotFoundException>(() => RunStore.Open(Dir("missing")));
    }

    [Fact]
    public void RF_010_a_store_of_an_unknown_schema_version_is_refused()
    {
        Create().Dispose();
        using (var raw = new SqliteConnection($"Data Source={Path.Combine(Dir(), RunStore.FileName)}"))
        {
            raw.Open();
            using var bump = raw.CreateCommand();
            bump.CommandText = "PRAGMA user_version = 2;";
            bump.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        Assert.Throws<InvalidOperationException>(() => RunStore.Open(Dir()));
        Assert.Throws<InvalidOperationException>(() => Create());
    }

    [Fact]
    public void CA_010_2_outputs_are_immutable_and_written_once_per_name()
    {
        using var store = Create();

        store.WriteOutputs("step-1", [new StepOutputValue("total", "decimal", "\"10.50\""), new StepOutputValue("tags", "list<string>", "[\"a\"]")]);
        store.WriteOutputs("step-1", [new StepOutputValue("total", "decimal", "\"99\"")]);

        var outputs = store.Outputs("step-1");
        Assert.Equal(("\"10.50\"", "[\"a\"]"), (outputs["total"].ValueJson, outputs["tags"].ValueJson));
        Assert.Empty(store.Outputs("step-2"));
    }

    [Fact]
    public void RF_003_an_attempt_error_is_kept_once_after_masking()
    {
        using var store = Create();

        store.WriteAttemptError("attempt-1", new AttemptError("transient", "the service said *** try later", ""), At);
        store.WriteAttemptError("attempt-1", new AttemptError("permanent", "a second report", "{\"x\":1}"), At);

        Assert.Equal(new AttemptError("transient", "the service said *** try later", "{}"), store.Error("attempt-1"));
        Assert.Null(store.Error("attempt-2"));
    }

    [Fact]
    public void ADR_009_log_lines_are_stored_once_by_position_and_acknowledged_up_to_the_first_gap()
    {
        using var store = Create();
        RunLogLine Line(long seq) => new(seq, At, "info", "step", $"line {seq}", false);

        Assert.Equal(2L, store.AppendLogs("attempt-1", [Line(1), Line(2), Line(4)]));
        Assert.Equal(5L, store.AppendLogs("attempt-1", [Line(3), Line(5), Line(2), Line(0)]));
        Assert.Equal(0L, store.AppendLogs("attempt-2", [Line(2)]));

        Assert.Equal([1L, 2, 3, 4, 5], store.Logs("attempt-1").Select(l => l.Seq));
        Assert.Equal([4L, 5], store.Logs("attempt-1", afterSeq: 3).Select(l => l.Seq));
    }

    [Fact]
    public void T_09_untrusted_text_is_stored_as_data()
    {
        using var store = Create();
        const string hostile = "x'); DROP TABLE step_outputs; --\nevent: reset";

        store.AppendLogs("attempt-1", [new RunLogLine(1, At, "error", "stderr", hostile, true)]);
        store.WriteOutputs("step-1", [new StepOutputValue("note", "string", System.Text.Json.JsonSerializer.Serialize(hostile))]);

        Assert.Equal((hostile, true), (store.Logs("attempt-1")[0].Message, store.Logs("attempt-1")[0].Truncated));
        Assert.Contains("DROP TABLE", store.Outputs("step-1")["note"].ValueJson, StringComparison.Ordinal);
    }
}
