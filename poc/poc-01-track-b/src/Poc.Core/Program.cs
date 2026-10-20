using System.Net;
using System.Security.Authentication;
using Automatos.Poc.Common;
using Automatos.Poc.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

Log.Component = "core";
var options = CoreOptions.FromArgs(new Args(args));
var db = DatabaseFactory.Create(options.DbKind, options.DbTarget);

// The database may still be starting (e.g. after a server reboot).
for (var attempt = 1; ; attempt++)
{
    try { db.EnsureSchema(); break; }
    catch (Exception ex) when (attempt < 600)
    {
        Log.Warn("schema_wait", new { attempt, error = ex.Message });
        db.Reset();
        Thread.Sleep(500);
    }
}

var ca = TestCertificates.Load(options.CertDir, TestCertificates.CaFile);
var serverCert = TestCertificates.Load(options.CertDir, TestCertificates.ServerFile);
var engine = new Engine(options, db);

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.Services.AddGrpc();
builder.Services.AddSingleton(engine);
builder.WebHost.ConfigureKestrel(k =>
{
    var parts = options.Listen.Split(':');
    k.Listen(IPAddress.Parse(parts[0]), int.Parse(parts[1]), lo =>
    {
        // ADR-007 (proposed) Part 1: HTTP/2 + mutual TLS, TLS 1.2+ (RNF-002).
        lo.Protocols = HttpProtocols.Http2;
        lo.UseHttps(new HttpsConnectionAdapterOptions
        {
            ServerCertificate = serverCert,
            ClientCertificateMode = ClientCertificateMode.RequireCertificate,
            ClientCertificateValidation = (cert, _, _) => TestCertificates.ValidatesAgainst(cert, ca),
            SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        });
    });
    k.Limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(2);
    k.Limits.Http2.KeepAlivePingTimeout = TimeSpan.FromSeconds(4);
});

var app = builder.Build();
app.MapGrpcService<AgentChannelService>();
app.MapGrpcService<PocAdminService>();
app.Lifetime.ApplicationStopping.Register(engine.Stop);

engine.Start();
Log.Info("core_starting", new { db = db.Kind, listen = options.Listen, pid = Environment.ProcessId, options.LostMs, options.LeaseMs, options.HeartbeatMs });
app.Run();
