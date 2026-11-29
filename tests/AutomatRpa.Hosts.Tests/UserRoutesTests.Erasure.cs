using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace AutomatRpa.Hosts.Tests;

/// <summary>Disabling and erasing a person (LGPD, RNF-016, RF-019, DEC-156): <c>PATCH /users/{id}</c> and
/// <c>DELETE /users/{id}</c>.</summary>
public sealed partial class UserRoutesTests
{
    [Fact]
    public async Task DEC_156_a_disabled_person_is_refused_at_once_and_an_enabled_one_logs_in_again()
    {
        await Start();
        var admin = await As("root.admin");
        var operatorId = AddUser("ops.person", ("operator", production, null));
        var session = await Login("ops.person");
        Assert.Equal(HttpStatusCode.OK, (await Send(session, HttpMethod.Get, "session")).Status);
        using var tokenClient = NewClient();
        var issued = await tokenClient.PostAsJsonAsync("tokens", new { username = "ops.person", password = Password }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);

        var disabled = await Send(admin, HttpMethod.Patch, $"users/{operatorId}", new { status = "disabled", displayName = "Ops Person", email = "ops@example.test" });
        Assert.Equal(HttpStatusCode.OK, disabled.Status);
        Assert.Equal(("disabled", "Ops Person", "ops@example.test"),
            ((string?)disabled.Body!["status"], (string?)disabled.Body["displayName"], (string?)disabled.Body["email"]));
        Assert.Equal("\"2\"", disabled.Response.Headers.ETag?.Tag);

        // The session and the personal token end with the change; a new login is refused like a wrong password.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(session, HttpMethod.Get, "session")).Status);
        Assert.Equal("0", Scalar($"SELECT COUNT(*) FROM api_tokens WHERE owner_user_id = '{operatorId}'"));
        using (var client = NewClient())
        {
            var refused = await client.PostAsJsonAsync("session", new { username = "ops.person", password = Password }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        // A stale version is refused; the current one enables the person, who logs in again with the same roles.
        var stale = await Send(admin, HttpMethod.Patch, $"users/{operatorId}", new { status = "active" }, ifMatch: "\"1\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(admin, HttpMethod.Patch, $"users/{operatorId}", new { status = "active" }, ifMatch: "\"2\"")).Status);
        var again = await Login("ops.person");
        Assert.Equal(["operator"], (await Send(again, HttpMethod.Get, "session")).Body!["roles"]!.AsArray().Select(r => (string)r!["role"]!));

        // The audit names the changed fields and the status, never the name or the address (RNF-016).
        var updates = Audit("user.update");
        Assert.Equal(2, updates.Count);
        Assert.All(updates, u => Assert.Equal(("allowed", "root.admin", operatorId), (u.Result, u.Actor, u.Target)));
        Assert.Equal(["displayName", "email", "status"], JsonNode.Parse(updates[0].Detail)!["changed"]!.AsArray().Select(n => (string)n!));
        Assert.DoesNotContain("ops@example.test", updates[0].Detail, StringComparison.Ordinal);
        Assert.Equal("disabled", (string?)JsonNode.Parse(updates[0].Detail)!["status"]!["after"]);
    }

