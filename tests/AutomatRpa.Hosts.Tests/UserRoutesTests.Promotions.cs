extern alias CoreHost;

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host.Api;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The internal promotion of mixed mode (RF-027; API specification, section 4.8): only an Approver of
/// production approves (CA-027.1), a version that production cannot run is refused with the list of what is
/// missing (CA-027.3), the active production version has the hash of the tested one (CA-027.4) and the previous one
/// comes back in one audited operation (CA-027.5). Self-approval is recorded, and refused once the local CLI turns
/// it off (DEC-27, DEC-53).</summary>
public sealed partial class UserRoutesTests
{
    [Fact]
    public async Task CA_027_4_the_version_active_in_production_has_the_hash_of_the_tested_development_version()
    {
        await Start();
        AddUser("dev.promoter", ("developer", development, null), ("reader", production, null));
        AddUser("prod.approver", ("approver", production, null));
        var developer = await As("dev.promoter");
        var approver = await As("prod.approver");
        var (flowId, tested) = await DevelopmentFlow(developer, "promoted_flow", PromotedFlow("promoted_flow", "erp.login"));
        await ProductionSecret("erp.login");

        var requested = await Send(developer, HttpMethod.Post, "promotions", new { flowId, note = "fake release" }, key: "fake-key-promotion-0001");
        Assert.True(requested.Status == HttpStatusCode.Created, requested.Text);
        var id = (string)requested.Body!["id"]!;
        Assert.Equal(("pending", "development", "production", (string?)tested["contentHash"]),
            ((string?)requested.Body["status"], (string?)requested.Body["sourceEnvironment"], (string?)requested.Body["targetEnvironment"], (string?)requested.Body["contentHash"]));
        var stepType = requested.Body["validation"]!["stepTypes"]![0]!;
        Assert.Equal(("http.request", true), ((string?)stepType["name"], (bool)stepType["copied"]!));
        Assert.Equal(["erp.login"], requested.Body["validation"]!["credentials"]!.AsArray().Select(c => (string?)c));
        // The same key answers the same request; a second request of the version still pending answers the first.
        var replayed = await Send(developer, HttpMethod.Post, "promotions", new { flowId, note = "fake release" }, key: "fake-key-promotion-0001");
        Assert.Equal((HttpStatusCode.OK, id, "true"), (replayed.Status, (string?)replayed.Body!["id"], replayed.Response.Headers.GetValues(FlowRoutes.ReplayedHeader).Single()));
        Assert.Equal(id, (string?)(await Send(developer, HttpMethod.Post, "promotions", new { flowId })).Body!["id"]);
        Assert.Equal("1", Scalar("SELECT count(*) FROM promotion_requests;"));

        var listed = await Send(approver, HttpMethod.Get, "promotions?environment=production&status=pending");
        Assert.Equal(id, (string?)listed.Body!["items"]![0]!["id"]);
        Assert.True((bool)listed.Body["items"]![0]!["selfApprovalAllowed"]!);

        var approved = await Send(approver, HttpMethod.Post, $"promotions/{id}/approve", new { note = "fake review done" });
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Text);
        Assert.Equal(("approved", false), ((string?)approved.Body!["status"], (bool?)approved.Body["selfApproved"]));
        var productionFlow = await Send(approver, HttpMethod.Get, $"flows/{(string)approved.Body["targetFlowId"]!}");
        Assert.Equal(HttpStatusCode.OK, productionFlow.Status);
        var active = productionFlow.Body!["activeVersion"]!;
        Assert.Equal(((string?)tested["contentHash"], (int)tested["number"]!, "promotion", (string?)approved.Body["targetVersionId"]),
            ((string?)active["contentHash"], (int)active["number"]!, (string?)active["origin"], (string?)active["id"]));
        Assert.Equal("production", (string?)productionFlow.Body["environment"]);
        // Production has no folder named a, the folder of the tested flow: the copy goes to the default folder.
        Assert.Equal("default", Scalar($"SELECT f.name FROM folders f JOIN flows x ON x.folder_id = f.id WHERE x.id = '{(string)approved.Body["targetFlowId"]!}';"));
        // The step type production lacked was copied with the same content.
        Assert.Equal(Scalar($"SELECT v.content_hash FROM step_type_versions v JOIN step_types t ON t.id = v.step_type_id WHERE t.environment_id = '{development}' AND t.name = 'http.request' AND v.version = '1.0.0';"),
            Scalar($"SELECT v.content_hash FROM step_type_versions v JOIN step_types t ON t.id = v.step_type_id WHERE t.environment_id = '{production}' AND t.name = 'http.request' AND v.version = '1.0.0';"));
        Assert.Equal("promotion", Scalar($"SELECT reason FROM flow_activations WHERE promotion_request_id = '{id}';"));
        var record = Assert.Single(Audit("promotion.approve"));
        Assert.Equal(("allowed", "prod.approver", production), (record.Result, record.Actor, record.Environment));
        Assert.Contains("\"selfApproved\":false", record.Detail, StringComparison.Ordinal);
        Assert.Single(Audit("promotion.request"));

