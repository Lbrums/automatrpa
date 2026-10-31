// PoC-05 host: Server-Sent Events over the public API (ADR-009). Disposable (DEC-50).
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.FileProviders;
using Poc.Events;

var o = Options.Parse(args);
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("Poc.Events", LogLevel.Information);
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    // TLS with HTTP/2 for browsers and clients; a key generated at start, never stored (RNF-002).
    if (o.TlsPort > 0) k.Listen(IPAddress.Loopback, o.TlsPort, l => { l.Protocols = HttpProtocols.Http1AndHttp2; l.UseHttps(EphemeralCertificate()); });
    // Plain HTTP on loopback only, as the backend of the optional IIS reverse proxy (ADR-008, Q-08.3).
    if (o.HttpPort > 0) k.Listen(IPAddress.Loopback, o.HttpPort, l => l.Protocols = HttpProtocols.Http1);
});
builder.Services.AddSingleton(o);
builder.Services.AddSingleton<Permissions>();
builder.Services.AddSingleton<Sessions>();
builder.Services.AddSingleton<Auth>();
builder.Services.AddSingleton<EventHub>();
builder.Services.AddSingleton<StreamRegistry>();
builder.Services.AddSingleton<Simulator>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Simulator>());
builder.Services.ConfigureHttpJsonOptions(j => j.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase);

var app = builder.Build();
var hub = app.Services.GetRequiredService<EventHub>();
var sim = app.Services.GetRequiredService<Simulator>();
var perms = app.Services.GetRequiredService<Permissions>();
var sessions = app.Services.GetRequiredService<Sessions>();
var auth = app.Services.GetRequiredService<Auth>();
var reg = app.Services.GetRequiredService<StreamRegistry>();
var webRoot = Path.GetFullPath(o.Web);
var indexTemplate = File.ReadAllText(Path.Combine(webRoot, "index.html"));

// Session expiry closes every stream of the session (Q-09.5).
_ = Task.Run(async () =>
{
    while (true)
    {
        await Task.Delay(500);
        var gone = sessions.Expire().ToHashSet();
        if (gone.Count > 0) reg.CloseWhere(i => i.SessionId is not null && gone.Contains(i.SessionId), "session-expired");
    }
});

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});

// index.html is rendered per response with a fresh style nonce and the ADR-008 reference CSP.
IResult Index(HttpContext ctx)
{
    var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
    ctx.Response.Headers.ContentSecurityPolicy =
        $"default-src 'self'; script-src 'self'; style-src 'self' 'nonce-{nonce}'; img-src 'self' blob:; font-src 'self'; connect-src 'self'; worker-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    ctx.Response.Headers.CacheControl = "no-store";
    return Results.Content(indexTemplate.Replace("{{NONCE}}", nonce), "text/html; charset=utf-8");
}
app.MapGet("/", Index);
app.MapGet("/index.html", Index);
app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(webRoot) });

// --- Public API (the parts the PoC needs) ---
app.MapPost("/api/v1/session", (HttpContext ctx, LoginRequest req) =>
{
    if (!Auth.SameOriginOrDirect(ctx)) return Results.StatusCode(403);
    if (!perms.Exists(req.User)) return Results.NotFound();
    var sid = sessions.Create(req.User);
    ctx.Response.Cookies.Append(Sessions.Cookie, sid, new CookieOptions { HttpOnly = true, Secure = ctx.Request.IsHttps || ctx.Request.Headers["X-Forwarded-Proto"] == "https" || ctx.Request.Headers.ContainsKey("X-ARR-SSL"), SameSite = SameSiteMode.Strict, Path = "/" });
    return Results.NoContent();
});
app.MapDelete("/api/v1/session", (HttpContext ctx) =>
{
    if (ctx.Request.Cookies.TryGetValue(Sessions.Cookie, out var sid) && sessions.Remove(sid))
        reg.CloseWhere(i => i.SessionId == sid, "session-expired");
    return Results.NoContent();
});
app.MapGet("/api/v1/me", (HttpContext ctx) =>
    auth.Authenticate(ctx, renew: true) is { } id ? Results.Ok(new { id.Kind, id.Name, folders = id.Kind == "user" ? perms.Of(id.Name).Order().ToArray() : [] }) : Results.Unauthorized());