    [Fact]
    public async Task DEC_156_an_update_refuses_other_fields_bad_values_and_an_unknown_person()
    {
        await Start();
        var admin = await As("root.admin");
        var id = AddUser("plain.person");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Patch, $"users/{id}", new { username = "renamed" })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Patch, $"users/{id}", new { status = "gone" })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Patch, $"users/{id}", new { email = "not an address" })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(admin, HttpMethod.Patch, $"users/{id}", new { displayName = "‮evil" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Patch, $"users/{Guid.CreateVersion7()}", new { status = "disabled" })).Status);

        // A null address removes it.
        Sql($"UPDATE users SET email = 'plain@example.test' WHERE id = '{id}';");
        var cleared = await Send(admin, HttpMethod.Patch, $"users/{id}", new JsonObject { ["email"] = null });
        Assert.Equal(HttpStatusCode.OK, cleared.Status);
        Assert.Null(cleared.Body!["email"]);
    }

    [Fact]
    public async Task DEC_156_erasing_a_person_removes_the_personal_data_and_keeps_the_records_that_refer_to_it()
    {
        await Start();
        var admin = await As("root.admin");
        var id = AddUser("leaving.person", ("developer", development, null));
        Sql($"UPDATE users SET email = 'leaving@example.test', last_login_at = 5 WHERE id = '{id}';");
        var session = await Login("leaving.person");
        var auditBefore = long.Parse(Scalar("SELECT COUNT(*) FROM audit_events"), System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin, HttpMethod.Delete, $"users/{id}")).Status);

        // The row stays for the records that point at it, with nothing that identifies the person.
        var erased = await Send(admin, HttpMethod.Get, $"users/{id}");
        Assert.Equal(HttpStatusCode.OK, erased.Status);
        Assert.Equal(($"erased-{id.Replace("-", string.Empty, StringComparison.Ordinal)}", "Erased user", "disabled"),
            ((string?)erased.Body!["username"], (string?)erased.Body["displayName"], (string?)erased.Body["status"]));
        Assert.Null(erased.Body["email"]);
        Assert.Null(erased.Body["lastLoginAt"]);
        Assert.Equal("!erased", Scalar($"SELECT password_hash FROM users WHERE id = '{id}'"));
        foreach (var table in new[] { "sessions", "role_grants", "auth_login_failures", "directory_memberships" })
        {
            Assert.Equal("0", Scalar($"SELECT COUNT(*) FROM {table} WHERE user_id = '{id}'"));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(session, HttpMethod.Get, "session")).Status);
        using (var client = NewClient())
        {
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await client.PostAsJsonAsync("session", new { username = "leaving.person", password = Password }, TestContext.Current.CancellationToken)).StatusCode);
        }

        // The name is free for a new person; the erased one is gone for every change.
        Assert.Equal(HttpStatusCode.Created, (await Send(admin, HttpMethod.Post, "users", new { username = "leaving.person", displayName = "New", password = NewPassword })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Delete, $"users/{id}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(admin, HttpMethod.Patch, $"users/{id}", new { status = "active" })).Status);

        // One record of the erasure, which does not carry the name; the records before it stay (RF-020).
        var erasure = Assert.Single(Audit("user.erase"));
        Assert.Equal(("allowed", "root.admin", id), (erasure.Result, erasure.Actor, erasure.Target));
        Assert.DoesNotContain("leaving", erasure.Detail, StringComparison.Ordinal);
        Assert.True(long.Parse(Scalar("SELECT COUNT(*) FROM audit_events"), System.Globalization.CultureInfo.InvariantCulture) > auditBefore);
        Assert.Equal("Erased user", Scalar("SELECT target_label FROM audit_events WHERE action = 'user.erase'"));
    }

    [Fact]
    public async Task DEC_156_nobody_disables_or_erases_themselves_the_last_administrator_or_a_person_of_an_environment_they_do_not_manage()
    {
        await Start();
        var admin = await As("root.admin");
        var rootId = await UserId("root.admin");
        var self = await Send(admin, HttpMethod.Delete, $"users/{rootId}");
        Assert.Equal((HttpStatusCode.Conflict, "user.self"), (self.Status, (string?)self.Body!["code"]));

        // Another administrator cannot take out root.admin while it is the last one of production.
        AddUser("dev.admin", ("administrator", development, null));
        var devAdmin = await Login("dev.admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(devAdmin, HttpMethod.Patch, $"users/{rootId}", new { status = "disabled" })).Status);
        var both = AddUser("both.admin", ("administrator", development, null), ("administrator", production, null));
        var bothAdmin = await Login("both.admin");
        Assert.Equal(HttpStatusCode.NoContent, (await Send(bothAdmin, HttpMethod.Delete, $"users/{rootId}")).Status);
        var last = await Send(await Login("dev.admin"), HttpMethod.Delete, $"users/{both}");
        Assert.Equal(HttpStatusCode.Forbidden, last.Status);
        var lastProduction = await Send(bothAdmin, HttpMethod.Patch, $"users/{both}", new { status = "disabled" });
        Assert.Equal((HttpStatusCode.Conflict, "user.self"), (lastProduction.Status, (string?)lastProduction.Body!["code"]));

        // A person without users.manage is refused before the body is read, and audited.
        var reader = AddUser("just.reader", ("reader", production, null));
        var refused = await Send(await Login("just.reader"), HttpMethod.Delete, $"users/{both}");
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Contains(Audit("authorization.denied"), a => a.Actor == "just.reader");
        Assert.NotEqual(string.Empty, reader);
    }
}
