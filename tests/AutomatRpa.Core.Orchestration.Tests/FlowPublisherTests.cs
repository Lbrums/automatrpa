using System.Text;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Flow.Catalog;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Tests;

/// <summary>RF-001: publishing a flow file as an immutable version (CA-001.1, Data model D4, Q-DM.7).</summary>
public class FlowPublisherTests
{
    private static readonly IStepTypeCatalog Catalog = new InMemoryStepTypeCatalog(
        Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Catalog"), "*.json").Select(f => StepTypeManifest.Parse(File.ReadAllText(f))));

    // The test source may be checked out with CRLF (Windows): the flow is always written here with LF.
    private static readonly string Flow = """
        schema: automatrpa/flow/v1
        id: daily_orders
        description: Fetches the orders of the day.
        steps:
          - id: fetch
            uses: http.request@1.1.0
            credentials: { auth: erp-api }
            with: { url: https://erp.example/orders }
          - id: notify
            uses: email.send@1.0.0
            credentials: { smtp: smtp-corp }
            with:
              to: team@example.com
              subject: "Status ${{ string(steps.fetch.outputs.status) }}"
        """.ReplaceLineEndings("\n");

    private static FlowPublishRequest Request(string text, string folder = "folder-test") =>
        new("env-test", folder, "daily_orders.flow.yaml", Encoding.UTF8.GetBytes(text), FlowOrigin.Cli, "tester");

    private static FlowPublisher Publisher(OrchestrationDatabase db) => new(db.Connection, Catalog, db.Clock);

    [Fact]
    public void CA_001_1_a_valid_flow_is_accepted_and_gets_an_immutable_version_id()
    {
        using var db = new OrchestrationDatabase();

        var published = Publisher(db).Publish(Request(Flow.Replace("\n", "\r\n", StringComparison.Ordinal)));

        Assert.True(published.IsPublished);
        Assert.True(published.Created);
        Assert.Empty(published.Diagnostics);
        Assert.Equal(1, published.VersionNumber);
        Assert.True(Guid.TryParse(published.VersionId, out var id) && id.Version == 7);
        Assert.Equal(Flow, (string)db.Scalar($"SELECT content FROM flow_versions WHERE id = '{published.VersionId}'")!);
        Assert.Equal(published.ContentHash, db.Scalar($"SELECT content_hash FROM flow_versions WHERE id = '{published.VersionId}'"));
        Assert.Equal("cli", db.Scalar($"SELECT origin FROM flow_versions WHERE id = '{published.VersionId}'"));
        Assert.Equal("daily_orders", db.Scalar($"SELECT flow_key FROM flows WHERE id = '{published.FlowId}'"));

        // Immutable in the database itself (Data model D4).
        var update = Assert.Throws<SqliteException>(() => db.Execute($"UPDATE flow_versions SET content = 'x' WHERE id = '{published.VersionId}'"));
        Assert.Contains("CA-001.1", update.Message, StringComparison.Ordinal);
        Assert.Throws<SqliteException>(() => db.Execute($"DELETE FROM flow_versions WHERE id = '{published.VersionId}'"));
    }

    [Fact]
    public void CA_001_1_the_same_content_again_returns_the_same_version()
    {
        using var db = new OrchestrationDatabase();
        var first = Publisher(db).Publish(Request(Flow));

        var again = Publisher(db).Publish(Request(Flow));

        Assert.False(again.Created);
        Assert.Equal((first.VersionId, first.VersionNumber, first.FlowId), (again.VersionId, again.VersionNumber, again.FlowId));
        Assert.Equal(1L, db.Count($"SELECT count(*) FROM flow_versions WHERE flow_id = '{first.FlowId}'"));
    }

    [Fact]
    public void CA_001_1_a_changed_flow_gets_a_new_version_and_the_old_one_stays()
    {
        using var db = new OrchestrationDatabase();
        var first = Publisher(db).Publish(Request(Flow));
        db.Clock.Now = db.Clock.Now.AddMinutes(1);

        var second = Publisher(db).Publish(Request(Flow.Replace("Fetches the orders of the day.", "Fetches today's orders.", StringComparison.Ordinal), "other-folder"));

        Assert.True(second.Created);
        Assert.Equal(2, second.VersionNumber);
        Assert.Equal(first.FlowId, second.FlowId);
        Assert.NotEqual(first.VersionId, second.VersionId);
        Assert.NotEqual(first.ContentHash, second.ContentHash);
        Assert.Equal(Flow, (string)db.Scalar($"SELECT content FROM flow_versions WHERE id = '{first.VersionId}'")!);
        Assert.Equal("folder-test", db.Scalar($"SELECT folder_id FROM flows WHERE id = '{first.FlowId}'"));
    }

    [Fact]
    public void RF_001_an_invalid_flow_writes_nothing()
    {
        using var db = new OrchestrationDatabase();
        var flows = db.Count("SELECT count(*) FROM flows");

        var refused = Publisher(db).Publish(Request(Flow.Replace("http.request@1.1.0", "http.request@9.0.0", StringComparison.Ordinal)));

        Assert.False(refused.IsPublished);
        Assert.Equal("flow.unknown_step_version", Assert.Single(refused.Diagnostics).Code);
        Assert.Equal(flows, db.Count("SELECT count(*) FROM flows"));
        Assert.Equal(1L, db.Count("SELECT count(*) FROM flow_versions"));
    }

    [Fact]
    public void RF_001_the_version_records_what_it_uses()
    {
        using var db = new OrchestrationDatabase();

        var published = Publisher(db).Publish(Request(Flow));

        using var command = db.Connection.CreateCommand();
        command.CommandText = $"SELECT kind || ':' || name || '@' || version FROM flow_version_refs WHERE flow_version_id = '{published.VersionId}' ORDER BY 1";
        using var reader = command.ExecuteReader();
        var refs = new List<string>();
        while (reader.Read())
        {
            refs.Add(reader.GetString(0));
        }

        Assert.Equal(["credential:erp-api@", "credential:smtp-corp@", "step_type:email.send@1.0.0", "step_type:http.request@1.1.0"], refs);
    }

    [Fact]
    public void RF_001_requests_are_checked()
    {
        using var db = new OrchestrationDatabase();
        var publisher = Publisher(db);

        Assert.Throws<ArgumentException>(() => publisher.Publish(Request(Flow) with { CreatedBy = " " }));
        Assert.Throws<ArgumentNullException>(() => publisher.Publish(null!));
    }
}
