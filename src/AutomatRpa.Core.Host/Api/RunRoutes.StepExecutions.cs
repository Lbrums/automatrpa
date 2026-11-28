using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow;
using AutomatRpa.Flow.Catalog;
using Microsoft.AspNetCore.Http;

namespace AutomatRpa.Core.Host.Api;

/// <summary><c>POST /step-executions</c> (RF-025, CA-025.3, CA-025.4, DEC-132 provisional): one step of a flow
/// version run alone from the IDE, with the inputs given or captured from an earlier step run of the same flow and
/// step. Only in the development environment, so its attempts go to development agents and get development
/// credentials only; the run is an ordinary run of trigger <c>ide</c> that runs that step and nothing else.</summary>
public static partial class RunRoutes
{
    private sealed partial class Handlers
    {
        public async Task<IResult> CreateStepExecution(HttpContext http)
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

            if (Text(body["flow"]?["id"]) is not { } flowId)
            {
                return Invalid(http, "flow.id", "flow.id is required");
            }

            if (body["version"] is not JsonValue versionNode || !versionNode.TryGetValue<int>(out var number) || number < 1)
            {
                return Invalid(http, "version", "version is an integer from 1");
            }

            if (Text(body["step"]) is not { Length: > 0 and <= 64 } nodeId)
            {
                return Invalid(http, "step", "step is the id of a step of the flow");
            }

            var given = body["inputs"];
            var fromStepRun = Text(body["fromStepRun"]);
            if ((given is null) == (fromStepRun is null) || (given is not null && given is not JsonObject))
            {
                return Invalid(http, "inputs", "give either inputs, an object, or fromStepRun, a step run of the same step");
            }

            TriggerFlow flow;
            TriggerVersion version;
            JsonObject? captured = null;
            lock (Gate)
            {
                if (queries.Flow(flowId, null, null) is not { } found || !Identity.Permissions.Sees(caller.Roles, found.EnvironmentId, found.FolderId))
                {
                    return NotFound(http);
                }

                flow = found;
                if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.RunTrigger, flow.EnvironmentId, flow.FolderId))
                {
                    return PublicApi.ProblemResult(http, 403, "permission.denied", "Permission denied", "run.trigger is required");
                }

                // CA-025.3: the IDE never runs a step where production agents or credentials could serve it.
                if (installation?.Environments.FirstOrDefault(e => e.Id == flow.EnvironmentId)?.Kind != "development")
                {
                    return PublicApi.ProblemResult(http, 403, "run.environment_not_allowed", "A step runs alone only in the development environment", null);
                }

                if (queries.Version(flow.Id, null, number) is not { } v)
                {
                    return Invalid(http, "version", "the flow has no such version");
                }

