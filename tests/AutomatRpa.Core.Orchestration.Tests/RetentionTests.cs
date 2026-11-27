using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Orchestration.Runs;
using Harness = AutomatRpa.Core.Orchestration.Tests.BlockEngineTests.Harness;

namespace AutomatRpa.Core.Orchestration.Tests;

/// <summary>Configuration values in expressions and the three retention levels of run data (RF-010, RNF-016,
/// DEC-79, Data model section 9).</summary>
public sealed class RetentionTests
{
    private const string Yaml = """
        schema: automatrpa/flow/v1
        id: kept
        steps:
          - id: work
            uses: test.work@1.0.0
            with: { name: '${{ config.base_url + "/x" }}' }
        """;

    private sealed class FixedRetention(RunRetention value) : IRetentionSettings
    {
        public RunRetention Retention(string environmentId) => value;
    }

    private sealed class Trail : IAuditTrail
    {
        public List<AuditEntry> Entries { get; } = [];

        public long Append(AuditEntry entry)
        {
            Entries.Add(entry);
            return Entries.Count;
        }
    }

    private static string Finished(Harness h)
    {
        var run = h.Start(Yaml);
        h.Finish(Harness.Ready(h.Engine.Advance(run), "work"));
        h.Engine.Advance(run);
        Assert.Equal("succeeded", h.RunState(run));
        return run;
    }

    [Fact]
    public void RF_010_a_flow_reads_the_configuration_values_of_its_environment()
    {
        using var h = new Harness();
        h.Config["base_url"] = "\"https://erp.example.test\"";
        var run = h.Start(Yaml);

        var step = Harness.Ready(h.Engine.Advance(run), "work");

        Assert.Equal("https://erp.example.test/x", (string?)JsonNode.Parse(step.InputsJson)!["name"]);
    }

    [Fact]
    public void CA_010_5_after_the_retention_the_run_data_is_gone_from_disk_and_the_history_keeps_the_summary()
    {
        using var h = new Harness();
        h.Config["base_url"] = "\"u\"";
        var run = Finished(h);
        var directory = h.Data.RunDirectory((string)h.Db.Scalar($"SELECT store_path FROM runs WHERE id = '{run}'")!);
        Assert.True(Directory.Exists(directory));
        var trail = new Trail();
        var purge = new RunPurge(h.Db.Connection, h.Data, h.Db.Clock, new FixedRetention(new RunRetention(TimeSpan.FromDays(1), TimeSpan.FromDays(2), TimeSpan.FromDays(3))), trail);

        Assert.Equal(new PurgeResult(0, 0, 0), purge.Pass());
        Assert.NotNull(h.Db.Scalar($"SELECT data_expires_at FROM runs WHERE id = '{run}'"));

        h.Db.Clock.Now += TimeSpan.FromDays(1);
        Assert.Equal(new PurgeResult(1, 0, 0), purge.Pass());
        Assert.False(Directory.Exists(directory));
        Assert.NotNull(h.Db.Scalar($"SELECT data_purged_at FROM runs WHERE id = '{run}'"));
        Assert.Equal(1L, h.Db.Scalar($"SELECT count(*) FROM step_runs WHERE run_id = '{run}'"));

        h.Db.Clock.Now += TimeSpan.FromDays(1);
        Assert.Equal(new PurgeResult(0, 1, 0), purge.Pass());
        Assert.Equal(0L, h.Db.Scalar($"SELECT count(*) FROM step_runs WHERE run_id = '{run}'"));
        Assert.Equal(0L, h.Db.Scalar($"SELECT count(*) FROM state_transitions WHERE run_id = '{run}'"));
        Assert.Equal("succeeded", h.RunState(run));

        h.Db.Clock.Now += TimeSpan.FromDays(1);
        Assert.Equal(new PurgeResult(0, 0, 1), purge.Pass());
        Assert.Null(h.RunState(run));
        Assert.Equal(["run.data_purged", "run.detail_purged", "run.summary_purged"], trail.Entries.Select(e => e.Action));
        Assert.All(trail.Entries, e => Assert.Equal(run, e.TargetId));
    }

    [Fact]
    public void CA_010_5_a_running_run_is_never_purged()
    {
        using var h = new Harness();
        h.Config["base_url"] = "\"u\"";
        var run = h.Start(Yaml);
        var purge = new RunPurge(h.Db.Connection, h.Data, h.Db.Clock, new FixedRetention(new RunRetention(TimeSpan.FromDays(1), TimeSpan.FromDays(1), TimeSpan.FromDays(1))), new Trail());

        h.Db.Clock.Now += TimeSpan.FromDays(400);

        Assert.Equal(new PurgeResult(0, 0, 0), purge.Pass());
        Assert.Equal("running", h.RunState(run));
    }
}
