using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Orchestration.Attempts;
using AutomatRpa.Core.Orchestration.Queue;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Core.Scheduling.Dispatch;
using AutomatRpa.Flow.Expressions;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomatRpa.Integration.CoreProcess;

/// <summary>Entry point: <c>&lt;data folder&gt; &lt;port&gt;</c>. The data folder holds a migrated and seeded
/// <c>platform.db</c>, the run stores and <c>server.pfx</c>; port 0 takes a free one. Prints
/// <c>listening &lt;port&gt;</c> once the agent endpoint and the scheduling loop run, then runs until killed. It
/// keeps no state of its own: everything it needs after a restart is in the data folder (RF-009).</summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is not [var directory, var portText] || !int.TryParse(portText, CultureInfo.InvariantCulture, out var port))
        {
            await Console.Error.WriteLineAsync("usage: <data folder> <port>").ConfigureAwait(false);
            return 64;
        }

        var clock = TimeProvider.System;
        var database = Path.Combine(directory, "platform.db");
        var data = new RunDataRoot(directory);
        var transitions = new StateTransitions(clock, NullLogger<StateTransitions>.Instance);

        // One connection per component, as the host gives them.
        var sessions = PlatformDatabase.Open(database);
        var ledger = new AttemptLedger(sessions, transitions, new CatalogStepTypes(sessions), clock, NullLogger<AttemptLedger>.Instance, data);
        var hub = new AgentSessionHub(sessions, ledger, new AgentStateHistory(sessions, clock), new RunStoreLogs(sessions, data),
            new AgentSessionOptions { HeartbeatIntervalMs = 500, LeaseMs = 30000, LostAfterMs = 40000 }, clock);
        var channel = new AgentChannelService(hub, context =>
            context.GetHttpContext().Connection.ClientCertificate is { } certificate ? CertificateFingerprints.Of(certificate) : null);
        var queue = new RunQueueStore(PlatformDatabase.Open(database), transitions, clock, data);
        var engineConnection = PlatformDatabase.Open(database);
        var engine = new RunEngine(engineConnection, transitions, new CatalogStepTypes(engineConnection), new CelExpressionEvaluator(), data, clock,
            NullLogger<RunEngine>.Instance);
        var loop = new SchedulingLoop(new RunDispatcher(queue, new DispatchLimits(3)),
            new StepDispatcher(engine, hub, new CatalogStepTypes(engineConnection), channel.DispatchAsync), () => channel.CheckLostAsync(),
            error => Console.Error.WriteLine($"pass failed: {error}"));

        var certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(directory, "server.pfx"), null);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(channel);
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(https =>
            {
                https.ServerCertificate = certificate;
                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                https.ClientCertificateValidation = (_, _, _) => true;
            });
        }));
        var app = builder.Build();
        app.MapGrpcService<AgentChannelService>();
        await app.StartAsync().ConfigureAwait(false);
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"listening {address.Port}"));
        await loop.RunAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None).ConfigureAwait(false);
        return 0;
    }
}