        // A decided request is not decided again, nor withdrawn.
        Assert.Equal(HttpStatusCode.Conflict, (await Send(approver, HttpMethod.Post, $"promotions/{id}/approve")).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(developer, HttpMethod.Post, $"promotions/{id}/withdraw")).Status);
        var read = await Send(developer, HttpMethod.Get, $"promotions/{id}");
        Assert.Equal(("approved", "fake review done"), ((string?)read.Body!["status"], (string?)read.Body["note"]));
    }

    [Fact]
    public async Task CA_027_1_a_promotion_by_a_user_without_the_approval_permission_is_refused()
    {
        await Start();
        AddUser("dev.requester", ("developer", development, null), ("developer", production, null));
        AddUser("prod.operator", ("operator", production, null));
        AddUser("dev.approver", ("approver", development, null), ("reader", production, null));
        AddUser("prod.approver", ("approver", production, null));
        var developer = await As("dev.requester");
        var (flowId, _) = await DevelopmentFlow(developer, "guarded_flow", Flow("guarded_flow"));
        var id = (string)(await Send(developer, HttpMethod.Post, "promotions", new { flowId })).Body!["id"]!;

        // Neither the requester (a Developer of production), an Operator of production, nor an Approver of
        // development decides a promotion to production.
        foreach (var name in new[] { "dev.requester", "prod.operator", "dev.approver" })
        {
            var caller = await As(name);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Post, $"promotions/{id}/approve")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(caller, HttpMethod.Post, $"promotions/{id}/reject")).Status);
        }

        Assert.Equal("pending", Scalar($"SELECT status FROM promotion_requests WHERE id = '{id}';"));
        Assert.Equal("0", Scalar("SELECT count(*) FROM flows WHERE flow_key = 'guarded_flow' AND environment_id = '" + production + "';"));
        Assert.Equal(6, Audit("authorization.denied").Count(a => a.Detail.Contains("\"operation\":\"promotion.", StringComparison.Ordinal)));
        // Out of reach, or a made-up id, is 404; another user may not withdraw it.
        AddUser("nobody", ("reader", development, folderA));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(await As("prod.operator"), HttpMethod.Get, $"promotions/{Guid.CreateVersion7()}")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(await As("prod.approver"), HttpMethod.Post, $"promotions/{id}/withdraw")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(await As("nobody"), HttpMethod.Get, $"promotions/{id}")).Status);

        // The Approver of production rejects with a note; a rejected request is not approved later.
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Decide(await As("prod.approver"), id, "reject", "\"9\"")).Status);
        var rejected = await Decide(await As("prod.approver"), id, "reject", "\"1\"", "fake reason");
        Assert.Equal((HttpStatusCode.OK, "rejected", "fake reason"), (rejected.Status, (string?)rejected.Body!["status"], (string?)rejected.Body["note"]));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(await As("prod.approver"), HttpMethod.Post, $"promotions/{id}/approve")).Status);
        Assert.Single(Audit("promotion.reject"));

        // The requester withdraws its own request.
        var again = (string)(await Send(developer, HttpMethod.Post, "promotions", new { flowId })).Body!["id"]!;
        Assert.NotEqual(id, again);
        Assert.Equal("withdrawn", (string?)(await Send(developer, HttpMethod.Post, $"promotions/{again}/withdraw")).Body!["status"]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(developer, HttpMethod.Post, $"promotions/{again}/withdraw", "[]")).Status);
        Assert.Single(Audit("promotion.withdraw"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(developer, HttpMethod.Post, "promotions", new { flowId = "nope" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(developer, HttpMethod.Post, "promotions", "[1]")).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(developer, HttpMethod.Post, "promotions", new { flowId, versionId = Guid.CreateVersion7().ToString() })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(developer, HttpMethod.Get, "promotions?status=lost")).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(developer, HttpMethod.Get, "promotions?limit=0")).Status);
    }

    [Fact]
    public async Task RF_027_self_approval_is_recorded_and_refused_once_the_local_cli_turns_it_off()
    {
        await Start();
        AddUser("dev.both", ("developer", development, null), ("approver", production, null));
        var both = await As("dev.both");
        var (flowId, _) = await DevelopmentFlow(both, "self_flow", Flow("self_flow"));
        var first = (string)(await Send(both, HttpMethod.Post, "promotions", new { flowId })).Body!["id"]!;
        var approved = await Send(both, HttpMethod.Post, $"promotions/{first}/approve");
        Assert.Equal((HttpStatusCode.OK, true), (approved.Status, (bool?)approved.Body!["selfApproved"]));
        Assert.Contains("\"selfApproved\":true", Assert.Single(Audit("promotion.approve")).Detail, StringComparison.Ordinal);

        var shown = Local("promotion", "self-approval");
        Assert.Equal((0, "the requester of a promotion may approve it (recorded and flagged); refusing it is recommended in production\n"),
            (shown.Code, shown.Out.ReplaceLineEndings("\n")));
        var refused = Local("promotion", "self-approval", "--refuse");
        Assert.Equal((0, "the requester of a promotion may not approve it\n"), (refused.Code, refused.Out.ReplaceLineEndings("\n")));
        var setting = Assert.Single(Audit("promotion.self_approval_set"));
        Assert.Equal("FAKE\\admin", setting.Actor);

        await Send(both, HttpMethod.Post, $"flows/{flowId}/versions", new { content = Flow("self_flow").Replace("x.example", "z.example", StringComparison.Ordinal) });
        var second = await Send(both, HttpMethod.Post, "promotions", new { flowId });
        Assert.False((bool)second.Body!["selfApprovalAllowed"]!);
        var denied = await Send(both, HttpMethod.Post, $"promotions/{(string)second.Body["id"]!}/approve");
        Assert.Equal((HttpStatusCode.Forbidden, "promotion.self_approval_disabled"), (denied.Status, (string?)denied.Body!["code"]));
        Assert.Contains(Audit("authorization.denied"), a => a.Detail.Contains("promotion.self_approval_disabled", StringComparison.Ordinal));
        Assert.Equal(0, Local("promotion", "self-approval", "--allow").Code);
        Assert.Equal(HttpStatusCode.OK, (await Send(both, HttpMethod.Post, $"promotions/{(string)second.Body["id"]!}/approve")).Status);
        Assert.Equal(64, Local("promotion", "self-approval", "--maybe").Code);
    }

    [Fact]
    public async Task CA_027_3_a_promotion_fails_listing_the_libraries_and_credentials_missing_in_production()
    {
        await Start();
        AddUser("dev.promoter", ("developer", development, null), ("reader", production, null));
        AddUser("prod.approver", ("approver", production, null));
        var developer = await As("dev.promoter");
        // A step type that needs a library the catalog lacks, as one published before the catalog was checked.
        var manifest = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Catalog", "http.request@1.0.0.json")).Replace("\"name\": \"http.request\"", "\"name\": \"fake.lib_step\"", StringComparison.Ordinal);
        var withLibrary = JsonNode.Parse(manifest)!.AsObject();
        withLibrary["dependencies"] = new JsonArray(new JsonObject { ["name"] = "fake-lib", ["version"] = "9.9.9" });
        using (var connection = PlatformDatabase.Open(core!.DatabasePath))
        {
            new StepTypeStore(connection, Data, new AuditTrail(connection, TimeProvider.System), TimeProvider.System).Publish(development, withLibrary.ToJsonString(),
                new Dictionary<string, byte[]> { ["src/http_request/main.py"] = Encoding.UTF8.GetBytes("# fake step\n") }, "custom",
                new AutomatRpa.Abstractions.Audit.AuditActor("system", null, "tester", "system"));
        }

        var content = PromotedFlow("blocked_flow", "erp.missing").Replace("http.request@1.0.0", "fake.lib_step@1.0.0", StringComparison.Ordinal)
            + "  - id: child\n    flow: never_promoted@1\n";
        var (child, _) = await DevelopmentFlow(developer, "never_promoted", Flow("never_promoted"));
        Assert.NotEmpty(child);
        var (flowId, _) = await DevelopmentFlow(developer, "blocked_flow", content);

        var refused = await Send(developer, HttpMethod.Post, "promotions", new { flowId });
        Assert.True(refused.Status == HttpStatusCode.Conflict, refused.Text);
        Assert.Equal("promotion.validation_failed", (string?)refused.Body!["code"]);
        var errors = refused.Body["errors"]!.AsArray().Select(e => ((string?)e!["code"], (string?)e["path"])).ToList();
        Assert.Contains(("promotion.missing_library", "fake-lib==9.9.9"), errors);
        Assert.Contains(("promotion.missing_credential", "erp.missing"), errors);
        Assert.Contains(("promotion.missing_subflow", "never_promoted@1"), errors);
        Assert.Equal("0", Scalar("SELECT count(*) FROM promotion_requests;"));

        // With the credential registered, the library is still listed.
        await ProductionSecret("erp.missing");
        var still = await Send(developer, HttpMethod.Post, "promotions", new { flowId });
        Assert.Equal(HttpStatusCode.Conflict, still.Status);
        Assert.DoesNotContain(still.Body!["errors"]!.AsArray(), e => (string?)e!["code"] == "promotion.missing_credential");

        // A version number taken in production by another content is a conflict too (DEC-139).
        var (other, _) = await DevelopmentFlow(developer, "numbered_flow", Flow("numbered_flow"));
        Sql($"""
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('taken-flow', '{production}', '{folderP}', 'numbered_flow', 'tester', 0);
            INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at)
            VALUES ('taken-version', 'taken-flow', 1, 'x', 'sha256:other', 'automatrpa/flow/v1', 'promotion', 'tester', 0);
            """);
        var taken = await Send(developer, HttpMethod.Post, "promotions", new { flowId = other });
        Assert.Equal(("promotion.version_conflict", "numbered_flow@1"), ((string?)taken.Body!["errors"]![0]!["code"], (string?)taken.Body["errors"]![0]!["path"]));
    }

    [Fact]
    public async Task CA_027_5_the_previous_production_version_is_reactivated_in_one_operation_with_an_audit_record()
    {
        await Start();
        AddUser("dev.promoter", ("developer", development, null), ("reader", production, null));
        AddUser("prod.approver", ("approver", production, null));
        var developer = await As("dev.promoter");
        var approver = await As("prod.approver");
        var (flowId, first) = await DevelopmentFlow(developer, "reverted_flow", Flow("reverted_flow"));
        var one = await Promote(developer, approver, flowId);
        var second = await Send(developer, HttpMethod.Post, $"flows/{flowId}/versions", new { content = Flow("reverted_flow").Replace("x.example", "w.example", StringComparison.Ordinal) });
        Assert.Equal(HttpStatusCode.Created, second.Status);
        var two = await Promote(developer, approver, flowId);
        var productionFlowId = (string)two["targetFlowId"]!;
        Assert.Equal((string?)one["targetFlowId"], productionFlowId);

        var before = await Send(approver, HttpMethod.Get, $"flows/{productionFlowId}");
        Assert.Equal(2, (int)before.Body!["activeVersion"]!["number"]!);
        // The Developer, who only reads production, may not revert.
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(developer, HttpMethod.Post, $"flows/{productionFlowId}/revert")).Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Revert(approver, productionFlowId, "\"99\"")).Status);

        var reverted = await Revert(approver, productionFlowId, before.Response.Headers.ETag!.Tag);
        Assert.True(reverted.Status == HttpStatusCode.OK, reverted.Text);
        Assert.Equal((1, (string?)first["contentHash"]), ((int)reverted.Body!["activeVersion"]!["number"]!, (string?)reverted.Body["activeVersion"]!["contentHash"]));
        var record = Assert.Single(Audit("flow.version.revert"));
        Assert.Equal(("allowed", "prod.approver", production), (record.Result, record.Actor, record.Environment));
        Assert.Contains("\"replacedVersionNumber\":2", record.Detail, StringComparison.Ordinal);
        Assert.Equal("revert", Scalar($"SELECT reason FROM flow_activations WHERE flow_id = '{productionFlowId}' ORDER BY activated_at DESC, rowid DESC LIMIT 1;"));

        // A flow with a single version has nothing to go back to.
        var (lonely, _) = await DevelopmentFlow(developer, "lonely_flow", Flow("lonely_flow"));
        var lonelyProduction = (string)(await Promote(developer, approver, lonely))["targetFlowId"]!;
        var nothing = await Send(approver, HttpMethod.Post, $"flows/{lonelyProduction}/revert");
        Assert.Equal((HttpStatusCode.Conflict, "flow.no_previous_version"), (nothing.Status, (string?)nothing.Body!["code"]));
    }

    /// <summary>A flow that calls <c>http.request@1.0.0</c> with the credential <paramref name="credential"/>.</summary>
    private static string PromotedFlow(string key, string credential) => $"""
        schema: automatrpa/flow/v1
        id: {key}
        steps:
          - id: call
            uses: http.request@1.0.0
            credentials: {"{"} auth: {credential} {"}"}
            with: {"{"} url: https://x.example {"}"}
        """.ReplaceLineEndings("\n") + "\n";

    /// <summary>Creates a development flow in folder a and answers its id and active version.</summary>
    private async Task<(string FlowId, JsonNode Version)> DevelopmentFlow(Caller developer, string key, string content)
    {
        var created = await Send(developer, HttpMethod.Post, "flows", new { environment = "development", folderId = folderA, content });
        Assert.True(created.Status == HttpStatusCode.Created, created.Text);
        return ((string)created.Body!["id"]!, created.Body["activeVersion"]!);
    }

    /// <summary>Registers a fake secret in production as the administrator.</summary>
    private async Task ProductionSecret(string name)
    {
        var created = await Send(await As("root.admin"), HttpMethod.Post, "secrets",
            new { environment = "production", name, type = "username_password", value = new { username = "fake.user", password = "fake-pass-0001" } });
        Assert.True(created.Status == HttpStatusCode.Created, created.Text);
    }

    /// <summary>Requests the promotion of the active version of <paramref name="flowId"/> and approves it.</summary>
    private static async Task<JsonObject> Promote(Caller developer, Caller approver, string flowId)
    {
        var requested = await Send(developer, HttpMethod.Post, "promotions", new { flowId });
        Assert.True(requested.Status == HttpStatusCode.Created, requested.Text);
        var approved = await Send(approver, HttpMethod.Post, $"promotions/{(string)requested.Body!["id"]!}/approve");
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Text);
        return approved.Body!;
    }

    private static async Task<Reply> Decide(Caller caller, string id, string decision, string ifMatch, string? note = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"promotions/{id}/{decision}")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { note }),
        };
        request.Headers.Add(PublicApi.CsrfHeader, caller.Csrf);
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        var response = await caller.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var answer = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, answer.TrimStart().StartsWith('{') ? JsonNode.Parse(answer)!.AsObject() : null, answer, response);
    }

    private static async Task<Reply> Revert(Caller caller, string flowId, string ifMatch)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"flows/{flowId}/revert");
        request.Headers.Add(PublicApi.CsrfHeader, caller.Csrf);
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        var response = await caller.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var answer = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, answer.TrimStart().StartsWith('{') ? JsonNode.Parse(answer)!.AsObject() : null, answer, response);
    }
}