                version = v;
                if (fromStepRun is not null)
                {
                    if (CapturedInputs(http, caller, flow, nodeId, fromStepRun, out captured) is { } refused)
                    {
                        return refused;
                    }
                }
            }

            var document = new FlowStructureValidator().Validate("flow", Encoding.UTF8.GetBytes(version.Content)).Document as JsonObject;
            if (document is null || AutomatRpa.Core.Orchestration.Runs.FlowTree.Find(document, nodeId) is not { } node
                || AutomatRpa.Core.Orchestration.Runs.FlowTree.Kind(node) != "step")
            {
                return Invalid(http, "step", "the version has no step with this id");
            }

            var uses = Text(node["uses"]) ?? string.Empty;
            var at = uses.LastIndexOf('@');
            StepTypeManifest manifest;
            lock (Gate)
            {
                if (at <= 0 || stepTypes.VersionId(flow.EnvironmentId, uses[..at], uses[(at + 1)..]) is not { } typeVersion
                    || stepTypes.Manifest(typeVersion) is not { } text)
                {
                    return Invalid(http, "step", $"the step type {uses} is not published in the environment");
                }

                manifest = StepTypeManifest.Parse(text);
            }

            var (inputs, problems) = Inputs(manifest, captured ?? (JsonObject)given!);
            if (problems.Count > 0)
            {
                return PublicApi.ProblemResult(http, 422, "validation.failed", "The inputs do not match the step type", null, problems);
            }

            var request = new RunRequest(flow.EnvironmentId, flow.Id, version.Id, RunPriority.Normal, TriggerKind.Ide, caller.Username,
                RunParameters.Hash([]), [], caller.UserId, Isolated: new IsolatedStep(nodeId, inputs.ToJsonString()));
            JsonObject run;
            lock (Gate)
            {
                var triggered = queue.Trigger(request, null, id => audit.Append(new AuditEntry("user", caller.UserId, caller.Username, "run.create", "run", id, flow.Key,
                    flow.EnvironmentId, "api", "allowed", http.TraceIdentifier, new JsonObject
                    {
                        ["flowId"] = flow.Id,
                        ["version"] = version.Number,
                        ["isolatedStep"] = nodeId,
                        ["fromStepRun"] = fromStepRun,
                    }.ToJsonString())));
                run = RunJson(http, queries.Run(triggered.RunId)!);
            }

            http.Response.Headers.Location = $"{PublicApi.Prefix}/runs/{(string)run["id"]!}";
            return Json(run, 201);
        }

        /// <summary>The inputs a step run of the same flow and step received (CA-025.4). Reading them needs
        /// <c>data.view</c> on that run, like any of its data.</summary>
        private IResult? CapturedInputs(HttpContext http, ApiPrincipal caller, TriggerFlow flow, string nodeId, string stepRunId, out JsonObject? inputs)
        {
            inputs = null;
            if (queries.RunOfStepRun(stepRunId) is not { } runId || Visible(caller, runId) is not { } earlier)
            {
                return NotFound(http);
            }

            if (!Identity.Permissions.Allows(caller.Roles, Identity.Permissions.DataView, earlier.EnvironmentId, earlier.FolderId))
            {
                return PublicApi.ProblemResult(http, 403, "permission.denied", "Permission denied", "data.view is required to reuse captured inputs");
            }

            if (earlier.FlowId != flow.Id || queries.StepRuns(runId).Single(s => s.Id == stepRunId).NodeId != nodeId)
            {
                return Invalid(http, "fromStepRun", "the step run is not of this flow and step");
            }

            if (earlier.DataPurged || StorePath(runId) is not { } storePath)
            {
                return PublicApi.ProblemResult(http, 410, "run.data_purged", "The data of the run was erased", null);
            }

            try
            {
                using var store = RunStore.Open(data.RunDirectory(storePath));
                inputs = store.Inputs(stepRunId) is { } json ? JsonNode.Parse(json) as JsonObject : null;
            }
            catch (FileNotFoundException)
            {
                return PublicApi.ProblemResult(http, 410, "run.data_purged", "The data of the run was erased", null);
            }

            return inputs is null ? Invalid(http, "fromStepRun", "the step run has no captured inputs") : null;
        }

        /// <summary>The inputs checked against the step type's manifest, as the engine resolves them: undeclared names,
        /// values of the wrong type and missing required inputs are refused; defaults fill the others.</summary>
        private static (JsonObject Inputs, JsonArray Problems) Inputs(StepTypeManifest manifest, JsonObject given)
        {
            var inputs = new JsonObject();
            var problems = new JsonArray();
            foreach (var (name, _) in given)
            {
                if (!manifest.Inputs.ContainsKey(name))
                {
                    problems.Add(Problem($"inputs.{name}", "the step type declares no such input"));
                }
            }

            foreach (var (name, input) in manifest.Inputs.OrderBy(i => i.Key, StringComparer.Ordinal))
            {
                if (given.TryGetPropertyValue(name, out var value))
                {
                    if (!StepOutputs.Fits(input.Type, value))
                    {
                        problems.Add(Problem($"inputs.{name}", $"the value is not a {input.Type}"));
                        continue;
                    }

                    inputs[name] = value?.DeepClone();
                }
                else if (input.Default is not null)
                {
                    inputs[name] = input.Default.DeepClone();
                }
                else if (input.Required)
                {
                    problems.Add(Problem($"inputs.{name}", "the input is required"));
                }
            }

            return (inputs, problems);
        }

        private static JsonObject Problem(string path, string message) =>
            new() { ["code"] = "validation.failed", ["path"] = path, ["message"] = message };
    }
}