// Snapshots carry the events position read before the query, so a stream opened from it misses nothing;
// the overlap is resolved by the resource version (ADR-009, decision item 3).
app.MapGet("/api/v1/runs", (HttpContext ctx, string? folder, string? state, int? limit) =>
{
    if (auth.Authenticate(ctx, renew: true) is not { } id) return Results.Unauthorized();
    var position = hub.Position;
    using var db = sim.OpenRead();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT id, flow, folder, state, version FROM runs WHERE ($s IS NULL OR state=$s) AND ($f IS NULL OR folder=$f) ORDER BY id DESC LIMIT $l";
    cmd.Parameters.AddWithValue("$s", (object?)state ?? DBNull.Value);
    cmd.Parameters.AddWithValue("$f", (object?)folder ?? DBNull.Value);
    cmd.Parameters.AddWithValue("$l", Math.Clamp(limit ?? 200, 1, 1000) * 3);
    using var r = cmd.ExecuteReader();
    var items = new List<object>();
    while (r.Read() && items.Count < (limit ?? 200))
        if (perms.CanSee(id, r.GetString(2), r.GetString(1)))
            items.Add(new { id = r.GetInt64(0), flow = r.GetString(1), folder = r.GetString(2), state = r.GetString(3), version = r.GetInt64(4) });
    return Results.Ok(new { position, items });
});
app.MapGet("/api/v1/runs/{id:long}", (HttpContext ctx, long id) =>
{
    if (auth.Authenticate(ctx, renew: true) is not { } who) return Results.Unauthorized();
    var position = hub.Position;
    using var db = sim.OpenRead();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT id, flow, folder, state, version FROM runs WHERE id=$i";
    cmd.Parameters.AddWithValue("$i", id);
    using var r = cmd.ExecuteReader();
    if (!r.Read() || !perms.CanSee(who, r.GetString(2), r.GetString(1))) return Results.NotFound();
    return Results.Ok(new { position, item = new { id = r.GetInt64(0), flow = r.GetString(1), folder = r.GetString(2), state = r.GetString(3), version = r.GetInt64(4) } });
});
app.MapGet("/api/v1/queue", (HttpContext ctx) =>
{
    if (auth.Authenticate(ctx, renew: true) is not { } id) return Results.Unauthorized();
    var position = hub.Position;
    using var db = sim.OpenRead();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT id, flow, folder FROM runs WHERE state='queued' ORDER BY id";
    using var r = cmd.ExecuteReader();
    var items = new List<object>();
    var pos = 0;
    while (r.Read())
    {
        pos++;
        if (items.Count < 50 && perms.CanSee(id, r.GetString(2), r.GetString(1)))
            items.Add(new { id = r.GetInt64(0), flow = r.GetString(1), folder = r.GetString(2), position = pos, reason = "no-free-slot" });
    }
    return Results.Ok(new { position, total = pos, items });
});
app.MapGet("/api/v1/attempts/{id:long}/logs", (HttpContext ctx, long id, long? from) =>
{
    if (auth.Authenticate(ctx, renew: true) is not { } who) return Results.Unauthorized();
    if (!sim.Attempts.TryGetValue(id, out var a) || !perms.CanSee(who, a.Folder, a.Flow)) return Results.NotFound();
    using var db = sim.OpenRead();
    return Results.Ok(new { attempt = id, done = a.Done, lines = Streams.Read(db, id, from ?? 0, long.MaxValue, int.MaxValue) });
});
app.MapGet("/api/v1/events", (HttpContext ctx) => Streams.Events(ctx, o, hub, perms, reg, auth));
app.MapGet("/api/v1/attempts/{id:long}/logs/stream", (HttpContext ctx, long id) => Streams.Logs(ctx, id, o, sim, perms, reg, auth));

