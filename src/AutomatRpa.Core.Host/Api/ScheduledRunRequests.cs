using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Scheduling.Schedules;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Api;

/// <summary>The run request of a schedule's fire (RF-007): the flow's active version, the flow's default priority
/// and the schedule's parameters checked against that version as <c>POST /runs</c> checks them (CA-010.1). Reads on
/// the scheduler's connection, under its gate.</summary>
internal sealed class ScheduledRunRequests(SqliteConnection connection) : IScheduledRunRequests
{
    private readonly RunQueries queries = new(connection);

    /// <inheritdoc />
    public ScheduledRunRequest Resolve(ScheduleRecord schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var flow = queries.Flow(schedule.FlowId, null, null);
        if (flow?.ActiveVersionId is not { } active || queries.Version(flow.Id, active, null) is not { } version)
        {
            return new ScheduledRunRequest(null, "the flow has no active version");
        }

        var (values, problems) = RunParameters.Check(version.Content, JsonNode.Parse(schedule.ParametersJson) as JsonObject ?? []);
        if (problems.Count > 0)
        {
            return new ScheduledRunRequest(null, $"the parameters no longer fit version {version.Number} of the flow: {problems.ToJsonString()}");
        }

        var priority = flow.DefaultPriority switch { "high" => RunPriority.High, "low" => RunPriority.Low, _ => RunPriority.Normal };
        return new ScheduledRunRequest(
            new RunRequest(flow.EnvironmentId, flow.Id, version.Id, priority, TriggerKind.Schedule, $"schedule:{schedule.Name}", RunParameters.Hash(values), values,
                ScheduleId: schedule.Id),
            null);
    }
}
