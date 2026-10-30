using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.FileProviders;
using Poc.Flow;

// PoC-03 host: serves the static web UI and a tiny slice of the public API on the same origin (ADR-008, Q-08.3).
// Everything here is disposable (DEC-50): fake session, fake runs, sample catalog from PoC-02.
//   Poc.WebHost --root <poc-03 dir> [--urls http://127.0.0.1:5080] [--style-nonce]
var builder = WebApplication.CreateSlimBuilder(args);
// Request logging at Information level would distort the latency measurements.
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddOpenApi("v0");
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    // The web defaults accept numbers as strings, which makes OpenAPI type every int as "integer | string".
    o.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict;
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver());
});
// RF-017: per-identity rate limit, with room for validation while typing (one call per pause, debounced in the UI).
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("per-identity", ctx => RateLimitPartition.GetTokenBucketLimiter(
        ctx.Request.Cookies[Session.CookieName] ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anon",
        _ => new TokenBucketRateLimiterOptions { TokenLimit = 40, TokensPerPeriod = 20, ReplenishmentPeriod = TimeSpan.FromSeconds(1), QueueLimit = 0 }));
});

var app = builder.Build();
var root = Path.GetFullPath(app.Configuration["root"] ?? Path.Combine(AppContext.BaseDirectory, "../../../../.."));
var poc2 = Path.GetFullPath(Path.Combine(root, "../poc-02-flow-format"));
var webRoot = Path.Combine(root, "web/dist");
// CodeMirror (style-mod) and React Aria inject <style> elements; both read the nonce from <meta name="csp-nonce">.
var useStyleNonce = app.Configuration.GetValue("style-nonce", true);

var local = Catalog.LoadDirectory(Path.Combine(poc2, "catalog"));
var publish = Catalog.LoadDirectory(Path.Combine(poc2, "catalog"));
publish.Environment = EnvironmentInfo.Load(Path.Combine(poc2, "catalog/environment.json"));
var stepTypesJson = StepTypesJson(Path.Combine(poc2, "catalog/step-types"));

// Security headers on every response (RF-016, CA-016.4, T-09). The UI needs no inline script or style.
app.Use(async (ctx, next) =>
{
    var nonce = useStyleNonce ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)) : null;
    ctx.Items["style-nonce"] = nonce;
    var h = ctx.Response.Headers;
    h.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; " +
        (nonce is null ? "style-src 'self'; " : $"style-src 'self' 'nonce-{nonce}'; ") +
        "img-src 'self' blob:; font-src 'self'; connect-src 'self'; worker-src 'self'; object-src 'none'; " +
        "frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    h.XContentTypeOptions = "nosniff";
    h["Referrer-Policy"] = "no-referrer";
    h["Cross-Origin-Opener-Policy"] = "same-origin";
    h["Cross-Origin-Resource-Policy"] = "same-origin";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    await next();
});
app.UseRateLimiter();

// Static UI: hashed assets are immutable; index.html is never cached and gets the nonce when enabled.
var files = new PhysicalFileProvider(webRoot);
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = files,
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl =
        c.File.Name == "index.html" ? "no-cache" : "public, max-age=31536000, immutable",
});
app.MapOpenApi("/openapi/{documentName}.json");

var api = app.MapGroup("/api/v0").RequireRateLimiting("per-identity");
api.AddEndpointFilter(async (ctx, next) =>
{
    var http = ctx.HttpContext;
    if (http.Request.Path.StartsWithSegments("/api/v0/session")) return await next(ctx);
    if (!Session.IsValid(http)) return TypedResults.Problem(statusCode: 401, title: "authentication required");
    // CSRF: the session cookie is SameSite=Strict and every state-changing call must carry a header
    // that a cross-site form cannot set (RF-016).
    if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers["X-AutomatRPA-CSRF"] != "1")
        return TypedResults.Problem(statusCode: 403, title: "missing anti-forgery header");
    return await next(ctx);
});

api.MapPost("/session", (HttpContext http) =>
{
    Session.Start(http);
    return TypedResults.NoContent();
}).WithName("startSession");

api.MapGet("/schemas/flow/v1", () => TypedResults.Text(FlowLoader.SchemaText(), "application/schema+json"))
    .WithName("getFlowSchema");

api.MapGet("/step-types", () => TypedResults.Text(stepTypesJson, "application/json"))
    .WithName("listStepTypes");

// The single validator (ADR-005, DEC-73): the IDE shows exactly what publication would report (CA-025.2).
api.MapPost("/flows/validate", (ValidateRequest req) =>
{
    if (req.Content.Length > 256 * 1024) return Results.Problem(statusCode: 413, title: "flow too large");
    var diags = FlowValidation.Validate(Encoding.UTF8.GetBytes(req.Content), req.File, req.Mode == "publish" ? publish : local);
    return Results.Json(diags.Select(d => new DiagnosticDto(d.Code, d.Message, d.File, d.Line, d.Column, d.Path)).ToList());
}).WithName("validateFlow").Produces<List<DiagnosticDto>>();

api.MapGet("/samples", () => Directory.GetFiles(Path.Combine(poc2, "samples/valid"), "*.yaml")
        .Concat(Directory.GetFiles(Path.Combine(poc2, "samples/invalid"), "*.yaml"))
        .Select(f => new SampleDto(Path.GetFileName(Path.GetDirectoryName(f))!, Path.GetFileName(f))).OrderBy(s => s.Group).ThenBy(s => s.File).ToList())
    .WithName("listSamples");

