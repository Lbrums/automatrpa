extern alias CliHost;
extern alias CoreHost;

using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host;
using CoreHost::AutomatRpa.Core.Host.Admin;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The conventions of the public API on the core's own host (RF-017, RF-019; API specification, section
/// 2): credentials on every route but the liveness (RNF-002), browser sessions with CSRF, lockout after failed
/// logins (CA-019.3), RFC 9457 problems without internals (CA-017.3), correlation ids, TLS 1.2 or later, and
/// 503 in maintenance mode (ADR-013, rule 7).</summary>
public sealed partial class PublicApiTests : IAsyncDisposable
{
    private const string AdminPassword = "fake-Admin-pass-0001";

    private readonly string directory = Directory.CreateTempSubdirectory("arp-api-").FullName;
    private CoreRuntime? core;
    private HttpClient? client;
    private string? pinned;

    private string Data => Path.Combine(directory, "data");

    private string Socket => Path.Combine(directory, "admin", "admin.sock");

    public async ValueTask DisposeAsync()
    {
        client?.Dispose();
        if (core is not null)
        {
            await core.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    private async Task Start(bool maintenance = false, bool setUp = true, ApiRateLimitOptions? limits = null,
        Action<Microsoft.AspNetCore.Routing.RouteGroupBuilder>? routes = null)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport of the administration channel");
        client?.Dispose();
        if (core is not null)
        {
            await core.DisposeAsync();
        }

        core = await CoreRuntime.StartAsync(new CoreOptions(Data, "1.2.3-test")
        {
            Maintenance = maintenance,
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = Socket,
            AdminCallers = new FixedCallers(new AdminCaller("FAKE\\admin", "S-1-5-21-1-2-3-500", "interactive", 77, 1, true, true, false, false)),
            SessionLimits = new AutomatRpa.Core.Identity.AuthenticationPolicy { FailureLimit = 3 },
            WebRoot = Path.Combine(directory, "web"),
            RateLimits = limits ?? new(),
        }, cancellation: TestContext.Current.CancellationToken);
        if (routes is not null)
        {
            core.ApiRoutes = routes;
        }

        if (setUp && core.Setup.Current() is null)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var code = Cli.Run(["setup", "--name", "Fake Corp", "--mode", "mixed", "--admin", "root.admin", "--tls-self-signed", "localhost,127.0.0.1",
                "--recovery-key-out", Path.Combine(directory, "recovery.key"), "--admin-socket", Socket], new StringReader($"{AdminPassword}\nfake recovery passphrase 0001\n"), output, error);
            Assert.True(code == Cli.Ok, error.ToString());
        }

        pinned = core.Setup.TlsKeyFingerprint();
        client = core.ApiAddress is null ? null : Client();
    }