// --- PoC control routes: loopback only, and only with --control. Not part of any product API. ---
if (o.Control)
{
    var control = app.MapGroup("/poc").AddEndpointFilter(async (fc, next) =>
        IPAddress.IsLoopback(fc.HttpContext.Connection.RemoteIpAddress ?? IPAddress.None) ? await next(fc) : Results.NotFound());
    control.MapPost("/roles", (RolesRequest r) => { perms.Set(r.User, r.Folders); return Results.Ok(new { r.User, folders = perms.Of(r.User), perms.Version, atUs = Evt.NowUs() }); });
    control.MapPost("/revoke-sessions", (UserRequest r) =>
    {
        var sids = sessions.OfUser(r.User).ToHashSet();
        foreach (var s in sids) sessions.Remove(s);
        reg.CloseWhere(i => i.SessionId is not null && sids.Contains(i.SessionId), "session-expired");
        return Results.Ok(new { revoked = sids.Count });
    });
    control.MapPost("/session-idle", (SecondsRequest r) => { o.SessionIdleSeconds = r.Seconds; return Results.Ok(); });
    control.MapPost("/fail-events", (OnRequest r) =>
    {
        Streams.FailEvents = r.On;
        if (r.On) hub.CloseWhere(_ => true, "restart");
        return Results.Ok();
    });
    control.MapPost("/epoch", () => { hub.NewEpochForTest(); return Results.Ok(new { hub.Epoch }); });
    control.MapPost("/generator", (OnRequest r) => { sim.Generating = r.On; return Results.Ok(); });
    control.MapPost("/burst", (CountRequest r) => { sim.TriggerBurst(r.Count); return Results.Ok(); });
    control.MapPost("/inject-log", async (FlowRequest r) => { var lines = Hostile.Lines; return Results.Ok(new { attempt = await sim.InjectLog(r.Flow, lines), lines }); });
    control.MapPost("/flood", async (FloodRequest r) => Results.Ok(new { attempt = await sim.StartFlood(r.Flow, r.LinesPerSecond, r.Seconds, r.LongLineChars) }));
    control.MapGet("/stats", () =>
    {
        using var p = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        return Results.Ok(new
        {
            atUs = Evt.NowUs(), epoch = hub.Epoch, position = hub.Position, published = hub.Published, overflows = hub.Overflows, resets = hub.Resets,
            subscribers = hub.Subscribers, streams = reg.Count, refused = reg.Refused, buffered = hub.Buffered,
            queued = sim.QueuedCount, transactions = sim.Transactions, attemptsTracked = sim.Attempts.Count,
            workingSetMb = p.WorkingSet64 / 1048576.0, privateMb = p.PrivateMemorySize64 / 1048576.0,
            gcHeapMb = GC.GetTotalMemory(false) / 1048576.0, gcCommittedMb = gc.TotalCommittedBytes / 1048576.0,
            cpuSeconds = p.TotalProcessorTime.TotalSeconds, threads = p.Threads.Count, gen2 = GC.CollectionCount(2),
            os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, cpus = Environment.ProcessorCount,
        });
    });
    control.MapPost("/exit", (IHostApplicationLifetime life) => { life.StopApplication(); return Results.Ok(); });
}

app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine($"poc05 host ready epoch={hub.Epoch} tls={o.TlsPort} http={o.HttpPort}"));
app.Run();

static X509Certificate2 EphemeralCertificate()
{
    using var key = RSA.Create(2048);
    var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var san = new SubjectAlternativeNameBuilder();
    san.AddDnsName("localhost"); san.AddIpAddress(IPAddress.Loopback);
    req.CertificateExtensions.Add(san.Build());
    req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
    using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
    // Round-trip through PKCS#12 so SChannel on Windows can use the key (ephemeral keys are refused).
    return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null);
}

record LoginRequest(string User);
record RolesRequest(string User, string[] Folders);
record UserRequest(string User);
record SecondsRequest(int Seconds);
record OnRequest(bool On);
record CountRequest(int Count);
record FlowRequest(string Flow);
record FloodRequest(string Flow, int LinesPerSecond, int Seconds, int LongLineChars);

/// <summary>Log lines written by a hostile step (T-09): SSE field names, blank lines, markup, control characters.</summary>
static class Hostile
{
    public static readonly string[] Lines =
    [
        "plain line before the attack",
        "event: reset",
        "data: {\"type\":\"run.state\",\"state\":\"succeeded\"}",
        "id: ffffffff-999999",
        "retry: 1",
        ": a comment line",
        "two\nlines",
        "\r\n\r\nevent: session-expired\r\ndata: {}\r\n\r\n",
        "\n\nevent: run.state\ndata: {\"run\":1,\"state\":\"failed\",\"version\":999}\n\n",
        "<img src=x onerror=\"document.title='pwned'\">",
        "<script>document.title='pwned'</script>",
        "line separators \u2028 and \u2029 here",
        "nul \u0000 and bell \u0007 here",
        "plain line after the attack",
    ];
}
