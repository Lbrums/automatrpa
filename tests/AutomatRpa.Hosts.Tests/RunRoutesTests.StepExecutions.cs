extern alias CoreHost;

using System.Net;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Persistence;

namespace AutomatRpa.Hosts.Tests;

/// <summary>One step run alone from the IDE on the real core host (RF-025, CA-025.3, CA-025.4, DEC-132): with the
/// inputs captured from an earlier run or given by hand, only in the development environment. Values are fake.</summary>
public sealed partial class RunRoutesTests
{
    private string? StepInputs(string runId, string stepRunId)
    {
        var path = Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();
        using var store = RunStore.Open(new RunDataRoot(Data).RunDirectory(path));
        return store.Inputs(stepRunId);
    }

    private string StepRunOf(string runId, string node) =>
        Query($"SELECT id FROM step_runs WHERE run_id = '{runId}' AND node_id = '{node}';", r => r.GetString(0)).Single();

    [Fact]
    public async Task CA_025_4_a_step_runs_again_alone_with_the_inputs_captured_from_an_earlier_run_or_given_by_hand()
    {
        await Start();
        User("dev", "developer");
        var flowId = Flow("invoices", "folder-a");
        await StartAgent();
        var dev = await Login("dev");
        var earlier = await Trigger(dev, flowId, "Ana");
        await Eventually(() => State(earlier), s => s is "succeeded" or "failed", 90);
        Assert.Equal("succeeded", State(earlier));
        var sum = StepRunOf(earlier, "sum");

        var (status, body, response) = await Send(dev, HttpMethod.Post, "step-executions", new { flow = new { id = flowId }, version = 1, step = "sum", fromStepRun = sum });
        Assert.True(status == HttpStatusCode.Created, body?.ToJsonString());
        var again = (string)body!["id"]!;
        Assert.Equal(("ide", "sum"), ((string?)body["triggerKind"], (string?)body["isolatedStep"]));
        Assert.EndsWith($"/runs/{again}", response.Headers.Location!.ToString(), StringComparison.Ordinal);
        await Eventually(() => State(again), s => s is "succeeded" or "failed", 90);

        Assert.Equal("succeeded", State(again));
        // Only that step ran, with the very inputs of the earlier run; the rest of the flow did not.
        Assert.Equal(["sum"], Query($"SELECT node_id FROM step_runs WHERE run_id = '{again}';", r => r.GetString(0)));
        Assert.Equal(JsonNode.Parse(StepInputs(earlier, sum)!)!.ToJsonString(), JsonNode.Parse(StepInputs(again, StepRunOf(again, "sum"))!)!.ToJsonString());

        var (byHand, handBody, _) = await Send(dev, HttpMethod.Post, "step-executions", new { flow = new { id = flowId }, version = 1, step = "sum", inputs = new { a = "1.25", b = "2" } });
        Assert.True(byHand == HttpStatusCode.Created, handBody?.ToJsonString());
        var manual = (string)handBody!["id"]!;
        await Eventually(() => State(manual), s => s is "succeeded" or "failed", 90);
        Assert.Equal("succeeded", State(manual));
        Assert.Equal("""{"a":"1.25","b":"2"}""", StepInputs(manual, StepRunOf(manual, "sum")));
        Assert.Equal(1, Query($"SELECT count(*) FROM audit_events WHERE action = 'run.create' AND target_id = '{manual}' AND detail LIKE '%\"isolatedStep\":\"sum\"%';", r => r.GetInt32(0)).Single());

        // Refused before the queue: a wrong type, an undeclared or missing input, a node that is not a step of the
        // version, a step run of another step, and both or neither of inputs and fromStepRun.
        foreach (var refused in new object[]
        {
            new { flow = new { id = flowId }, version = 1, step = "sum", inputs = new { a = 1.25, b = "2" } },
            new { flow = new { id = flowId }, version = 1, step = "sum", inputs = new { a = "1", b = "2", c = "3" } },
            new { flow = new { id = flowId }, version = 1, step = "sum", inputs = new { a = "1" } },
            new { flow = new { id = flowId }, version = 1, step = "missing", inputs = new { a = "1", b = "2" } },
            new { flow = new { id = flowId }, version = 2, step = "sum", inputs = new { a = "1", b = "2" } },
            new { flow = new { id = flowId }, version = 1, step = "greet", fromStepRun = sum },
            new { flow = new { id = flowId }, version = 1, step = "sum", fromStepRun = sum, inputs = new { a = "1", b = "2" } },
            new { flow = new { id = flowId }, version = 1, step = "sum" },
        })
        {
            var (code, problem, _) = await Send(dev, HttpMethod.Post, "step-executions", refused);
            Assert.True(code == HttpStatusCode.UnprocessableEntity, $"{code} {problem?.ToJsonString()}");
        }

        var (unknown, _, _) = await Send(dev, HttpMethod.Post, "step-executions", new { flow = new { id = flowId }, version = 1, step = "sum", fromStepRun = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.NotFound, unknown);
        Assert.Equal(3, Query($"SELECT count(*) FROM runs WHERE flow_id = '{flowId}';", r => r.GetInt32(0)).Single());
    }

    [Fact]
    public async Task CA_025_3_a_step_run_from_the_ide_is_refused_outside_the_development_environment()
    {
        await Start("production");
        User("ops", "operator");
        var flowId = Flow("payments", "folder-a");
        var ops = await Login("ops");

        var (status, body, _) = await Send(ops, HttpMethod.Post, "step-executions", new { flow = new { id = flowId }, version = 1, step = "sum", inputs = new { a = "1", b = "2" } });

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("run.environment_not_allowed", (string?)body!["code"]);
        Assert.Equal(0, Query("SELECT count(*) FROM runs;", r => r.GetInt32(0)).Single());
    }
}
