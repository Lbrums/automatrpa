using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Orchestration.Idempotency;
using AutomatRpa.Core.Orchestration.Queue;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Flow;
using AutomatRpa.Flow.Semantics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomatRpa.Core.Host.Api;

/// <summary>What the run, log and event routes work on, given by the host.</summary>
/// <param name="Connection">A platform database connection of the routes; every use takes its gate.</param>
/// <param name="DataDirectory">The data folder, where the run stores live (Data model, section 7).</param>
/// <param name="Events">The real-time publisher, started by the host and disposed with it (ADR-009).</param>
/// <param name="Clock">The clock.</param>
public sealed record RunRouteServices(SqliteConnection Connection, string DataDirectory, RunEventHub Events, TimeProvider Clock)
{
    /// <summary>How long an <c>Idempotency-Key</c> holds (API specification, section 2.6: at least 24 hours,
    /// provisional).</summary>
    public TimeSpan IdempotencyLifetime { get; init; } = TimeSpan.FromHours(24);
}

/// <summary>The routes of runs, step runs, attempts, their logs and the real-time events of the public API
/// (RF-008, RF-015, RF-017, ADR-009; API specification, sections 4.4, 4.9 and 5). Every route authorizes against
/// the environment and the current folder of the run's flow: a resource the caller does not see answers 404, a
/// missing permission on a visible one 403 (section 2.4). Step output (log lines) is untrusted: it leaves only as
/// JSON text (T-09).</summary>
public static partial class RunRoutes
{
    /// <summary>The permission of each operation, as <c>x-permission</c> in the OpenAPI document (CA-017.1, CA-019.1).</summary>
    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /runs"] = Identity.Permissions.HistoryView,
        ["POST /runs"] = Identity.Permissions.RunTrigger,
        ["POST /step-executions"] = Identity.Permissions.RunTrigger,
        ["GET /runs/{runId}"] = Identity.Permissions.HistoryView,
        ["POST /runs/{runId}/cancel"] = Identity.Permissions.RunControl,
        ["POST /runs/{runId}/resume"] = Identity.Permissions.RunControl,
        ["GET /runs/{runId}/step-runs"] = Identity.Permissions.HistoryView,
        ["GET /step-runs/{stepRunId}"] = Identity.Permissions.HistoryView,
        ["GET /attempts/{attemptId}"] = Identity.Permissions.HistoryView,
        ["GET /attempts/{attemptId}/logs"] = Identity.Permissions.DataView,
        ["GET /attempts/{attemptId}/logs/stream"] = Identity.Permissions.DataView,
        ["GET /events"] = Identity.Permissions.HistoryView,
        ["GET /runs/{runId}/artifacts"] = Identity.Permissions.DataView,
        ["GET /artifacts/{artifactId}"] = Identity.Permissions.DataView,
        ["GET /artifacts/{artifactId}/content"] = Identity.Permissions.DataView,
    };

    /// <summary>The first bytes of every PNG file (ISO/IEC 15948).</summary>
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly HashSet<string> RunStates = new(StateMachine.RunStates, StringComparer.Ordinal);
    private static readonly HashSet<string> TriggerKinds = new(StringComparer.Ordinal) { "manual", "schedule", "api", "subflow", "retry_run", "ide" };
    private static readonly HashSet<string> LogLevels = new(StringComparer.Ordinal) { "debug", "info", "warning", "error" };
    private static readonly HashSet<string> FinalAttemptStates = new(StringComparer.Ordinal) { "succeeded", "failed", "cancelled", "refused" };

    /// <summary>A time of the API: RFC 3339 in UTC with <c>Z</c>, in milliseconds.</summary>
    public static string Time(long unixMilliseconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Adds the routes to <paramref name="api"/>.</summary>
    public static void Map(RouteGroupBuilder api, RunRouteServices services)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(services);
        var routes = new Handlers(services);
        api.MapGet("/runs", routes.ListRuns);
        api.MapPost("/runs", (Func<HttpContext, Task<IResult>>)routes.CreateRun);
        api.MapPost("/step-executions", (Func<HttpContext, Task<IResult>>)routes.CreateStepExecution);
        api.MapGet("/runs/{runId}", routes.GetRun);
        api.MapPost("/runs/{runId}/cancel", routes.CancelRun);
        api.MapPost("/runs/{runId}/resume", routes.ResumeRun);
        api.MapGet("/runs/{runId}/step-runs", routes.ListStepRuns);
        api.MapGet("/step-runs/{stepRunId}", routes.GetStepRun);
        api.MapGet("/attempts/{attemptId}", routes.GetAttempt);
        api.MapGet("/attempts/{attemptId}/logs", routes.ListLogs);
        api.MapGet("/attempts/{attemptId}/logs/stream", routes.StreamLogs);
        api.MapGet("/events", routes.StreamEvents);
        api.MapGet("/runs/{runId}/artifacts", routes.ListArtifacts);
        api.MapGet("/artifacts/{artifactId}", routes.GetArtifact);
        api.MapGet("/artifacts/{artifactId}/content", routes.DownloadArtifact);
    }

    private sealed partial class Handlers
    {
        private readonly RunRouteServices services;
        private readonly SqliteConnection connection;
        private readonly RunQueries queries;
        private readonly RunQueueStore queue;
        private readonly RunControl control;
        private readonly AuditTrail audit;
        private readonly CatalogStepTypes stepTypes;
        private readonly RunDataRoot data;

        public Handlers(RunRouteServices services)
        {
            this.services = services;
            connection = services.Connection;
            data = new RunDataRoot(services.DataDirectory);
            queries = new RunQueries(connection);
            queue = new RunQueueStore(connection, new StateTransitions(services.Clock, NullLogger<StateTransitions>.Instance), services.Clock, data);
            control = new RunControl(connection, new StateTransitions(services.Clock, NullLogger<StateTransitions>.Instance), services.Clock, data);
            audit = new AuditTrail(connection, services.Clock);
            stepTypes = new CatalogStepTypes(connection);
        }

        private Lock Gate => PlatformDatabase.Gate(connection);

        // ----- runs -----

        public IResult ListRuns(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            var query = http.Request.Query;
            if (Environment(http, query["environment"], out var environmentId) is { } bad)
            {
                return bad;
            }

            var wide = Identity.Permissions.Allows(caller.Roles, Identity.Permissions.HistoryView, environmentId, null);
            var folders = wide ? null : VisibleFolders(caller, Identity.Permissions.HistoryView, environmentId);
            if (folders is { Count: 0 })
            {
                return PublicApi.ProblemResult(http, 403, "permission.denied", "Permission denied", "history.view is required in this environment");
            }

            var states = new List<string>();
            foreach (var state in query["state"].SelectMany(s => (s ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            {
                if (!RunStates.Contains(state))
                {
                    return Invalid(http, "state", "unknown run state");
                }

                states.Add(state);
            }

            string? trigger = query["trigger"];
            if (trigger is not null && !TriggerKinds.Contains(trigger))
            {
                return Invalid(http, "trigger", "unknown trigger kind");
            }

            if (!TryTime(query["requestedFrom"], out var from) || !TryTime(query["requestedTo"], out var to))
            {
                return Invalid(http, "requestedFrom", "a time is RFC 3339 with an offset");
            }

            var sort = query["sort"].ToString();
            if (sort is not ("" or "-requestedAt" or "queue"))
            {
                return Invalid(http, "sort", "sort is -requestedAt or queue");
            }

            if (!TryLimit(query["limit"], out var limit))
            {
                return Invalid(http, "limit", "limit is an integer from 1 to 200");
            }

            var queueOrder = sort == "queue";
            (long, string)? after = null;
            if (query["cursor"].ToString() is { Length: > 0 } cursor)
            {
                if (Cursor(cursor, queueOrder) is not { } decoded)
                {
                    return Invalid(http, "cursor", "the cursor is not one of this list");
                }

                after = decoded;
            }

            string? folder = query["folder"];
            string? flow = query["flow"];
            string? schedule = query["schedule"];
            // ADR-009: the position is read before the query, so a notice of a change it missed comes after it.
            var position = services.Events.Position;
            JsonArray items = [];
            string? next = null;
            lock (Gate)
            {
                var runs = queries.Runs(new RunFilter(environmentId, folders, folder, flow, states, trigger, from, to, queueOrder, limit, after) { Schedule = schedule });
                foreach (var run in runs.Take(limit))
                {
                    items.Add(RunJson(http, run));
                }

                if (runs.Count > limit)
                {
                    var last = runs[limit - 1];
                    next = queueOrder ? Encode($"q:{last.PriorityRank}:{last.QueueSeq}") : Encode($"r:{last.RequestedAt}:{last.Id}");
                }
            }

            return Json(new JsonObject
            {
                ["items"] = items,
                ["page"] = new JsonObject { ["limit"] = limit, ["nextCursor"] = next },
                ["position"] = position,
            });
        }

        public async Task<IResult> CreateRun(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            var installation = Installation(http);
            JsonObject? body;
            try
            {
                using var buffer = new MemoryStream();
                await http.Request.Body.CopyToAsync(buffer, http.RequestAborted).ConfigureAwait(false);
                body = buffer.Length > 1024 * 1024 ? null : JsonNode.Parse(buffer.ToArray()) as JsonObject;
            }
            catch (JsonException)
            {
                body = null;
            }

            if (body is null)
            {
                return PublicApi.ProblemResult(http, 400, "request.malformed", "The body is not a JSON object", null);
            }

            if (body["flow"] is not JsonObject flowRef)
            {
                return Invalid(http, "flow", "flow is required");
            }

            var flowId = Text(flowRef["id"]);
            var key = Text(flowRef["key"]);
            if (flowId is null && key is null)
            {
                return Invalid(http, "flow", "flow.id or flow.key is required");
            }

            int? number = null;
            if (body["version"] is { } versionNode)
            {
                if (versionNode is not JsonValue v || !v.TryGetValue<int>(out var n) || n < 1)
                {
                    return Invalid(http, "version", "version is an integer from 1");
                }

                number = n;
            }

            var priority = Text(body["priority"]);
            if (body["priority"] is not null && priority is not ("high" or "normal" or "low"))
            {
                return Invalid(http, "priority", "priority is high, normal or low");
            }

            if (body["parameters"] is { } given && given is not JsonObject)
            {
                return Invalid(http, "parameters", "parameters is an object");
            }

            string? keyEnvironment = null;
            if (flowId is null)
            {
                if (Environment(http, Text(flowRef["environment"]) ?? http.Request.Query["environment"].ToString(), out var resolved) is { } bad)
                {
                    return bad;
                }

                keyEnvironment = resolved;
            }

            var idempotencyKey = http.Request.Headers["Idempotency-Key"].ToString();
            if (idempotencyKey.Length > 0 && idempotencyKey.Length is < 8 or > 128)
            {
                return Invalid(http, "Idempotency-Key", "the key has 8 to 128 characters");
            }

            TriggerFlow? flow;
            TriggerVersion? version;
            lock (Gate)
            {
                flow = queries.Flow(flowId, keyEnvironment, key);
                if (flow is null || !Identity.Permissions.Sees(caller.Roles, flow.EnvironmentId, flow.FolderId, flow.Id))
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.RunTrigger, flow.EnvironmentId, flow.FolderId, flowId: flow.Id))
                {
                    return PublicApi.ProblemResult(http, 403, "permission.denied", "Permission denied", "run.trigger is required");
                }

                if (number is not null && installation?.Environments.FirstOrDefault(e => e.Id == flow.EnvironmentId)?.Kind != "development")
                {
                    return Invalid(http, "version", "a specific version runs only in the development environment");
                }

                version = number is not null
                    ? queries.Version(flow.Id, null, number)
                    : flow.ActiveVersionId is { } active ? queries.Version(flow.Id, active, null) : null;
            }

            if (version is null)
            {
                return Invalid(http, "version", number is null ? "the flow has no active version" : "the flow has no such version");
            }

            var (parameters, problems) = RunParameters.Check(version.Content, body["parameters"] as JsonObject ?? []);
            if (problems.Count > 0)
            {
                return PublicApi.ProblemResult(http, 422, "params.invalid", "The parameters do not match the flow", null, problems);
            }

            var request = new RunRequest(flow.EnvironmentId, flow.Id, version.Id,
                (priority ?? flow.DefaultPriority) switch { "high" => RunPriority.High, "low" => RunPriority.Low, _ => RunPriority.Normal },
                caller.CsrfToken is null ? TriggerKind.Api : TriggerKind.Manual, caller.Username, RunParameters.Hash(parameters), parameters, caller.PersonId);
            var claim = idempotencyKey.Length == 0
                ? null
                : new IdempotencyClaim($"user:{caller.UserId}:runs.create", idempotencyKey, "sha256:" + Hex(Encoding.UTF8.GetBytes(body.ToJsonString())),
                    services.IdempotencyLifetime);
            RunTrigger triggered;
            JsonObject? run;
            try
            {
                lock (Gate)
                {
                    triggered = queue.Trigger(request, claim, id => audit.Append(new AuditEntry("user", caller.UserId, caller.Username, "run.create", "run", id, flow.Key,
                        flow.EnvironmentId, "api", "allowed", http.TraceIdentifier,
                        new JsonObject { ["flowId"] = flow.Id, ["version"] = version.Number }.ToJsonString())),
                        // CA-008.5: the drop is recorded with the decision, in the same transaction.
                        active => audit.Append(new AuditEntry("user", caller.UserId, caller.Username, "run.dropped", "flow", flow.Id, flow.Key,
                            flow.EnvironmentId, "api", "allowed", http.TraceIdentifier, new JsonObject
                            {
                                ["code"] = "run.dropped_by_overlap_policy",
                                ["overlapPolicy"] = "drop",
                                ["version"] = version.Number,
                                ["triggerKind"] = request.Trigger == TriggerKind.Manual ? "manual" : "api",
                                ["activeRunIds"] = new JsonArray([.. active.Select(a => (JsonNode)a)]),
                            }.ToJsonString())));
                    run = triggered.Dropped ? null : RunJson(http, queries.Run(triggered.RunId)!);
                }
            }
            catch (IdempotencyKeyReusedException)
            {
                return PublicApi.ProblemResult(http, 422, "idempotency_key_reused", "The idempotency key was used with another request", null);
            }

            if (triggered.Dropped)
            {
                return PublicApi.ProblemResult(http, 409, "run.dropped_by_overlap_policy",
                    "The flow already has a run queued or running and its overlap policy discards new requests", null);
            }

            if (triggered.Replayed)
            {
                http.Response.Headers["Idempotent-Replayed"] = "true";
                return Json(run!);
            }

            http.Response.Headers.Location = $"{PublicApi.Prefix}/runs/{triggered.RunId}";
            return Json(run!, 201);
        }

        public IResult GetRun(HttpContext http, string runId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (Visible(caller, runId) is not { } run)
                {
                    return NotFound(http);
                }

                http.Response.Headers.ETag = $"\"{run.Version.ToString(CultureInfo.InvariantCulture)}\"";
                return Json(RunJson(http, run));
            }
        }

        public IResult CancelRun(HttpContext http, string runId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (Visible(caller, runId) is not { } run)
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.RunControl, run.EnvironmentId, run.FolderId, run.TriggeredByUserId == caller.PersonId, run.FlowId))
                {
                    return PublicApi.ProblemResult(http, 403, "permission.denied", "Permission denied", "run.control is required");
                }

                // A queued run is cancelled at once; a running one is asked to stop, and the engine cancels its steps
                // and ends it as cancelled (RF-008). A finished run cannot be cancelled.
                void Audit() => audit.Append(new AuditEntry("user", caller.UserId, caller.Username,
                    "run.cancel", "run", run.Id, run.FlowKey, run.EnvironmentId, "api", "allowed", http.TraceIdentifier));
                var accepted = run.State switch
                {
                    "queued" => queue.CancelQueued(run.Id, caller.Username, Audit),
                    "running" => control.RequestCancel(run.Id, caller.Username, Audit),
                    _ => false,
                };
                if (!accepted)
                {
                    return PublicApi.ProblemResult(http, 409, "run.not_cancellable", "The run cannot be cancelled in its state", null);
                }

                return Json(RunJson(http, queries.Run(run.Id)!), 202);
            }
        }

        public IResult ResumeRun(HttpContext http, string runId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (Visible(caller, runId) is not { } run)
                {
                    return NotFound(http);
                }

                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.RunControl, run.EnvironmentId, run.FolderId, run.TriggeredByUserId == caller.PersonId, run.FlowId))
                {
                    return PublicApi.ProblemResult(http, 403, "permission.denied", "Permission denied", "run.control is required");
                }

                if (run.DataPurged)
                {
                    return PublicApi.ProblemResult(http, 410, "run.data_purged", "The data of the run was erased", null);
                }

                // RF-009, CA-009.6: a failed run resumes from the step that failed, reusing what succeeded.
                var outcome = control.Resume(run.Id, caller.Username, () => audit.Append(new AuditEntry("user", caller.UserId, caller.Username,
                    "run.resume", "run", run.Id, run.FlowKey, run.EnvironmentId, "api", "allowed", http.TraceIdentifier)));
                return outcome switch
                {
                    ResumeOutcome.Resumed => Json(RunJson(http, queries.Run(run.Id)!), 202),
                    ResumeOutcome.DataPurged => PublicApi.ProblemResult(http, 410, "run.data_purged", "The data of the run was erased", null),
                    _ => PublicApi.ProblemResult(http, 409, "run.not_resumable", "The run cannot be resumed", null),
                };
            }
        }

        public IResult ListStepRuns(HttpContext http, string runId)
        {
            var caller = ApiCaller.Of(http)!;
            var position = services.Events.Position;
            lock (Gate)
            {
                if (Visible(caller, runId) is null)
                {
                    return NotFound(http);
                }

                var steps = queries.StepRuns(runId);
                var agents = AgentDirectory.Of(connection, steps.SelectMany(s => s.Attempts).Select(a => a.AgentId));
                return Json(new JsonObject { ["items"] = new JsonArray([.. steps.Select(s => (JsonNode)StepJson(s, agents))]), ["position"] = position });
            }
        }

        public IResult GetStepRun(HttpContext http, string stepRunId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (queries.RunOfStepRun(stepRunId) is not { } runId || Visible(caller, runId) is null)
                {
                    return NotFound(http);
                }

                var step = queries.StepRuns(runId).Single(s => s.Id == stepRunId);
                return Json(StepJson(step, AgentDirectory.Of(connection, step.Attempts.Select(a => a.AgentId))));
            }
        }

        public IResult GetAttempt(HttpContext http, string attemptId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (queries.Attempt(attemptId) is not { } place || !Identity.Permissions.Sees(caller.Roles, place.EnvironmentId, place.FolderId, place.FlowId))
                {
                    return NotFound(http);
                }

                var attempt = queries.StepRuns(place.RunId).SelectMany(s => s.Attempts).Single(a => a.Id == attemptId);
                var json = AttemptJson(attempt, AgentDirectory.Of(connection, [attempt.AgentId]));
                // DEC-161: the error of the attempt, already masked (CA-003.6), to whoever may read the run's data
                // (data.view, as its logs); null without that permission, once the data is erased, or without an error.
                json["error"] = Visible(caller, place.EnvironmentId, place.FolderId, Identity.Permissions.DataView, place.FlowId) && !place.DataPurged
                    && ReadError(place) is { } error
                    ? new JsonObject { ["category"] = error.Category, ["message"] = error.Message }
                    : null;
                return Json(json);
            }
        }

        private AttemptError? ReadError(AttemptPlace place)
        {
            try
            {
                using var store = RunStore.Open(data.RunDirectory(place.StorePath));
                return store.Error(place.AttemptId);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }

        // ----- logs -----

        public IResult ListLogs(HttpContext http, string attemptId)
        {
            var query = http.Request.Query;
            if (!long.TryParse(query["after"].ToString() is { Length: > 0 } a ? a : "0", NumberStyles.None, CultureInfo.InvariantCulture, out var after))
            {
                return Invalid(http, "after", "after is an integer from 0");
            }

            string? level = query["level"];
            if (level is not null && !LogLevels.Contains(level))
            {
                return Invalid(http, "level", "unknown log level");
            }

            string? text = query["q"];
            if (text is { Length: > 200 })
            {
                return Invalid(http, "q", "the search has at most 200 characters");
            }

            if (!TryLimit(query["limit"], out var limit))
            {
                return Invalid(http, "limit", "limit is an integer from 1 to 200");
            }

            if (LogPlace(http, attemptId, out var place) is { } refused)
            {
                return refused;
            }

            var lines = ReadLogs(place!, after, level, string.IsNullOrEmpty(text) ? null : text, limit);
            return Json(new JsonObject
            {
                ["items"] = new JsonArray([.. lines.Select(l => (JsonNode)LogJson(l, int.MaxValue))]),
                ["position"] = lines.Count > 0 ? lines[^1].Seq : after,
            });
        }

        public async Task StreamLogs(HttpContext http, string attemptId)
        {
            var caller = ApiCaller.Of(http)!;
            var resume = http.Request.Query["after"].ToString();
            if (!long.TryParse(resume.Length > 0 ? resume : "0", NumberStyles.None, CultureInfo.InvariantCulture, out var after))
            {
                await Invalid(http, "after", "after is an integer from 0").ExecuteAsync(http).ConfigureAwait(false);
                return;
            }

            // A reconnecting browser sends the seq of the last line it has.
            if (long.TryParse(http.Request.Headers["Last-Event-ID"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var last) && last > after)
            {
                after = last;
            }

            if (LogPlace(http, attemptId, out var place) is { } refused)
            {
                await refused.ExecuteAsync(http).ConfigureAwait(false);
                return;
            }

            using var lease = services.Events.TryOpenStream(caller.UserId, attemptId);
            if (lease is null)
            {
                await StreamLimit(http).ExecuteAsync(http).ConfigureAwait(false);
                return;
            }

            var options = services.Events.Options;
            var stream = await Sse.StartAsync(http, options.WriteTimeout).ConfigureAwait(false);
            var context = http.RequestServices.GetRequiredService<PublicApiContext>();
            var revalidate = DateTime.UtcNow + options.Revalidate;
            var heartbeat = DateTime.UtcNow + options.Heartbeat;
            var perBatch = Math.Max(1, (int)(options.LogLinesPerSecond * options.LogBatch.TotalSeconds));
            try
            {
                while (!http.RequestAborted.IsCancellationRequested)
                {
                    string state;
                    lock (Gate)
                    {
                        state = queries.Attempt(attemptId)?.State ?? "failed";
                    }

                    var lines = ReadLogs(place!, after, null, null, perBatch);
                    foreach (var line in lines)
                    {
                        await stream.EventAsync(line.Seq.ToString(CultureInfo.InvariantCulture), "log", LogJson(line, options.LogLineDisplay).ToJsonString()).ConfigureAwait(false);
                        after = line.Seq;
                    }

                    if (lines.Count == 0 && FinalAttemptStates.Contains(state))
                    {
                        await stream.EventAsync(null, "end", "{}").ConfigureAwait(false);
                        return;
                    }

                    if (DateTime.UtcNow >= revalidate)
                    {
                        revalidate = DateTime.UtcNow + options.Revalidate;
                        var renewed = Revalidate(http, context);
                        if (renewed is null || !Visible(renewed, place!.EnvironmentId, place.FolderId, Identity.Permissions.DataView, place.FlowId))
                        {
                            await stream.EventAsync(null, "session-expired", "{}").ConfigureAwait(false);
                            return;
                        }
                    }

                    if (DateTime.UtcNow >= heartbeat)
                    {
                        heartbeat = DateTime.UtcNow + options.Heartbeat;
                        await stream.CommentAsync("heartbeat").ConfigureAwait(false);
                    }

                    if (lines.Count < perBatch)
                    {
                        await Task.Delay(options.LogBatch, http.RequestAborted).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The client left, or a write passed its deadline: the stream ends.
            }
        }

        // ----- events -----

        public async Task StreamEvents(HttpContext http)
        {
            var caller = ApiCaller.Of(http)!;
            var query = http.Request.Query;
            string? environmentId = null;
            if (query["environment"].ToString() is { Length: > 0 } name)
            {
                var environment = Installation(http)?.Environments.FirstOrDefault(e => e.Name == name);
                if (environment is null)
                {
                    await Invalid(http, "environment", "unknown environment").ExecuteAsync(http).ConfigureAwait(false);
                    return;
                }

                environmentId = environment.Id;
            }

            if (!caller.Roles.Any(g => (environmentId is null || g.EnvironmentId == environmentId)
                && Identity.Permissions.Allows(caller.Roles, Identity.Permissions.HistoryView, g.EnvironmentId, g.FolderId)))
            {
                await PublicApi.ProblemResult(http, 403, "permission.denied", "Permission denied", "history.view is required").ExecuteAsync(http).ConfigureAwait(false);
                return;
            }

            string? folder = query["folder"];
            string? flow = query["flow"];
            string? run = query["run"];
            using var lease = services.Events.TryOpenStream(caller.UserId);
            if (lease is null)
            {
                await StreamLimit(http).ExecuteAsync(http).ConfigureAwait(false);
                return;
            }

            var lastEventId = http.Request.Headers["Last-Event-ID"].ToString();
            using var subscription = services.Events.Subscribe(lastEventId.Length > 0 ? lastEventId : query["lastEventId"].ToString());
            var options = services.Events.Options;
            var stream = await Sse.StartAsync(http, options.WriteTimeout).ConfigureAwait(false);
            var context = http.RequestServices.GetRequiredService<PublicApiContext>();
            var principal = caller;
            bool Wanted(EventNotice n) =>
                (environmentId is null || n.EnvironmentId == environmentId) && (folder is null || n.FolderId == folder) && (flow is null || n.FlowId == flow)
                && (run is null || n.RunId == run) && Authorized(principal, n);
            try
            {
                if (subscription.Reset)
                {
                    await stream.EventAsync(subscription.Position, "reset", Notice("reset")).ConfigureAwait(false);
                }

                foreach (var notice in subscription.Replay.Where(Wanted))
                {
                    await stream.EventAsync(services.Events.Id(notice.Seq), notice.Type, notice.Data).ConfigureAwait(false);
                }

                await stream.FlushAsync().ConfigureAwait(false);
                var revalidate = DateTime.UtcNow + options.Revalidate;
                var heartbeat = DateTime.UtcNow + options.Heartbeat;
                while (!http.RequestAborted.IsCancellationRequested)
                {
                    var wait = (revalidate < heartbeat ? revalidate : heartbeat) - DateTime.UtcNow;
                    bool open;
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted))
                    {
                        timeout.CancelAfter(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
                        try
                        {
                            open = await subscription.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
                        {
                            open = true;
                        }
                    }

                    if (!open)
                    {
                        // Removed for falling behind (ADR-009): reload, then resume from the position of the reset.
                        await stream.EventAsync(services.Events.Position, "reset", Notice("reset")).ConfigureAwait(false);
                        return;
                    }

                    var wrote = false;
                    while (subscription.Reader.TryRead(out var notice))
                    {
                        if (Wanted(notice))
                        {
                            await stream.EventAsync(services.Events.Id(notice.Seq), notice.Type, notice.Data, flush: false).ConfigureAwait(false);
                            wrote = true;
                        }
                    }

                    if (wrote)
                    {
                        await stream.FlushAsync().ConfigureAwait(false);
                    }

                    if (DateTime.UtcNow >= revalidate)
                    {
                        revalidate = DateTime.UtcNow + options.Revalidate;
                        // The grants are read again: a revocation stops the notices it covers within the interval.
                        if (Revalidate(http, context) is not { } renewed)
                        {
                            await stream.EventAsync(null, "session-expired", Notice("session-expired")).ConfigureAwait(false);
                            return;
                        }

                        principal = renewed;
                    }

                    if (DateTime.UtcNow >= heartbeat)
                    {
                        heartbeat = DateTime.UtcNow + options.Heartbeat;
                        await stream.CommentAsync("heartbeat").ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The client left, or a write passed its deadline.
            }
        }

        private string Notice(string type) => new JsonObject { ["type"] = type, ["at"] = Time(services.Clock.GetUtcNow().ToUnixTimeMilliseconds()) }.ToJsonString();

        /// <summary>Per-event authorization at send time (CA-015.4): the same folder rule as the read routes.</summary>
        private static bool Authorized(ApiPrincipal caller, EventNotice notice) => notice.Type switch
        {
            "agent.state" => notice.EnvironmentId is not null && Identity.Permissions.Sees(caller.Roles, notice.EnvironmentId),
            "queue.changed" => notice.EnvironmentId is not null && caller.Roles.Any(g => g.EnvironmentId == notice.EnvironmentId
                && Identity.Permissions.Allows(caller.Roles, Identity.Permissions.HistoryView, g.EnvironmentId, g.FolderId)),
            _ => notice.EnvironmentId is not null && notice.FolderId is not null && Identity.Permissions.Sees(caller.Roles, notice.EnvironmentId, notice.FolderId),
        };

        /// <summary>The caller's credential and grants now; null when the session or token ended (api-security.md).</summary>
        private static ApiPrincipal? Revalidate(HttpContext http, PublicApiContext context)
        {
            var authorization = http.Request.Headers.Authorization.ToString();
            AuthenticatedCredential? credential;
            if (authorization.StartsWith("Bearer ", StringComparison.Ordinal))
            {
                var token = authorization["Bearer ".Length..].Trim();
                credential = context.Authentication.PersonToken(token);
                // A service account's stream ends at once when its token is revoked (CA-019.4).
                if (credential is null && context.ServiceAccounts?.Authenticate(token) is { } service)
                {
                    return new ApiPrincipal(service.AccountId, service.Name, service.Name, service.Scopes, null, service.ExpiresAt, "service_account");
                }
            }
            else
            {
                credential = http.Request.Cookies[PublicApi.CookieName] is { } cookie ? context.Authentication.Session(cookie, foreground: false) : null;
            }

            return credential is null
                ? null
                : new ApiPrincipal(credential.User.Id, credential.User.Username, credential.User.DisplayName, context.Roles.Of(credential.User.Id),
                    credential.CsrfToken, credential.ExpiresAt);
        }

        // ----- artifacts (RF-010, RF-013, CA-013.3, DEC-131) -----

        public IResult ListArtifacts(HttpContext http, string runId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                if (Visible(caller, runId) is not { } run)
                {
                    return NotFound(http);
                }

                if (ArtifactRefusal(http, caller, run) is { } refused)
                {
                    return refused;
                }

                var items = StoredArtifacts(run.Id)?.Values ?? [];
                return Json(new JsonObject
                {
                    ["items"] = new JsonArray([.. items.OrderBy(a => a.StepRunId, StringComparer.Ordinal).ThenBy(a => a.AttemptId, StringComparer.Ordinal)
                        .ThenBy(a => a.Name, StringComparer.Ordinal).Select(a => (JsonNode)ArtifactJson(run.Id, a))]),
                });
            }
        }

        public IResult GetArtifact(HttpContext http, string artifactId)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                return FindArtifact(http, caller, artifactId, out var run, out var artifact) ?? Json(ArtifactJson(run!.Id, artifact!));
            }
        }

        /// <summary>The bytes of an artifact (RNF-016: audited). The content is untrusted (T-09): always an attachment
        /// that the browser may not sniff nor run, except a screenshot whose bytes are a PNG, shown inline as an
        /// image in a sandbox (CA-013.3).</summary>
        public IResult DownloadArtifact(HttpContext http, string artifactId)
        {
            var caller = ApiCaller.Of(http)!;
            string file;
            StoredArtifact? artifact;
            RunView? run;
            lock (Gate)
            {
                if (FindArtifact(http, caller, artifactId, out run, out artifact) is { } refused)
                {
                    return refused;
                }

                file = RunStoreFiles.ArtifactFile(data.RunDirectory(StorePath(run!.Id)!), artifact!.Id);
                if (!File.Exists(file))
                {
                    return PublicApi.ProblemResult(http, 410, "run.data_purged", "The data of the run was erased", null);
                }

                using var tx = PlatformDatabase.BeginShared(connection);
                audit.Append(new AuditEntry("user", caller.UserId, caller.Username, "artifact.download", "artifact", artifact.Id, null,
                    run.EnvironmentId, "api", "allowed", http.TraceIdentifier,
                    new JsonObject { ["runId"] = run.Id, ["attemptId"] = artifact.AttemptId, ["sizeBytes"] = artifact.SizeBytes }.ToJsonString()));
                tx.Commit();
            }

            var inline = artifact.Kind == "screenshot" && artifact.MediaType == "image/png" && StartsWith(file, PngSignature);
            var headers = http.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            headers.CacheControl = "private, no-store";
            var name = SafeFileName(artifact.Name);
            headers.ContentDisposition = $"{(inline ? "inline" : "attachment")}; filename=\"{AsciiName(name)}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}";
            return Results.Stream(File.OpenRead(file), inline ? "image/png" : "application/octet-stream");
        }

        private IResult? FindArtifact(HttpContext http, ApiPrincipal caller, string artifactId, out RunView? run, out StoredArtifact? artifact)
        {
            run = null;
            artifact = null;
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT run_id FROM artifact_locations WHERE artifact_id = @id;";
            command.Parameters.AddWithValue("@id", artifactId);
            if (command.ExecuteScalar() is not string runId || Visible(caller, runId) is not { } found)
            {
                return NotFound(http);
            }

            run = found;
            if (ArtifactRefusal(http, caller, found) is { } refused)
            {
                return refused;
            }

            if (StoredArtifacts(found.Id) is not { } stored || !stored.TryGetValue(artifactId, out artifact))
            {
                return PublicApi.ProblemResult(http, 410, "run.data_purged", "The data of the run was erased", null);
            }

            return null;
        }

        private static IResult? ArtifactRefusal(HttpContext http, ApiPrincipal caller, RunView run)
        {
            if (!Visible(caller, run.EnvironmentId, run.FolderId, Identity.Permissions.DataView, run.FlowId))
            {
                return PublicApi.ProblemResult(http, 403, "permission.denied", "Permission denied", "data.view is required");
            }

            return run.DataPurged ? PublicApi.ProblemResult(http, 410, "run.data_purged", "The data of the run was erased", null) : null;
        }

        private string? StorePath(string runId)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT store_path FROM runs WHERE id = @id;";
            command.Parameters.AddWithValue("@id", runId);
            return command.ExecuteScalar() as string;
        }

        private IReadOnlyDictionary<string, StoredArtifact>? StoredArtifacts(string runId)
        {
            if (StorePath(runId) is not { } storePath)
            {
                return null;
            }

            try
            {
                using var store = RunStore.Open(data.RunDirectory(storePath));
                return store.Artifacts();
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }

        private static JsonObject ArtifactJson(string runId, StoredArtifact artifact) => new()
        {
            ["id"] = artifact.Id,
            ["runId"] = runId,
            ["stepRunId"] = artifact.StepRunId,
            ["attemptId"] = artifact.AttemptId,
            ["name"] = artifact.Name,
            ["kind"] = artifact.Kind,
            ["mediaType"] = artifact.MediaType,
            ["sizeBytes"] = artifact.SizeBytes,
            ["sha256"] = artifact.Sha256,
        };

        private static bool StartsWith(string file, byte[] prefix)
        {
            using var stream = File.OpenRead(file);
            var head = new byte[prefix.Length];
            return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && head.AsSpan().SequenceEqual(prefix);
        }

        /// <summary>The last part of a name the step chose, without characters a file name or a header cannot hold.</summary>
        private static string SafeFileName(string name)
        {
            var last = name.Replace('\\', '/').Split('/').LastOrDefault(p => p.Length > 0) ?? "artifact";
            var clean = new string([.. last.Where(c => !char.IsControl(c) && c is not ('"' or ';' or ':' or '*' or '?' or '<' or '>' or '|'))]).Trim();
            return clean.Length is 0 or > 200 ? "artifact" : clean;
        }

        private static string AsciiName(string name) => new([.. name.Select(c => c is >= ' ' and <= '~' ? c : '_')]);

        // ----- helpers -----

        private RunView? Visible(ApiPrincipal caller, string runId) =>
            queries.Run(runId) is { } run && Identity.Permissions.Sees(caller.Roles, run.EnvironmentId, run.FolderId, run.FlowId) ? run : null;

        private static bool Visible(ApiPrincipal caller, string environmentId, string folderId, string permission, string? flowId) =>
            Identity.Permissions.Allows(caller.Roles, permission, environmentId, folderId, flowId: flowId);

        private IResult? LogPlace(HttpContext http, string attemptId, out AttemptPlace? place)
        {
            var caller = ApiCaller.Of(http)!;
            lock (Gate)
            {
                place = queries.Attempt(attemptId);
            }

            if (place is null || !Identity.Permissions.Sees(caller.Roles, place.EnvironmentId, place.FolderId, place.FlowId))
            {
                return NotFound(http);
            }

            if (!Visible(caller, place.EnvironmentId, place.FolderId, Identity.Permissions.DataView, place.FlowId))
            {
                return PublicApi.ProblemResult(http, 403, "permission.denied", "Permission denied", "data.view is required");
            }

            return place.DataPurged ? PublicApi.ProblemResult(http, 410, "run.data_purged", "The data of the run was erased", null) : null;
        }

        private IReadOnlyList<RunLogLine> ReadLogs(AttemptPlace place, long after, string? level, string? text, int limit)
        {
            try
            {
                using var store = RunStore.Open(data.RunDirectory(place.StorePath));
                return store.Logs(place.AttemptId, after, level, text, limit);
            }
            catch (FileNotFoundException)
            {
                return [];
            }
        }

        private static JsonObject LogJson(RunLogLine line, int display)
        {
            var cut = line.Message.Length > display;
            return new JsonObject
            {
                ["seq"] = line.Seq,
                ["at"] = Time(line.At.ToUnixTimeMilliseconds()),
                ["level"] = line.Level,
                ["source"] = line.Source,
                // Untrusted text (T-09): JSON-encoded by the serializer, never HTML.
                ["message"] = cut ? line.Message[..display] : line.Message,
                ["fields"] = null,
                ["truncated"] = line.Truncated || cut,
            };
        }

        private static List<string> VisibleFolders(ApiPrincipal caller, string permission, string environmentId) =>
            [.. caller.Roles.Where(g => g.EnvironmentId == environmentId && g.FolderId is not null
                && Identity.Permissions.Allows(caller.Roles, permission, environmentId, g.FolderId)).Select(g => g.FolderId!).Distinct(StringComparer.Ordinal)];

        private JsonObject RunJson(HttpContext http, RunView run)
        {
            JsonNode? queued = null;
            if (run.State == "queued")
            {
                // A queued run waits for its flow's own limit (its policy and max_concurrent_runs, CA-008.2) or else
                // for the global one (RunDispatcher).
                queued = new JsonObject
                {
                    ["position"] = queries.QueuePosition(run.PriorityRank, run.QueueSeq),
                    ["reason"] = queue.FlowAtLimit(run.FlowId) ? "waiting_flow_limit" : "waiting_global_limit",
                };
            }

            return new JsonObject
            {
                ["id"] = run.Id,
                ["environment"] = Installation(http)?.Environments.FirstOrDefault(e => e.Id == run.EnvironmentId)?.Name,
                ["flow"] = new JsonObject { ["id"] = run.FlowId, ["key"] = run.FlowKey },
                ["flowVersion"] = new JsonObject { ["id"] = run.FlowVersionId, ["number"] = run.FlowVersionNumber },
                ["state"] = run.State,
                ["priority"] = run.Priority,
                ["triggerKind"] = run.TriggerKind,
                ["triggeredBy"] = run.TriggeredBy,
                ["scheduleId"] = run.ScheduleId,
                ["parentStepRunId"] = run.ParentStepRunId,
                ["retryOfRunId"] = run.RetryOfRunId,
                ["isolatedStep"] = run.IsolatedNodeId,
                ["queue"] = queued,
                ["requestedAt"] = Time(run.RequestedAt),
                ["startedAt"] = OptionalTime(run.StartedAt),
                ["finishedAt"] = OptionalTime(run.FinishedAt),
                ["cancelRequestedAt"] = OptionalTime(run.CancelRequestedAt),
                ["failureCategory"] = run.FailureCategory,
                ["resumeCount"] = run.ResumeCount,
                ["artifacts"] = new JsonObject { ["count"] = run.ArtifactsCount, ["bytes"] = run.ArtifactsBytes },
                ["dataExpiresAt"] = OptionalTime(run.DataExpiresAt),
                ["dataPurged"] = run.DataPurged,
                ["version"] = run.Version,
            };
        }

        private JsonObject StepJson(StepRunView step, IReadOnlyDictionary<string, AgentEntry> agents)
        {
            JsonNode? stepType = null;
            if (step.StepTypeVersionId is not null && stepTypes.Manifest(step.StepTypeVersionId) is { } manifest && JsonNode.Parse(manifest) is JsonObject m)
            {
                stepType = new JsonObject { ["name"] = Text(m["name"]), ["version"] = Text(m["version"]) };
            }

            return new JsonObject
            {
                ["id"] = step.Id,
                ["parentStepRunId"] = step.ParentStepRunId,
                ["nodeId"] = step.NodeId,
                ["iterationPath"] = step.IterationPath,
                ["kind"] = step.Kind,
                ["state"] = step.State,
                ["stepType"] = stepType,
                ["pendingReason"] = step.PendingReason,
                ["attemptsUsed"] = step.AttemptsUsed,
                ["maxAttempts"] = step.MaxAttempts,
                ["nextAttemptAt"] = OptionalTime(step.NextAttemptAt),
                ["childRunId"] = step.ChildRunId,
                ["failureCategory"] = step.FailureCategory,
                ["startedAt"] = OptionalTime(step.StartedAt),
                ["finishedAt"] = OptionalTime(step.FinishedAt),
                ["attempts"] = new JsonArray([.. step.Attempts.Select(a => (JsonNode)AttemptJson(a, agents))]),
                ["version"] = step.Version,
            };
        }

        private static JsonObject AttemptJson(AttemptView attempt, IReadOnlyDictionary<string, AgentEntry> agents) => new()
        {
            ["id"] = attempt.Id,
            ["number"] = attempt.Number,
            ["state"] = attempt.State,
            ["agent"] = agents.GetValueOrDefault(attempt.AgentId)?.Name,
            ["failureCategory"] = attempt.FailureCategory,
            ["dispatchedAt"] = Time(attempt.DispatchedAt),
            ["startedAt"] = OptionalTime(attempt.StartedAt),
            ["finishedAt"] = OptionalTime(attempt.FinishedAt),
            ["rejectedResults"] = new JsonArray([.. attempt.RejectedResults.Select(r => (JsonNode)new JsonObject
            {
                ["reason"] = r.Reason,
                ["receivedAt"] = Time(r.ReceivedAt),
            })]),
            ["version"] = attempt.Version,
        };

        private static Installation? Installation(HttpContext http)
        {
            var installation = http.RequestServices.GetRequiredService<PublicApiContext>().Installation();

            return installation;
        }

        /// <summary>The environment of a list or a creation (API specification, section 2.2): required in mixed
        /// mode, implied otherwise.</summary>
        private static IResult? Environment(HttpContext http, string? name, out string environmentId)
        {
            environmentId = string.Empty;
            var installation = Installation(http);
            if (installation is null)
            {
                return PublicApi.ProblemResult(http, 503, "service.unavailable", "The installation is not set up", null);
            }

            if (!string.IsNullOrEmpty(name))
            {
                if (installation.Environments.FirstOrDefault(e => e.Name == name) is not { } named)
                {
                    return Invalid(http, "environment", "unknown environment");
                }

                environmentId = named.Id;
                return null;
            }

            if (installation.Mode == "mixed" || installation.Environments.Count != 1)
            {
                return Invalid(http, "environment", "the environment is required in mixed mode");
            }

            environmentId = installation.Environments[0].Id;
            return null;
        }

        private static JsonObject Diagnostic(string code, string path, string message) => new() { ["code"] = code, ["path"] = path, ["message"] = message };

        private static string Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

        private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        private static JsonNode? OptionalTime(long? at) => at is { } value ? Time(value) : null;

        private static bool TryTime(string? text, out long? at)
        {
            at = null;
            if (string.IsNullOrEmpty(text))
            {
                return true;
            }

            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) || !(text.EndsWith('Z') || text.Contains('+')
                || text.LastIndexOf('-') > 9))
            {
                return false;
            }

            at = parsed.ToUnixTimeMilliseconds();
            return true;
        }

        private static bool TryLimit(string? text, out int limit)
        {
            limit = 50;
            return string.IsNullOrEmpty(text) || (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit) && limit is >= 1 and <= 200);
        }

        private static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static (long, string)? Cursor(string cursor, bool queueOrder)
        {
            try
            {
                var padded = cursor.Replace('-', '+').Replace('_', '/');
                padded += new string('=', (4 - (padded.Length % 4)) % 4);
                var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split(':', 3);
                if (parts.Length != 3 || parts[0] != (queueOrder ? "q" : "r")
                    || !long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var major)
                    || (queueOrder && !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                {
                    return null;
                }

                return (major, parts[2]);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static IResult Json(JsonObject body, int status = 200) => Results.Content(body.ToJsonString(), "application/json", Encoding.UTF8, status);

        private static IResult NotFound(HttpContext http) => PublicApi.ProblemResult(http, 404, "resource.not_found", "Not found", null);

        private static IResult Invalid(HttpContext http, string path, string message) =>
            PublicApi.ProblemResult(http, 422, "validation.failed", "The request is not valid", null, [Diagnostic("validation.failed", path, message)]);

        private static IResult StreamLimit(HttpContext http)
        {
            http.Response.Headers.RetryAfter = "5";
            return PublicApi.ProblemResult(http, 429, "stream.limit", "Too many open streams", null);
        }
    }

    /// <summary>Writes Server-Sent Events: each <c>data</c> is one JSON on one line (T-09), each write under the
    /// stream's deadline (ADR-009); no compression, no buffering.</summary>
    private sealed class Sse
    {
        private readonly HttpContext http;
        private readonly TimeSpan timeout;

        private Sse(HttpContext http, TimeSpan timeout)
        {
            this.http = http;
            this.timeout = timeout;
        }

        public static async Task<Sse> StartAsync(HttpContext http, TimeSpan timeout)
        {
            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            http.Response.StatusCode = 200;
            http.Response.ContentType = "text/event-stream; charset=utf-8";
            http.Response.Headers.ContentEncoding = "identity";
            var sse = new Sse(http, timeout);
            await sse.WriteAsync(": open\n\n", flush: true).ConfigureAwait(false);
            return sse;
        }

        public Task EventAsync(string? id, string type, string json, bool flush = true)
        {
            if (json.Contains('\n', StringComparison.Ordinal) || json.Contains('\r', StringComparison.Ordinal))
            {
                throw new InvalidOperationException("an event's data is one line");
            }

            var text = new StringBuilder();
            if (id is not null)
            {
                text.Append("id: ").Append(id).Append('\n');
            }

            text.Append("event: ").Append(type).Append('\n').Append("data: ").Append(json).Append("\n\n");
            return WriteAsync(text.ToString(), flush);
        }

        public Task CommentAsync(string text) => WriteAsync($": {text}\n\n", flush: true);

        public Task FlushAsync() => WriteAsync(string.Empty, flush: true);

        private async Task WriteAsync(string text, bool flush)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            deadline.CancelAfter(timeout);
            if (text.Length > 0)
            {
                await http.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), deadline.Token).ConfigureAwait(false);
            }

            if (flush)
            {
                await http.Response.Body.FlushAsync(deadline.Token).ConfigureAwait(false);
            }
        }
    }
}