api.MapGet("/samples/{group}/{file}", Results<ContentHttpResult, NotFound> (string group, string file) =>
{
    if (group is not ("valid" or "invalid") || file.Contains('/') || file.Contains('\\') || !file.EndsWith(".flow.yaml")) return TypedResults.NotFound();
    var path = Path.Combine(poc2, "samples", group, file);
    return File.Exists(path) ? TypedResults.Text(File.ReadAllText(path), "text/plain; charset=utf-8") : TypedResults.NotFound();
}).WithName("getSample");

// Two saved versions of a flow, for the comparison view (RF-025, DEC-28).
api.MapGet("/flows/{id}/versions", (string id) =>
{
    var v2 = File.ReadAllText(Path.Combine(poc2, "samples/valid/calendar_and_time.flow.yaml"));
    var v1 = v2.Replace("< 18", "< 17").Replace("helpdesk.create_ticket@1.3.0", "helpdesk.create_ticket@1.2.0")
        .Replace("              amount: ${{ params.price * decimal(params.quantity) }}\n", "");
    return TypedResults.Ok(new[] { new VersionDto(1, "2026-10-28T13:00:00Z", v1), new VersionDto(2, "2026-10-30T09:30:00Z", v2) });
}).WithName("listFlowVersions");

api.MapGet("/runs", () => TypedResults.Ok(FakeRuns.All)).WithName("listRuns");

// Run logs come from untrusted step code (T-09): the UI must render them as text.
api.MapGet("/runs/{id}/logs", (string id, int? count) =>
    TypedResults.Ok(FakeRuns.Logs(id, Math.Clamp(count ?? 200, 1, 50_000)))).WithName("getRunLogs");

// Screenshots are served only if the bytes really are a PNG, with nosniff (CA-013.3, CA-025.5, T-09).
api.MapGet("/runs/{id}/screenshot", Results<FileContentHttpResult, ProblemHttpResult> (string id) =>
{
    var bytes = File.ReadAllBytes(Path.Combine(root, "fixtures", id == "run-0003" ? "not-an-image.png" : "screenshot.png"));
    ReadOnlySpan<byte> png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    if (!bytes.AsSpan().StartsWith(png)) return TypedResults.Problem(statusCode: 422, title: "artifact is not a PNG image");
    return TypedResults.File(bytes, "image/png");
}).WithName("getRunScreenshot");

// SPA fallback: client-side routes get index.html (with the style nonce injected when enabled).
var indexPath = Path.Combine(webRoot, "index.html");
app.MapFallback(async (HttpContext ctx) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api")) { ctx.Response.StatusCode = 404; return; }
    var html = await File.ReadAllTextAsync(indexPath);
    if (ctx.Items["style-nonce"] is string n) html = html.Replace("<head>", $"<head><meta name=\"csp-nonce\" content=\"{n}\">");
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.ContentType = "text/html; charset=utf-8";
    await ctx.Response.WriteAsync(html);
});

app.Run();

static string StepTypesJson(string dir)
{
    var arr = new JsonArray();
    foreach (var f in Directory.GetFiles(dir, "*.json").Order()) arr.Add(JsonNode.Parse(File.ReadAllText(f)));
    return arr.ToJsonString();
}

record ValidateRequest(string Content, string File, string Mode = "local");
record DiagnosticDto(string Code, string Message, string File, int Line, int Column, string Path);
record SampleDto(string Group, string File);
record VersionDto(int Version, string SavedAt, string Content);
record RunDto(string Id, string Flow, string State, string Trigger, string StartedAt, string? Message);
record LogLineDto(int Seq, string At, string Stream, string Text);

static class Session
{
    public const string CookieName = "__Host-automatrpa-session";
    static readonly HashSet<string> Live = [];

    public static void Start(HttpContext http)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (Live) Live.Add(id);
        // Not readable by script, HTTPS only (localhost counts as secure in browsers), same-site only (RF-016).
        http.Response.Cookies.Append(CookieName, id, new CookieOptions
        { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/" });
    }

    public static bool IsValid(HttpContext http)
    {
        var id = http.Request.Cookies[CookieName];
        if (id is null) return false;
        lock (Live) return Live.Contains(id);
    }
}

static class FakeRuns
{
    static readonly string[] Flows = ["calendar_and_time", "invoice_import", "notify_owner", "parallel_fanout", "report_daily"];
    static readonly string[] States = ["queued", "running", "succeeded", "failed", "cancelled", "expired"];
    static readonly string[] Triggers = ["schedule", "manual", "api"];

    public static readonly RunDto[] All = Enumerable.Range(1, 40).Select(i => new RunDto(
        $"run-{i:0000}", Flows[i % Flows.Length], States[i % States.Length], Triggers[i % Triggers.Length],
        new DateTime(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc).AddMinutes(-7 * i).ToString("O"),
        // Messages come from step code: some try to inject markup (T-09).
        i % States.Length == 3 ? (i / States.Length % 2 == 0 ? "<img src=x onerror=alert(1)>timeout" : "Falha: \"<script>alert('x')</script>\"") : null)).ToArray();

    public static LogLineDto[] Logs(string run, int count) => Enumerable.Range(1, count).Select(i => new LogLineDto(
        i, new DateTime(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc).AddMilliseconds(37 * i).ToString("O"),
        i % 9 == 0 ? "stderr" : "stdout",
        i % 50 == 0 ? $"<b onmouseover=alert({i})>bold?</b> {run}" : $"[{run}] step progress {i} of {count} ✓ ação concluída")).ToArray();
}