    /// <summary>A client that trusts only the core's pinned key, keeps cookies and sends no credential by itself.</summary>
    private HttpClient Client(System.Security.Authentication.SslProtocols protocols = System.Security.Authentication.SslProtocols.None)
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = protocols,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && CertificateFingerprints.Of(new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate)) == pinned,
            },
        };
        return new HttpClient(handler) { BaseAddress = new Uri(core!.ApiAddress!, "/api/v1/") };
    }

    private async Task<(HttpStatusCode Status, JsonObject? Body, HttpResponseMessage Response)> Send(HttpMethod method, string path, object? body = null, string? csrf = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (csrf is not null)
        {
            request.Headers.Add(PublicApi.CsrfHeader, csrf);
        }

        var response = await client!.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, text.Length > 0 && text.TrimStart().StartsWith('{') ? JsonNode.Parse(text) as JsonObject : null, response);
    }

    private async Task<JsonObject> Login(string password = AdminPassword)
    {
        var (status, body, _) = await Send(HttpMethod.Post, "session", new { username = "root.admin", password });
        Assert.Equal(HttpStatusCode.OK, status);
        return body!;
    }

    private List<(string Action, string Result)> Audit()
    {
        using var connection = PlatformDatabase.Open(Path.Combine(Data, "platform.db"));
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT action, result FROM audit_events WHERE action LIKE 'auth.%' ORDER BY id;";
        using var rows = command.ExecuteReader();
        var list = new List<(string, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1)));
        }

        return list;
    }

    [Theory]
    [InlineData("GET", "session")]
    [InlineData("DELETE", "session")]
    [InlineData("GET", "installation")]
    [InlineData("GET", "flows")]
    [InlineData("POST", "runs")]
    [InlineData("GET", "no/such/route")]
    public async Task RNF_002_a_route_without_a_credential_answers_401_whether_it_exists_or_not(string method, string path)
    {
        await Start();

        var (status, body, response) = await Send(new HttpMethod(method), path);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("auth.required", (string?)body!["code"]);
    }

    [Fact]
    public async Task RNF_002_the_liveness_answers_without_a_credential_over_tls_1_2_or_later()
    {
        await Start();

        var (status, body, response) = await Send(HttpMethod.Get, "health/live");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("live", (string?)body!["status"]);
        Assert.True(response.Headers.Contains(PublicApi.CorrelationHeader));
        // The listener allows TLS 1.2 and 1.3 only (RNF-002): a client limited to 1.2 connects.
        using var tls12 = Client(System.Security.Authentication.SslProtocols.Tls12);
        Assert.Equal(HttpStatusCode.OK, (await tls12.GetAsync("health/live", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task RF_019_a_login_opens_a_session_cookie_and_the_session_says_who_and_with_which_roles()
    {
        await Start();

        var (_, _, login) = await Send(HttpMethod.Post, "session", new { username = "root.admin", password = AdminPassword });
        var cookie = login.Headers.GetValues("Set-Cookie").Single();
        var (status, session, _) = await Send(HttpMethod.Get, "session");

        Assert.StartsWith(PublicApi.CookieName + "=", cookie, StringComparison.Ordinal);
        foreach (var attribute in new[] { "secure", "httponly", "samesite=strict", "path=/" })
        {
            Assert.Contains(attribute, cookie, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("root.admin", (string?)session!["user"]!["username"]);
        Assert.Equal(["development", "production"], session["roles"]!.AsArray().Select(r => (string)r!["environment"]!).Order(StringComparer.Ordinal));
        Assert.All(session["roles"]!.AsArray(), r => Assert.Equal("administrator", (string?)r!["role"]));
        Assert.False(string.IsNullOrEmpty((string?)session["csrfToken"]));
        // The idle time, so the interface warns before the session ends (WCAG 2.2.1, DEC-158).
        Assert.Equal(30 * 60 * 1000L, (long?)session["idleTimeoutMs"]);
        var installation = (await Send(HttpMethod.Get, "installation")).Body!;
        Assert.Equal("mixed", (string?)installation["mode"]);
        Assert.Equal("v1", (string?)installation["apiVersion"]);
    }

    [Fact]
    public async Task RF_019_an_unsafe_method_of_a_browser_session_needs_its_csrf_token()
    {
        await Start();
        var session = await Login();

        var without = await Send(HttpMethod.Delete, "session");
        var wrong = await Send(HttpMethod.Delete, "session", csrf: "not-the-token");
        Assert.Equal((HttpStatusCode.Forbidden, "csrf.invalid"), (without.Status, (string?)without.Body!["code"]));
        Assert.Equal(HttpStatusCode.Forbidden, wrong.Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "session")).Status);

        var logout = await Send(HttpMethod.Delete, "session", csrf: session["csrfToken"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NoContent, logout.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "session")).Status);
        Assert.Contains(("auth.logout", "allowed"), Audit());
    }

    [Fact]
    public async Task CA_019_3_after_the_configured_number_of_failures_the_account_is_locked_and_the_event_is_audited()
    {
        await Start();

        for (var i = 0; i < 2; i++)
        {
            var failed = await Send(HttpMethod.Post, "session", new { username = "root.admin", password = "wrong-password-000" });
            Assert.Equal((HttpStatusCode.Unauthorized, "auth.invalid_credentials"), (failed.Status, (string?)failed.Body!["code"]));
        }

        // The third failure in the window locks the account; then even the right password is refused.
        var third = await Send(HttpMethod.Post, "session", new { username = "root.admin", password = "wrong-password-000" });
        var locked = await Send(HttpMethod.Post, "session", new { username = "root.admin", password = AdminPassword });

        Assert.Equal((HttpStatusCode.Locked, "auth.account_locked"), (third.Status, (string?)third.Body!["code"]));
        Assert.Equal((HttpStatusCode.Locked, "auth.account_locked"), (locked.Status, (string?)locked.Body!["code"]));
        var audit = Audit();
        Assert.Equal(4, audit.Count(a => a == ("auth.login.failed", "denied")));
        Assert.Single(audit, a => a.Action == "auth.account.locked");
        // A name that does not exist gets the same answer as a wrong password.
        var unknown = await Send(HttpMethod.Post, "session", new { username = "nobody.here", password = AdminPassword });
        Assert.Equal((HttpStatusCode.Unauthorized, "auth.invalid_credentials"), (unknown.Status, (string?)unknown.Body!["code"]));
    }

    [Fact]
    public async Task CA_017_3_a_problem_carries_a_stable_code_and_the_correlation_id_and_never_internals()
    {
        await Start();
        using var request = new HttpRequestMessage(HttpMethod.Post, "session") { Content = new StringContent("{not json", System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Add(PublicApi.CorrelationHeader, "fake-correlation-0001");

        var response = await client!.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var problem = JsonNode.Parse(text)!.AsObject();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("fake-correlation-0001", response.Headers.GetValues(PublicApi.CorrelationHeader).Single());
        Assert.Equal("fake-correlation-0001", (string?)problem["correlationId"]);
        foreach (var field in new[] { "type", "title", "status", "code", "correlationId" })
        {
            Assert.True(problem.ContainsKey(field), field);
        }

        Assert.DoesNotContain(" at ", text, StringComparison.Ordinal);
        Assert.DoesNotContain(directory, text, StringComparison.Ordinal);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task ADR_013_rule_7_in_maintenance_mode_the_api_answers_503_except_the_liveness()
    {
        await Start();
        await Start(maintenance: true);

        var session = await Send(HttpMethod.Post, "session", new { username = "root.admin", password = AdminPassword });
        var live = await Send(HttpMethod.Get, "health/live");

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "core.maintenance"), (session.Status, (string?)session.Body!["code"]));
        Assert.True(session.Response.Headers.Contains("Retry-After"));
        Assert.Equal(HttpStatusCode.OK, live.Status);
        Assert.False(core!.Operating);
    }

    [Fact]
    public async Task RF_018_before_the_setup_there_is_no_public_api()
    {
        await Start(setUp: false);

        Assert.Null(core!.ApiAddress);
    }

    [Fact]
    public async Task RF_018_the_cli_logs_in_with_a_person_token_that_needs_no_csrf_and_is_revoked_at_once()
    {
        await Start();

        var (status, issued, _) = await Send(HttpMethod.Post, "tokens", new { username = "root.admin", password = AdminPassword, name = "fake-laptop" });
        Assert.Equal(HttpStatusCode.OK, status);
        var token = (string)issued!["token"]!;
        Assert.Matches("^arp_[0-9a-f]{16}_[A-Za-z0-9_-]{43}$", token);
        // Only the prefix and the hash of the secret are stored.
        using (var connection = PlatformDatabase.Open(Path.Combine(Data, "platform.db")))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT prefix, secret_hash FROM api_tokens;";
            using var row = command.ExecuteReader();
            Assert.True(row.Read());
            Assert.Equal(token.Split('_', 3)[1], row.GetString(0));
            Assert.DoesNotContain(token.Split('_', 3)[2], row.GetString(1), StringComparison.Ordinal);
        }

        using var bearer = Client();
        bearer.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var me = await bearer.GetFromJsonAsync<JsonObject>("session", TestContext.Current.CancellationToken);
        Assert.Equal("root.admin", (string?)me!["user"]!["username"]);
        var tokenId = Query("SELECT id FROM api_tokens;");

        // An unsafe method with a bearer token needs no CSRF header (Q-AP.12).
        var revoke = await bearer.DeleteAsync($"tokens/{tokenId}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        var after = await bearer.GetAsync("session", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.Equal((string?)issued["id"], tokenId);
        Assert.Contains(("auth.token.issue", "allowed"), Audit());
        Assert.Contains(("auth.token.revoke", "allowed"), Audit());
        bearer.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "arp_nope_nope");
        Assert.Equal(HttpStatusCode.Unauthorized, (await bearer.GetAsync("session", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task CA_016_4_the_core_serves_the_web_ui_with_a_fresh_nonce_and_the_reference_policy_and_only_its_own_files()
    {
        var web = Directory.CreateDirectory(Path.Combine(directory, "web", "assets")).Parent!.FullName;
        File.WriteAllText(Path.Combine(web, "index.html"), "<html><head><meta name=\"csp-nonce\" content=\"__CSP_NONCE__\"></head></html>");
        File.WriteAllText(Path.Combine(web, "assets", "app-abc123.js"), "console.log(1);");
        File.WriteAllText(Path.Combine(web, "assets", "notes.exe"), "MZ");
        File.WriteAllText(Path.Combine(directory, "secret.txt"), "fake secret outside the UI");
        await Start();
        var origin = new Uri(core!.ApiAddress!, "/");
        using var browser = Client();
        browser.BaseAddress = origin;
        var ct = TestContext.Current.CancellationToken;

        // Any page of the application, signed in or not, gets index.html with a nonce of its own (ADR-008).
        var first = await browser.GetAsync("runs/42", ct);
        var second = await browser.GetAsync(string.Empty, ct);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (first.StatusCode, second.StatusCode));
        var policy = first.Headers.GetValues("Content-Security-Policy").Single();
        var nonce = System.Text.RegularExpressions.Regex.Match(policy, "'nonce-([^']+)'").Groups[1].Value;
        Assert.True(nonce.Length >= 22, policy);
        Assert.Contains($"content=\"{nonce}\"", await first.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.DoesNotContain(nonce, second.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Contains("script-src 'self';", policy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe", policy, StringComparison.Ordinal);
        Assert.Equal("no-store", first.Headers.CacheControl!.ToString());

        // Hashed assets are cached; unknown kinds, missing files and paths out of the folder are not served.
        var asset = await browser.GetAsync("assets/app-abc123.js", ct);
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        Assert.Equal("text/javascript", asset.Content.Headers.ContentType!.MediaType);
        Assert.Contains("immutable", asset.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        foreach (var path in new[] { "assets/notes.exe", "assets/missing.js", "..%2fsecret.txt", "assets/..%2f..%2fsecret.txt", "assets%5c..%5c..%5csecret.txt" })
        {
            var refused = await browser.GetAsync(path, ct);
            Assert.True(refused.StatusCode == HttpStatusCode.NotFound || !(await refused.Content.ReadAsStringAsync(ct)).Contains("fake secret", StringComparison.Ordinal), path);
            Assert.DoesNotContain("fake secret", await refused.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        }

        // The API keeps its own answers: credentials first, then a problem for an unknown route.
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("api/v1/nothing-here", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await browser.PostAsync("not-a-page", null, ct)).StatusCode);
    }

    private string Query(string sql)
    {
        using var connection = PlatformDatabase.Open(Path.Combine(Data, "platform.db"));
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (string)command.ExecuteScalar()!;
    }

    private sealed class FixedCallers(AdminCaller caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }
}
