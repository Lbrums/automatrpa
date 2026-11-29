using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Orchestration.Attempts;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using AutomatRpa.Core.Scheduling.Agents;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomatRpa.Integration.Tests;

/// <summary>Certificates made by the test itself (Delivery plan, M1: "certificados de teste gerados pelo próprio
/// teste"). Exported and reloaded so that SChannel on Windows gets a private key it can use.</summary>
internal static class TestCertificates
{
    public static X509Certificate2 Create(string name, bool server)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [server ? new Oid("1.3.6.1.5.5.7.3.1") : new Oid("1.3.6.1.5.5.7.3.2")], critical: false));
        if (server)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
        }

        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        // Exportable: the fault-injection tests write the server certificate to a file for the core process; on
        // Windows a key loaded without the flag cannot be exported again.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }
}

/// <summary>The core's agent endpoint on an ephemeral loopback port: Kestrel, HTTP/2 only, TLS with a client
/// certificate required, and the agent channel over a migrated platform database with two agents.</summary>
internal sealed class CoreServer : IAsyncDisposable
{
    private readonly string directory;
    private readonly WebApplication app;

    private CoreServer(string directory, WebApplication app, SqliteConnection connection, AgentChannelService channel, Uri address)
    {
        this.directory = directory;
        this.app = app;
        Connection = connection;
        Channel = channel;
        Address = address;
    }

    public static X509Certificate2 ServerCertificate { get; } = TestCertificates.Create("core.test", server: true);

    public static X509Certificate2 AgentA { get; } = TestCertificates.Create("agent-a.test", server: false);

    public static X509Certificate2 Stranger { get; } = TestCertificates.Create("stranger.test", server: false);

    public SqliteConnection Connection { get; }

    public AgentChannelService Channel { get; }

    public Uri Address { get; }

    /// <summary>Enrollment, renewal and revocation of agent credentials (DEC-94).</summary>
    public AgentCredentials Credentials { get; private init; } = null!;

    /// <summary>The hub behind the channel.</summary>
    public AgentSessionHub Hub { get; private init; } = null!;

    /// <summary>The platform database file, for components that need a connection of their own.</summary>
    public string DatabasePath => Path.Combine(directory, "platform.db");

    /// <summary>The data folder of the run stores.</summary>
    public RunDataRoot Data => new(directory);

    public static async Task<CoreServer> StartAsync(AgentSessionOptions? options = null, IAttemptLogStore? logs = null)
    {
        var directory = Directory.CreateTempSubdirectory("arp-core-").FullName;
        var path = Path.Combine(directory, "platform.db");
        new Migrator(TimeProvider.System).Migrate(path, PlatformMigrations.All);
        var connection = PlatformDatabase.Open(path);
        using (var seed = connection.CreateCommand())
        {
            seed.CommandText = $"""
                INSERT INTO environments (id, kind, name) VALUES ('env-dev', 'development', 'dev');
                INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder', 'env-dev', 'f', 0);
                INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES ('flow', 'env-dev', 'folder', 'sample', 't', 0);
                INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at)
                  VALUES ('flow-v1', 'flow', 1, 'fake', 'sha256:00', 'automatrpa/flow/v1', 'cli', 't', 0);
                INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, queue_seq, trigger_kind, triggered_by, parameters_hash, requested_at, store_path)
                  VALUES ('run', 'env-dev', 'flow', 'flow-v1', 'queued', 1, 'manual', 't', 'sha256:00', 0, 'runs/run');
                INSERT INTO step_types (id, environment_id, name, origin, created_at) VALUES ('st', 'env-dev', 'test.step', 'standard', 0);
                INSERT INTO step_type_versions (id, step_type_id, version, manifest, manifest_hash, content_hash, contract_version, idempotent, created_by, created_at)
                  VALUES ('stv', 'st', '1.0.0', '{NoOutputs}', 'h', 'h', '1', 0, 't', 0);
                UPDATE sequences SET value = 1 WHERE name = 'run_queue';
                INSERT INTO step_runs (id, run_id, node_id, kind, state, step_type_version_id) VALUES ('step-1', 'run', 'step-1', 'step', 'pending', 'stv');
                INSERT INTO agents (id, environment_id, name, created_at) VALUES ('agent-a', 'env-dev', 'a', 0);
                INSERT INTO agent_credentials (id, agent_id, fingerprint, issued_by_os_user, issued_at, expires_at)
                  VALUES ('cred-a', 'agent-a', '{CertificateFingerprints.Of(AgentA)}', 'admin', 0, 9999999999999);
                """;
            seed.ExecuteNonQuery();
        }

        var clock = TimeProvider.System;
        var data = new RunDataRoot(directory);
        RunStore.Create(data.RunDirectory("runs/run"), "run", "sample", 1, clock.GetUtcNow(), []).Dispose();
        var ledger = new AttemptLedger(connection, new StateTransitions(clock, NullLogger<StateTransitions>.Instance), new CatalogStepTypes(connection), clock, NullLogger<AttemptLedger>.Instance, data);
        var hub = new AgentSessionHub(connection, ledger, new AgentStateHistory(connection, clock), logs ?? new DiscardingLogs(), options ?? new AgentSessionOptions(), clock);
        var credentials = new AgentCredentials(connection, new AutomatRpa.Core.Audit.AuditTrail(connection, clock), clock);
        var channel = new AgentChannelService(hub, context =>
            context.GetHttpContext().Connection.ClientCertificate is { } certificate ? CertificateFingerprints.Of(certificate) : null, credentials,
            files: new RunStoreFiles(connection, data));

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        // A failed test must not wait 30 s for open agent streams to close.
        builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(channel);
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(https =>
            {
                https.ServerCertificate = ServerCertificate;
                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                // The identity is the key fingerprint, checked against agent_credentials by the hub. Agent
                // certificates are self-signed (DEC-94): no chain to validate.
                https.ClientCertificateValidation = (_, _, _) => true;
            });
        }));
        var app = builder.Build();
        app.MapGrpcService<AgentChannelService>();
        await app.StartAsync().ConfigureAwait(false);
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        return new CoreServer(directory, app, connection, channel, address) { Hub = hub, Credentials = credentials };
    }

    public AgentConnection Agent(X509Certificate2 certificate, IAgentWork work, string version = "1.0.0") =>
        new(new AgentConnectionOptions(Address, certificate, CertificateFingerprints.Of(ServerCertificate), version, 2, ["python-3.12"])
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(200),
        }, work, TimeProvider.System);

    /// <summary>Reads through a connection of its own: the hub's connection is used by the server's threads.</summary>
    public object? Scalar(string sql)
    {
        using var reader = PlatformDatabase.Open(Path.Combine(directory, "platform.db"));
        using var command = reader.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync().ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);
        Connection.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort on Windows if an antivirus still holds the file.
        }
    }

    /// <summary>The manifest of the one step type version: no outputs.</summary>
    private const string NoOutputs = """{"manifest_version":1,"name":"test.step","version":"1.0.0","contract_version":1,"runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"}}""";

    private sealed class DiscardingLogs : IAttemptLogStore
    {
        public ulong Append(AttemptKey attempt, IReadOnlyList<AttemptLogLine> lines) => lines.Count == 0 ? 0 : lines.Max(l => l.Seq);
    }
}
