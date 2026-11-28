extern alias CliHost;
extern alias CoreHost;

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using CoreHost::AutomatRpa.Core.Host.Api;
using AdminCommands = CliHost::AutomatRpa.Cli.AdminCommands;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The signed promotion packages between separate installations (RF-027, ADR-010), exercised inside one
/// mixed installation that pins its own key as an origin: the local CLI creates, exports and rotates the key and
/// pins an origin only with the right fingerprint (RF-018); the export is signed; the import verifies the package,
/// refuses a changed one whole (CA-027.2), never activates the version (DEC-27), and is idempotent; a removed key
/// refuses its packages from then on. Every step is audited (RF-020).</summary>
public sealed partial class UserRoutesTests
{
    [Fact]
    public async Task CA_027_2_a_signed_package_imports_into_production_only_intact_and_activates_only_on_approval()
    {
        await Start();
        AddUser("dev.exporter", ("developer", development, null), ("reader", production, null));
        AddUser("prod.importer", ("approver", production, null));
        var developer = await As("dev.exporter");
        var importer = await As("prod.importer");
        var admin = await As("root.admin");
        var (_, tested) = await DevelopmentFlow(developer, "packaged_flow", PromotedFlow("packaged_flow", "erp.login"));
        var versionId = (string)tested["id"]!;

        // No key yet: nothing to sign with.
        var none = await Package(developer, versionId);
        Assert.Equal((HttpStatusCode.Conflict, "promotion.no_key"), (none.Status, (string?)JsonNode.Parse(none.Text)!["code"]));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Get, "promotion/key")).Status);

        var created = Local("promotion", "key", "create");
        Assert.True(created.Code == Cli.Ok, created.Err);
        var shown = await Send(admin, HttpMethod.Get, "promotion/key");
        var keyId = (string)shown.Body!["keyId"]!;
        Assert.Equal(("dev-file", core!.Setup.Current()!.Id), ((string?)shown.Body["provider"], (string?)shown.Body["installationId"]));
        Assert.Contains(keyId[7..15], created.Out, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(developer, HttpMethod.Get, "promotion/key")).Status);

        // The public key leaves through the CLI; an origin is pinned only with its fingerprint, typed with spaces or not.
        var keyFile = Path.Combine(directory, "fake-origin.key.json");
        Assert.Equal(Cli.Ok, Local("promotion", "key", "export", "--out", keyFile).Code);
        Assert.Equal(AdminCommands.Failed, Local("promotion", "key", "export", "--out", keyFile).Code);
        var wrong = Local("promotion", "origin", "add", "--name", "fake-dev", "--key-file", keyFile, "--fingerprint", "sha256:" + new string('0', 64));
        Assert.Equal(Cli.Invalid, wrong.Code);
        Assert.Contains("nothing was pinned", wrong.Err, StringComparison.Ordinal);
        Assert.Equal("0", Scalar("SELECT count(*) FROM promotion_origins;"));
        var spaced = "SHA256:" + string.Join(' ', Enumerable.Range(0, 8).Select(i => keyId[(7 + (i * 8))..(15 + (i * 8))].ToUpperInvariant()));
        var pinned = Local("promotion", "origin", "add", "--name", "fake-dev", "--key-file", keyFile, "--fingerprint", spaced);
        Assert.True(pinned.Code == Cli.Ok, pinned.Err);
        Assert.NotEqual(Cli.Ok, Local("promotion", "origin", "add", "--name", "fake-dev", "--key-file", keyFile, "--fingerprint", keyId).Code);
        Assert.Contains("fake-dev", Local("promotion", "origin", "list").Out, StringComparison.Ordinal);
        var origins = await Send(admin, HttpMethod.Get, "promotion/origins");
        Assert.Equal((keyId, true), ((string?)origins.Body!["items"]![0]!["keys"]![0]!["keyId"], (bool)origins.Body["items"]![0]!["keys"]![0]!["active"]!));

        // A flow whose credential production lacks is refused whole, with the stable code.
        var zip = await Package(developer, versionId);
        Assert.True(zip.Status == HttpStatusCode.OK, zip.Text);
        Assert.Equal(HttpStatusCode.Forbidden, (await Import(developer, zip.Bytes)).Status);
        var missing = await Import(importer, zip.Bytes);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "promotion.package_refused", "missing-credential"),
            (missing.Status, (string?)missing.Body!["code"], (string?)missing.Body["errors"]![0]!["code"]));
        await ProductionSecret("erp.login");

        // A changed byte of the package is refused whole, and nothing reaches production.
        var tampered = (byte[])zip.Bytes.Clone();
        tampered[tampered.Length / 2] ^= 0x01;
        var refused = await Import(importer, tampered);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "promotion.package_refused"), (refused.Status, (string?)refused.Body!["code"]));
        Assert.Equal("0", Scalar($"SELECT count(*) FROM flows WHERE flow_key = 'packaged_flow' AND environment_id = '{production}';"));

        var imported = await Import(importer, zip.Bytes);
        Assert.True(imported.Status == HttpStatusCode.Created, imported.Text);
        Assert.Equal(("imported", keyId, (string?)tested["contentHash"], 1), ((string?)imported.Body!["outcome"], (string?)imported.Body["keyId"],
            (string?)imported.Body["contentHash"], (int)imported.Body["versionNumber"]!));
        var targetFlowId = (string)imported.Body["targetFlowId"]!;
        var promotionId = (string)imported.Body["promotionId"]!;
        // Imported is only available: the activation is still an approval (DEC-27).
        var waiting = await Send(importer, HttpMethod.Get, $"flows/{targetFlowId}");
        Assert.Null(waiting.Body!["activeVersion"]);
        Assert.Equal("promotion", Scalar($"SELECT origin FROM flow_versions WHERE id = '{(string)imported.Body["targetVersionId"]!}';"));
        var pending = await Send(importer, HttpMethod.Get, $"promotions/{promotionId}");
        Assert.Equal(("pending", null, "production", "packaged_flow"), ((string?)pending.Body!["status"], (string?)pending.Body["sourceEnvironment"],
            (string?)pending.Body["targetEnvironment"], (string?)pending.Body["flowKey"]));

        // The same package again answers the first import.
        var again = await Import(importer, zip.Bytes);
        Assert.Equal((HttpStatusCode.OK, "already_imported", promotionId), (again.Status, (string?)again.Body!["outcome"], (string?)again.Body["promotionId"]));
        Assert.Equal("1", Scalar($"SELECT count(*) FROM flow_versions v JOIN flows f ON f.id = v.flow_id WHERE f.flow_key = 'packaged_flow' AND f.environment_id = '{production}';"));

        var approved = await Send(importer, HttpMethod.Post, $"promotions/{promotionId}/approve", new { note = "fake review of the package" });
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Text);
        var active = (await Send(importer, HttpMethod.Get, $"flows/{targetFlowId}")).Body!["activeVersion"]!;
        Assert.Equal(((string?)tested["contentHash"], 1, (string?)imported.Body["targetVersionId"]), ((string?)active["contentHash"], (int)active["number"]!, (string?)active["id"]));

        Assert.Equal(
            ["exported:exported:", "imported:refused:missing-credential", "imported:refused:tampered", "imported:imported:", "imported:already_imported:"],
            Rows("SELECT direction || ':' || outcome || ':' || coalesce(refusal_reason, '') FROM promotion_packages ORDER BY at, id;")
                .Select(r => r.StartsWith("imported:refused:", StringComparison.Ordinal) && r != "imported:refused:missing-credential" ? "imported:refused:tampered" : r));
        Assert.Single(Audit("promotion.export"));
        Assert.Equal(["denied", "denied", "allowed", "allowed"], Audit("promotion.import").Select(a => a.Result));
        Assert.Contains(Audit("promotion.approve"), a => a.Detail.Contains("\"imported\":true", StringComparison.Ordinal));
        Assert.Single(Audit("promotion.origin_pin"));
        Assert.Single(Audit("promotion.key_create"));

        // A removed key refuses its packages from now on; the version already imported stays.
        Assert.Equal(Cli.Ok, Local("promotion", "origin", "remove-key", spaced).Code);
        var removed = await Import(importer, zip.Bytes);
        Assert.Equal("removed-key", (string?)removed.Body!["errors"]![0]!["code"]);
        Assert.Single(Audit("promotion.origin_unpin"));
        Assert.Contains("removed", Local("promotion", "origin", "list").Out, StringComparison.Ordinal);

        // A new key retires the one before, whose stored key the core deletes.
        var rotated = Local("promotion", "key", "create");
        Assert.Contains("is retired", rotated.Out, StringComparison.Ordinal);
        Assert.Equal("deleted", Scalar($"SELECT status FROM promotion_keys WHERE key_id = '{keyId}';"));
        Assert.Single(Directory.GetFiles(Path.Combine(Data, "dev-keys"), "AutomatRPA-promotion-*"));
        Assert.Single(Audit("promotion.key_delete"));
    }

    [Fact]
    public async Task RF_018_the_promotion_trust_changes_only_with_a_valid_key_file_a_p256_key_and_its_fingerprint()
    {
        await Start();
        var admin = await As("root.admin");
        Assert.Equal("no origin is pinned\n", Local("promotion", "origin", "list").Out.ReplaceLineEndings("\n"));
        Assert.NotEqual(Cli.Ok, Local("promotion", "key", "export", "--out", Path.Combine(directory, "none.json")).Code);
        Assert.NotEqual(Cli.Ok, Local("promotion", "origin", "remove-key", "sha256:" + new string('a', 64)).Code);
        Assert.NotEqual(Cli.Ok, Local("promotion", "origin", "add", "--name", "x", "--key-file", "f").Code);
        Assert.NotEqual(Cli.Ok, Local("promotion", "origin", "add", "--name", "x", "--name", "y", "--key-file", "f").Code);
        Assert.NotEqual(Cli.Ok, Local("promotion", "key", "create", "--provider", "hsm").Code);

        // A file that is missing, not JSON, or of another format pins nothing.
        var file = Path.Combine(directory, "fake-key.json");
        string Add(string name, string fingerprint) => Local("promotion", "origin", "add", "--name", name, "--key-file", file, "--fingerprint", fingerprint).Err;
        Assert.Contains("is not a promotion key file", Add("x", "sha256:00"), StringComparison.Ordinal);
        File.WriteAllText(file, "not json");
        Assert.Contains("is not a promotion key file", Add("x", "sha256:00"), StringComparison.Ordinal);
        File.WriteAllText(file, """{"format":"other/v1","installationId":"x","publicKey":""}""");
        Assert.Contains("of format", Add("x", "sha256:00"), StringComparison.Ordinal);

        // A key that is not ECDSA P-256 is refused by the core even with the right fingerprint.
        using (var p384 = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP384))
        {
            var spki = p384.ExportSubjectPublicKeyInfo();
            File.WriteAllText(file, new JsonObject
            {
                ["format"] = "automatrpa-promotion-key/v1",
                ["installationId"] = "00000000-0000-7000-8000-0000000000aa",
                ["publicKey"] = Convert.ToBase64String(spki),
            }.ToJsonString());
            Assert.NotEqual(Cli.Ok, Local("promotion", "origin", "add", "--name", "p384", "--key-file", file, "--fingerprint",
                AutomatRpa.Core.Promotion.PromotionPackage.KeyId(spki)).Code);
        }

        // Two origins may not share a key, a name or an installation.
        using var origin = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var publicKey = origin.ExportSubjectPublicKeyInfo();
        var keyId = AutomatRpa.Core.Promotion.PromotionPackage.KeyId(publicKey);
        File.WriteAllText(file, new JsonObject
        {
            ["format"] = "automatrpa-promotion-key/v1",
            ["installationId"] = "00000000-0000-7000-8000-0000000000bb",
            ["publicKey"] = Convert.ToBase64String(publicKey),
        }.ToJsonString());
        Assert.Equal(Cli.Ok, Local("promotion", "origin", "add", "--name", "fake-a", "--key-file", file, "--fingerprint", keyId).Code);
        Assert.NotEqual(Cli.Ok, Local("promotion", "origin", "add", "--name", "fake-b", "--key-file", file, "--fingerprint", keyId).Code);
        Assert.Single(Audit("promotion.origin_pin"));

        // The administration refuses a fingerprint that is not the key's, and a key the CLI did not create.
        var promotion = core!.Setup.Promotion;
        var actor = new AutomatRpa.Abstractions.Audit.AuditActor("os_user", "S-1-5-21-1-2-3-500", "FAKE\\admin", "cli");
        Assert.Throws<ArgumentException>(() => promotion.Pin("fake-c", "00000000-0000-7000-8000-0000000000cc", publicKey, "sha256:" + new string('0', 64), actor));
        Assert.Throws<ArgumentException>(() => promotion.Pin("fake-c", "00000000-0000-7000-8000-0000000000cc", [1, 2, 3], keyId, actor));
        Assert.Throws<ArgumentException>(() => promotion.CreateKey("dev-file", "AutomatRPA-promotion-missing", publicKey, actor));
        var name = CoreHost::AutomatRpa.Core.Host.Setup.PromotionSigningKeys.NewName(DateTimeOffset.UtcNow);
        var created = promotion.Keys.CreateDevelopment(name);
        Assert.Throws<ArgumentException>(() => promotion.CreateKey("dev-file", name, publicKey, actor));
        var (active, retired) = promotion.CreateKey("dev-file", name, created, actor);
        Assert.Equal((AutomatRpa.Core.Promotion.PromotionPackage.KeyId(created), (string?)null), (active.KeyId, retired));
        Assert.False(promotion.Unpin("sha256:" + new string('f', 64), actor));
        Assert.Equal((string?)active.KeyId, (string?)(await Send(admin, HttpMethod.Get, "promotion/key")).Body!["keyId"]);

        // The routes of a version or an import that is not there.
        AddUser("dev.reader", ("reader", development, null));
        AddUser("prod.checker", ("approver", production, null));
        var checker = await As("prod.checker");
        Assert.Equal(HttpStatusCode.NotFound, (await Package(admin, Guid.CreateVersion7().ToString())).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Package(admin, "not-an-id")).Status);
        // The Administrator does not hold promotion.import (separation of duties); an Approver of production does.
        Assert.Equal(HttpStatusCode.Forbidden, (await Import(admin, "not a zip"u8.ToArray())).Status);
        var garbage = await Import(checker, "not a zip"u8.ToArray());
        Assert.Equal("structure", (string?)garbage.Body!["errors"]![0]!["code"]);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(checker, HttpMethod.Post, "promotion-packages?environment=development", "{}")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(await As("dev.reader"), HttpMethod.Get, "promotion/origins")).Status);
    }

    private sealed record Download(HttpStatusCode Status, byte[] Bytes, string Text);

    private static async Task<Download> Package(Caller caller, string versionId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"flow-versions/{versionId}/package");
        request.Headers.Add(PublicApi.CsrfHeader, caller.Csrf);
        var response = await caller.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var bytes = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        return new Download(response.StatusCode, bytes, System.Text.Encoding.UTF8.GetString(bytes));
    }

    private static async Task<Reply> Import(Caller caller, byte[] zip)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "promotion-packages") { Content = new ByteArrayContent(zip) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        request.Headers.Add(PublicApi.CsrfHeader, caller.Csrf);
        var response = await caller.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var answer = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, answer.TrimStart().StartsWith('{') ? JsonNode.Parse(answer)!.AsObject() : null, answer, response);
    }

    private List<string> Rows(string sql)
    {
        using var connection = AutomatRpa.Core.Persistence.PlatformDatabase.Open(core!.DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var rows = command.ExecuteReader();
        var list = new List<string>();
        while (rows.Read())
        {
            list.Add(rows.GetString(0));
        }

        return list;
    }
}
