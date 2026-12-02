using System.Net;
using System.Security.Cryptography.X509Certificates;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Catalog;
using AutomatRpa.Core.Catalog.Libraries;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Host.Admin;
using AutomatRpa.Core.Host.Setup;
using AutomatRpa.Core.Orchestration.Attempts;
using AutomatRpa.Core.Orchestration.Queue;
using AutomatRpa.Core.Orchestration.Runs;
using AutomatRpa.Core.Orchestration.State;
using AutomatRpa.Core.Orchestration.StateMachines;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Core.Scheduling.Dispatch;
using AutomatRpa.Core.Scheduling.Notifications;
using AutomatRpa.Core.Vault;
using AutomatRpa.Flow.Expressions;
using AutomatRpa.Platform.Windows;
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

namespace AutomatRpa.Core.Host;

/// <summary>How the core runs.</summary>
/// <param name="DataDirectory">The data folder: <c>platform.db</c>, <c>vault.db</c>, the run stores and the TLS
/// certificate. Only the core's account reaches it (AP-04).</param>
/// <param name="ProductVersion">The core's version.</param>
public sealed record CoreOptions(string DataDirectory, string ProductVersion)
{
    /// <summary>The default port of the agent channel.</summary>
    public const int DefaultAgentPort = 7443;

    /// <summary>Maintenance mode (ADR-013, rule 7): only the local administration channel answers and nothing is
    /// dispatched.</summary>
    public bool Maintenance { get; init; }

    /// <summary>Where the agent channel listens (ADR-007: gRPC over HTTP/2 with mutual TLS).</summary>
    public IPEndPoint AgentEndpoint { get; init; } = new(IPAddress.Any, DefaultAgentPort);

    /// <summary>The default port of the public API and the interface (ADR-008: same origin).</summary>
    public const int DefaultApiPort = 8443;

    /// <summary>Where the public API listens, over TLS with the core's certificate (RNF-002).</summary>
    public IPEndPoint ApiEndpoint { get; init; } = new(IPAddress.Any, DefaultApiPort);

    /// <summary>The request limits of the public API (RF-017, DEC-112, DEC-146).</summary>
    public Api.ApiRateLimitOptions RateLimits { get; init; } = new();

    /// <summary>Most runs of the installation running at once (RF-008, DEC-63, DEC-70, provisional DEC-151); null
    /// takes the installer default, 1.25 per vCPU up to 20.</summary>
    public int? RunLimit { get; init; }

    /// <summary>The disk quota of one run's directory in bytes (RF-010, provisional DEC-147); 0 turns it off.</summary>
    public long RunDiskBytes { get; init; } = 10L << 30;

    /// <summary>The limits of the browser sessions and the login (RF-019).</summary>
    public Identity.AuthenticationPolicy SessionLimits { get; init; } = new();

    /// <summary>The directory people log in with; by default Active Directory over LDAPS as the local CLI set it
    /// (DEC-137). Tests give a fake one.</summary>
    public Identity.IDirectory? Directory { get; init; }

    /// <summary>On Linux, for development: the Unix socket of the local administration channel.</summary>
    public string? AdminSocket { get; init; }

    /// <summary>The initial catalog published into every environment (DEC-116), next to the core's executable by
    /// default; null publishes none.</summary>
    public string? CatalogRoot { get; init; } = Path.Combine(AppContext.BaseDirectory, "catalog");

    /// <summary>The folder of the built web UI, next to the core's executable by default (ADR-008).</summary>
    public string? WebRoot { get; init; } = Path.Combine(AppContext.BaseDirectory, "web");

    /// <summary>On Windows: overrides the pipe name of the local administration channel, which otherwise comes
    /// from the installation id (ADR-013, rule 1).</summary>
    public string? AdminPipe { get; init; }

    /// <summary>Overrides the caller source of the administration channel; tests only.</summary>
    public IAdminCallerSource? AdminCallers { get; init; }

    /// <summary>The core TLS identity provider (provisional DEC-102). Null selects the default DPAPI store
    /// on Windows or the development-only file store on Linux. The provider retains ownership of its storage;
    /// the core owns and disposes each certificate it loads.</summary>
    public ICoreCertificateStore? CertificateStore { get; init; }

    /// <summary>The interval of the scheduling loop.</summary>
    public TimeSpan SchedulingInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The agent protocol's timings (DEC-69 defaults).</summary>
    public AgentSessionOptions Sessions { get; init; } = new();

    /// <summary>How often the notification sender looks for mails to send (RF-015, DEC-43).</summary>
    public TimeSpan NotificationInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The SMTP client's options; tests pin their server's certificate with it. Null checks the server's
    /// certificate against the system's trust (RNF-002).</summary>
    public SmtpClientOptions? Smtp { get; init; }

    /// <summary>The retries of the notification sender.</summary>
    public NotificationSenderOptions? Notifications { get; init; }

    /// <summary>Where the core writes its log lines.</summary>
    public TextWriter Log { get; init; } = TextWriter.Null;
}

/// <summary>The core as one process (AP-02): it migrates and opens the platform database, serves the local
/// administration channel in every state (ADR-013, rule 1) and, once the installation is set up and outside
/// maintenance mode, serves the agent channel and runs the scheduling loop (ADR-007, RF-008, RF-009). It keeps no
/// state of its own: after a restart everything continues from the data folder.</summary>
public sealed class CoreRuntime : IAsyncDisposable
{
    private readonly CoreOptions options;
    private readonly TimeProvider clock;
    private readonly List<SqliteConnection> connections = [];
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly LocalAdminContext context;
    private readonly AuditTrail adminTrail;
    private readonly SqliteConnection adminConnection;
    private readonly HostProtectorKeys protectors;
    private readonly ICoreCertificateStore certificates;
    private WebApplication? admin;
    private WebApplication? agents;
    private WebApplication? api;
    private Task? loop;
    private Task? notifier;
    private VaultStore? vault;
    private SqliteConnection? flowConnection;
    private readonly List<X509Certificate2> serverCertificates = [];

    private CoreRuntime(CoreOptions options, TimeProvider clock)
    {
        this.options = options;
        this.clock = clock;
        Directory.CreateDirectory(options.DataDirectory);
        protectors = new HostProtectorKeys(options.DataDirectory);
        // A restore staged in maintenance mode replaces the data folder's files before anything opens them (CA-018.4).
        var restored = InstallationBackups.ApplyPending(options.DataDirectory, protectors, options.Log.WriteLine);
        new Migrator(clock).Migrate(DatabasePath, PlatformMigrations.All);
        adminConnection = Open();
        adminTrail = new AuditTrail(adminConnection, clock);
        if (restored is not null)
        {
            // The record of the restore goes into the restored trail, which the call's own record did not reach.
            using (var tx = PlatformDatabase.BeginShared(adminConnection))
            {
                adminTrail.Append(new AuditEntry("os_user", restored.ActorId, restored.ActorLabel, "admin.restore_backup", null, null, null, null, "cli", "allowed", null,
                    new System.Text.Json.Nodes.JsonObject { ["backup_id"] = restored.BackupId, ["stage"] = "applied" }.ToJsonString()));
                tx.Commit();
            }

            options.Log.WriteLine($"the backup {restored.BackupId} of the installation {restored.InstallationId} is restored into the data folder");
        }

        certificates = options.CertificateStore ?? new CoreCertificateStore(options.DataDirectory);
        var setupConnection = Open();
        Setup = new CoreSetup(options.DataDirectory, setupConnection, new AuditTrail(setupConnection, clock), certificates, protectors, clock);
        var catalogConnection = Open();
        Libraries = new LibraryCatalog(catalogConnection, options.DataDirectory, new AuditTrail(catalogConnection, clock), clock);
        context = new LocalAdminContext(options.ProductVersion, null, options.Maintenance)
        {
            Setup = Setup,
            Catalog = Libraries,
            Configured = _ => StartOperationAsync(),
            EnvironmentAdded = added =>
            {
                Identity.DefaultFolders.Ensure(setupConnection, [added.Id], clock);
                if (options.CatalogRoot is { } root && StepTypes is { } types)
                {
                    InitialCatalog.Publish(root, types, [added.Id], options.Log.WriteLine);
                }

                options.Log.WriteLine($"the installation is now in mixed mode with the {added.Name} environment (DEC-134)");
            },
            Log = options.Log.WriteLine,
            Backups = new InstallationBackups(options.DataDirectory, Setup, protectors, clock, options.ProductVersion),
        };
    }

    /// <summary>The platform database file.</summary>
    public string DatabasePath => Path.Combine(options.DataDirectory, "platform.db");

    /// <summary>The initial setup and the installation's state.</summary>
    public CoreSetup Setup { get; }

    /// <summary>Whether the agent channel and the scheduling loop run.</summary>
    public bool Operating => loop is not null;

    /// <summary>The address of the agent channel while the core operates; null otherwise.</summary>
    public Uri? AgentAddress { get; private set; }

    /// <summary>The agent channel while the core operates; null otherwise.</summary>
    public AgentChannelService? AgentChannel { get; private set; }

    /// <summary>The homologated library catalog of the installation (RF-024), changed only through the local
    /// administration channel.</summary>
    public LibraryCatalog Libraries { get; }

    /// <summary>The step type versions of the catalog while the core operates; null otherwise.</summary>
    public StepTypeStore? StepTypes { get; private set; }

    /// <summary>The run queue while the core operates; null otherwise.</summary>
    public AutomatRpa.Abstractions.Runs.IRunQueueStore? Queue { get; private set; }

    /// <summary>Publishes a flow version, validated against the step types of its environment (RF-001, ADR-005:
    /// the single validator).</summary>
    /// <exception cref="InvalidOperationException">The core is not operating.</exception>
    public AutomatRpa.Core.Orchestration.Flows.FlowPublication PublishFlow(AutomatRpa.Core.Orchestration.Flows.FlowPublishRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = flowConnection ?? throw new InvalidOperationException("the core is not operating");
        lock (PlatformDatabase.Gate(connection))
        {
            var catalog = new AutomatRpa.Flow.Catalog.InMemoryStepTypeCatalog(
                [.. new CatalogStepTypes(connection).Manifests(request.EnvironmentId).Select(AutomatRpa.Flow.Catalog.StepTypeManifest.Parse)]);
            return new AutomatRpa.Core.Orchestration.Flows.FlowPublisher(connection, catalog, clock).Publish(request);
        }
    }

    /// <summary>Starts the core.</summary>
    public static async Task<CoreRuntime> StartAsync(CoreOptions options, TimeProvider? clock = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var runtime = new CoreRuntime(options, clock ?? TimeProvider.System);
        try
        {
            await runtime.StartAdminAsync(cancellation).ConfigureAwait(false);
            if (runtime.Setup.Current() is null)
            {
                options.Log.WriteLine("the installation is not set up: only the local administration channel answers (run 'automatrpa setup')");
            }
            else if (options.Maintenance)
            {
                await runtime.StartApiAsync().ConfigureAwait(false);
                options.Log.WriteLine("maintenance mode: only the local administration channel answers, the API answers 503 and nothing is dispatched");
            }
            else if (!runtime.HasCertificate())
            {
                // A backup restored on another server has no TLS certificate: the certificate belongs to the server (DEC-94).
                // The core then waits for one on the local administration channel instead of stopping, so that
                // 'automatrpa tls set-certificate' can reach it (Windows validation, finding V-6).
                options.Log.WriteLine("the core has no TLS certificate: only the local administration channel answers (set one with 'automatrpa tls set-certificate', then restart the core with 'automatrpa maintenance off')");
            }
            else
            {
                await runtime.StartOperationAsync().ConfigureAwait(false);
            }

            return runtime;
        }
        catch
        {
            await runtime.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private bool HasCertificate()
    {
        using var certificate = certificates.Load();
        return certificate is not null;
    }

    private SqliteConnection Open()
    {
        var connection = PlatformDatabase.Open(DatabasePath);
        connections.Add(connection);
        return connection;
    }

    private async Task StartAdminAsync(CancellationToken cancellation)
    {
        if (OperatingSystem.IsWindows())
        {
            // Before the setup the installation has no id yet: the pipe then carries the fixed name "setup".
            var pipe = options.AdminPipe ?? AdminPipe.Name(Setup.Current()?.Id ?? "setup");
            admin = await AdminChannelHost.StartNamedPipeAsync(pipe, context, adminConnection, adminTrail, cancellation).ConfigureAwait(false);
            options.Log.WriteLine($"local administration channel on the pipe {pipe}");
        }
        else
        {
            var socket = options.AdminSocket ?? Path.Combine(options.DataDirectory, "admin", "admin.sock");
            admin = await AdminChannelHost.StartUnixSocketAsync(socket, context, adminConnection, adminTrail, options.AdminCallers, cancellation).ConfigureAwait(false);
            options.Log.WriteLine($"local administration channel on the socket {socket} (development only)");
        }
    }

    /// <summary>Starts the agent channel and the scheduling loop: at start when the installation is set up, or
    /// right after the initial setup. In maintenance mode it does nothing.</summary>
    private async Task StartOperationAsync()
    {
        await operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (options.Maintenance || loop is not null)
            {
                return;
            }

            // Everything is built into locals and published only at the end: a start that fails half way leaves
            // nothing open, and the next start (or the next start of the service) begins from scratch.
            var opened = new List<SqliteConnection>();
            SqliteConnection Local()
            {
                var connection = PlatformDatabase.Open(DatabasePath);
                opened.Add(connection);
                return connection;
            }

            X509Certificate2? certificate = null;
            VaultStore? openedVault = null;
            WebApplication? app = null;
            try
            {
                certificate = certificates.Load()
                    ?? throw new InvalidOperationException("the core has no TLS certificate: set one with 'automatrpa tls set-certificate'");
                openedVault = VaultStore.Open(Setup.VaultPath, protectors, clock);

                var data = new RunDataRoot(options.DataDirectory);
                // RF-015, DEC-43: a run that ends failed or expired queues its mails in the transaction of its final state.
                var transitions = new StateTransitions(clock, NullLogger<StateTransitions>.Instance)
                {
                    Notifications = new NotificationOutbox(new Identity.UserMailAddresses(), clock),
                };
                var sessions = Local();
                var trail = new AuditTrail(sessions, clock);
                var engineOptions = new RunEngineOptions();
                var ledger = new AttemptLedger(sessions, transitions, new CatalogStepTypes(sessions), clock, NullLogger<AttemptLedger>.Instance, data,
                    new StepRetries(engineOptions), new FlowState(clock));
                var hub = new AgentSessionHub(sessions, ledger, new AgentStateHistory(sessions, clock), new RunStoreLogs(sessions, data), options.Sessions, clock, trail,
                    new NetworkAllowlists(sessions, clock));
                var credentials = new AgentCredentials(sessions, trail, clock);
                var catalogConnection = Local();
                var stepTypes = new StepTypeStore(catalogConnection, options.DataDirectory, new AuditTrail(catalogConnection, clock), clock,
                    new LibraryCatalog(catalogConnection, options.DataDirectory, new AuditTrail(catalogConnection, clock), clock));
                var channel = new AgentChannelService(hub, call =>
                    call.GetHttpContext().Connection.ClientCertificate is { } client ? CertificateFingerprints.Of(client) : null, credentials, stepTypes,
                    new RunStoreFiles(sessions, data, new AttemptFileLimits
                    {
                        MaxFileBytes = (long)options.Sessions.Limits.MaxAttemptFileBytes,
                        MaxAttemptBytes = (long)options.Sessions.Limits.MaxAttemptFilesBytes,
                        MaxRunBytes = options.RunDiskBytes,
                    }));

                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(5));
                builder.Services.AddGrpc();
                builder.Services.AddSingleton(channel);
                var serverCertificate = certificate;
                builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(options.AgentEndpoint, listen =>
                {
                    listen.Protocols = HttpProtocols.Http2;
                    listen.UseHttps(https =>
                    {
                        https.ServerCertificate = serverCertificate;
                        https.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13;
                        // The agent's identity is the fingerprint of its key, checked against agent_credentials on
                        // every call (DEC-88, DEC-94): the chain of its self-signed certificate says nothing.
                        https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                        https.ClientCertificateValidation = (_, _, _) => true;
                    });
                }));
                app = builder.Build();
                app.MapGrpcService<AgentChannelService>();

                var queue = new RunQueueStore(Local(), transitions, clock, data);
                var flows = Local();
                var engineConnection = Local();
                var engine = new RunEngine(engineConnection, transitions, new CatalogStepTypes(engineConnection), new CelExpressionEvaluator(), data, clock,
                    NullLogger<RunEngine>.Instance, engineOptions, config: new ConfigValues(engineConnection, clock),
                    calendars: new Calendars(engineConnection, clock));
                var control = new RunControl(engineConnection, transitions, clock, data, engineOptions);
                var purge = new RunPurge(engineConnection, data, clock, new ConfigValues(engineConnection, clock), new AuditTrail(engineConnection, clock));
                var lastPurge = DateTimeOffset.MinValue;
                // RF-007: the scheduler shares its connection with a queue of its own, so that a fire and its run
                // commit together; it reads the calendars of RF-022 on the same connection.
                var scheduleConnection = Local();
                var scheduler = new Scheduling.Schedules.Scheduler(scheduleConnection, new RunQueueStore(scheduleConnection, transitions, clock, data),
                    new Api.ScheduledRunRequests(scheduleConnection), clock, calendars: new Calendars(scheduleConnection, clock), log: options.Log.WriteLine,
                    notifications: new NotificationOutbox(new Identity.UserMailAddresses(), clock));
                var secretsConnection = Local();
                var secrets = new SecretService(secretsConnection, openedVault, new AuditTrail(secretsConnection, clock), new EnvironmentKinds(secretsConnection), clock);
                var scheduling = new SchedulingLoop(
                    new RunDispatcher(queue, options.RunLimit is { } runLimit ? new DispatchLimits(runLimit) : DispatchLimits.InstallerDefault(Environment.ProcessorCount)),
                    new StepDispatcher(engine, hub, new CatalogStepTypes(engineConnection), channel.DispatchAsync, secrets: secrets, cancel: channel.CancelAsync,
                        waits: new StepRunWaits(engineConnection), config: new ConfigValues(engineConnection, clock), network: new NetworkAllowlists(engineConnection, clock)),
                    () => channel.CheckLostAsync(),
                    error => options.Log.WriteLine($"a scheduling pass failed: {error.GetType().Name}: {error.Message}"),
                    () =>
                    {
                        control.QueueRunRetries();
                        // RF-010, DEC-79: the retention purge runs at most once a minute.
                        var now = clock.GetUtcNow();
                        if (now - lastPurge >= TimeSpan.FromMinutes(1))
                        {
                            lastPurge = now;
                            purge.Pass();
                            AuditPurge(engineConnection, now);
                        }

                        // RF-007: the schedules whose next fire has come.
                        scheduler.Pass();
                    });

                var mailConnection = Local();
                var sender = new NotificationSender(mailConnection, new MailSettingsStore(mailConnection, () => Setup.Current()?.Id, clock),
                    new RunNotices(mailConnection),
                    new SecretService(mailConnection, openedVault, new AuditTrail(mailConnection, clock), new EnvironmentKinds(mailConnection), clock),
                    new SmtpMailClient(options.Smtp), clock, options.Notifications, options.Log.WriteLine);

                // The last step that can fail: binding the agent endpoint.
                await app.StartAsync().ConfigureAwait(false);
                var listening = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

                // Published only now.
                connections.AddRange(opened);
                vault = openedVault;
                context.Vault = openedVault;
                // The people's second factor is checked in the vault (DEC-144).
                if (authentication is not null)
                {
                    authentication.SecondFactors = openedVault is null ? null : new SecondFactorVault(openedVault);
                }
                agents = app;
                AgentChannel = channel;
                StepTypes = stepTypes;
                if (Setup.Current() is { } withEnvironments)
                {
                    var folders = Identity.DefaultFolders.Ensure(catalogConnection, [.. withEnvironments.Environments.Select(e => e.Id)], clock);
                    if (folders > 0)
                    {
                        options.Log.WriteLine($"created the folder '{Identity.DefaultFolders.Name}' in {folders} environment(s) without any (DEC-117)");
                    }
                }

                if (options.CatalogRoot is { } catalog && Setup.Current() is { } installed)
                {
                    var standard = InitialCatalog.Publish(catalog, stepTypes, [.. installed.Environments.Select(e => e.Id)], options.Log.WriteLine);
                    if (standard.Count > 0)
                    {
                        options.Log.WriteLine($"initial catalog: {string.Join(", ", standard)}");
                    }
                }

                Queue = queue;
                flowConnection = flows;
                AgentAddress = new Uri(listening.Replace("0.0.0.0", "localhost", StringComparison.Ordinal).Replace("[::]", "localhost", StringComparison.Ordinal));
                context.Agents = new AgentAdministration(credentials, channel.RevokeAsync, CertificateFingerprints.Of(certificate));
                serverCertificates.Add(certificate);
                loop = Task.Run(() => scheduling.RunAsync(options.SchedulingInterval, stopping.Token));
                notifier = Task.Run(() => sender.RunAsync(options.NotificationInterval, stopping.Token));
                options.Log.WriteLine($"agent channel on {AgentAddress}; the core is operating");
                await StartApiAsync().ConfigureAwait(false);
            }
            catch
            {
                if (app is not null)
                {
                    await app.DisposeAsync().ConfigureAwait(false);
                }

                openedVault?.Dispose();
                certificate?.Dispose();
                foreach (var connection in opened)
                {
                    connection.Dispose();
                }

                throw;
            }
        }
        finally
        {
            operationGate.Release();
        }
    }

    /// <summary>Each route of the public API while it runs, as <c>METHOD /path</c> without the <c>/api/v1</c> prefix;
    /// for the tests that walk the specification (CA-019.1).</summary>
    internal IReadOnlyList<string> ApiOperations() => api is null
        ? []
        : [.. ((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)api).DataSources.SelectMany(d => d.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()?.HttpMethods ?? []).Select(m => $"{m} {e.RoutePattern.RawText}"))
            .Select(o => o.Replace(" /api/v1/", " /", StringComparison.Ordinal))];

    /// <summary>The address of the public API while it runs; null otherwise.</summary>
    public Uri? ApiAddress { get; private set; }

    /// <summary>Starts the public API (RF-017) once the installation has its certificate: operating, or in
    /// maintenance mode, where every route but the liveness answers 503 (ADR-013, rule 7). A failure to bind
    /// is logged; the core keeps its other channels.</summary>
    private async Task StartApiAsync()
    {
        if (api is not null)
        {
            return;
        }

        var certificate = new CoreCertificateStore(options.DataDirectory).Load();
        if (certificate is null)
        {
            return;
        }

        try
        {
            var connection = Open();
            var authentication = this.authentication = new Identity.LocalAuthentication(connection, new AuditTrail(connection, clock), clock, options.SessionLimits)
            {
                SecondFactors = vault is null ? null : new SecondFactorVault(vault),
                Directory = options.Directory ?? new Setup.LdapsDirectory(() =>
                {
                    lock (PlatformDatabase.Gate(connection))
                    {
                        return Setup.Current() is { } installation ? new ConfigValues(connection, clock).Directory(installation.Id) : null;
                    }
                }),
            };
            var context = new Api.PublicApiContext(options.ProductVersion, authentication, new Identity.RoleGrants(connection), Setup.Current, options.Maintenance,
                options.WebRoot)
            {
                ServiceAccounts = new Identity.ServiceAccounts(connection, new AuditTrail(connection, clock), clock),
                OperationPermissions = Api.OperationPermissions.All,
                Audit = RefusalTrail(connection),
                LoginLimit = new Api.ApiRateLimit(options.RateLimits.LoginPerMinute, options.RateLimits.MaxTracked, clock),
                RequestLimit = new Api.ApiRateLimit(options.RateLimits.RequestsPerMinute, options.RateLimits.MaxTracked, clock),
                Clock = clock,
            };
            api = await Api.PublicApi.StartAsync(options.ApiEndpoint, certificate, context, ApiRoutes ?? ProductRoutes()).ConfigureAwait(false);
            serverCertificates.Add(certificate);
            var listening = api.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            ApiAddress = new Uri(listening.Replace("0.0.0.0", "localhost", StringComparison.Ordinal).Replace("[::]", "localhost", StringComparison.Ordinal));
            options.Log.WriteLine($"public API on {ApiAddress}");
        }
        catch (IOException bind)
        {
            certificate.Dispose();
            options.Log.WriteLine($"the public API could not start: {bind.Message}");
        }
    }

    /// <summary>The audit trail's retention purge (RF-020, DEC-135): only when a retention is set with the local
    /// CLI, at most once an hour, in one transaction with its own record.</summary>
    private void AuditPurge(SqliteConnection connection, DateTimeOffset now)
    {
        if (now - lastAuditPurge < TimeSpan.FromHours(1) || Setup.Current() is not { } installation)
        {
            return;
        }

        lastAuditPurge = now;
        lock (PlatformDatabase.Gate(connection))
        {
            if (new ConfigValues(connection, clock).AuditRetentionDays(installation.Id) is not { } days)
            {
                return;
            }

            using var tx = PlatformDatabase.BeginShared(connection);
            var removed = new AuditTrail(connection, clock).Purge(now.AddDays(-days).ToUnixTimeMilliseconds(), new AuditActor("system", null, "core", "system"));
            tx.Commit();
            if (removed > 0)
            {
                options.Log.WriteLine($"the audit retention of {days} days removed {removed} record(s)");
            }
        }
    }

    private DateTimeOffset lastAuditPurge = DateTimeOffset.MinValue;

    /// <summary>Appends a refusal of the public API to the audit trail on <paramref name="connection"/>, under its
    /// gate, in a transaction of its own (RF-020).</summary>
    private Action<AutomatRpa.Abstractions.Audit.AuditEntry> RefusalTrail(SqliteConnection connection)
    {
        var trail = new AuditTrail(connection, clock);
        return entry =>
        {
            lock (PlatformDatabase.Gate(connection))
            {
                using var transaction = PlatformDatabase.BeginShared(connection);
                trail.Append(entry);
                transaction.Commit();
            }
        };
    }

    /// <summary>Replaces the routes of the resources beyond the session; tests only. Null serves the product's
    /// routes (<see cref="ProductRoutes"/>).</summary>
    public Action<Microsoft.AspNetCore.Routing.RouteGroupBuilder>? ApiRoutes { get; set; }

    private Api.RunEventHub? events;

    // The local logins of the public API, also what the user routes reset a second factor with (DEC-144).
    private Identity.LocalAuthentication? authentication;

    /// <summary>The product's resource routes (RF-017): flows and flow versions, runs, step runs, attempts, logs,
    /// the event stream (ADR-009), local users and role grants (RF-019), the configuration values and retention settings of an environment (RF-010),
    /// persistent variables (RF-028), business calendars (RF-022), schedules (RF-007), the homologated catalog and the step types (RF-024, RF-004), the metrics and the detailed health (RF-015, RNF-006), the audit trail for the Auditor (RF-020), the secrets (RF-011) and the promotions (RF-027), each with its own connection; the hub of events lives as long as the core.</summary>
    private Action<Microsoft.AspNetCore.Routing.RouteGroupBuilder> ProductRoutes()
    {
        events ??= Api.RunEventHub.Start(DatabasePath, Setup.Current, clock);
        var runs = new Api.RunRouteServices(Open(), options.DataDirectory, events, clock);
        // Diagnostics fall back to pt-BR, the language v1 ships (RNF-017), when the caller names none the catalog has.
        var flows = new Api.FlowRouteServices(Open(), Setup.Current, clock, System.Globalization.CultureInfo.GetCultureInfo("pt-BR"));
        var users = new Api.UserRouteServices(Open(), Setup.Current, clock) { Authentication = authentication };
        var configs = new Api.ConfigRouteServices(Open(), Setup.Current, clock);
        var state = new Api.StateRouteServices(Open(), Setup.Current, clock);
        var calendars = new Api.CalendarRouteServices(Open(), Setup.Current, clock);
        var monitoringConnection = Open();
        var monitoring = new Api.MonitoringRouteServices(monitoringConnection, Setup.Current,
            new MailSettingsStore(monitoringConnection, () => Setup.Current()?.Id, clock), options.ProductVersion, clock);
        var scheduleConnection = Open();
        var schedules = new Api.ScheduleRouteServices(scheduleConnection, Setup.Current, clock) { Calendars = new Calendars(scheduleConnection, clock) };
        var catalog = new Api.CatalogRouteServices(Open(), Setup.Current, options.DataDirectory, clock);
        var auditing = new Api.AuditRouteServices(Open(), Setup.Current, clock);
        var serviceAccounts = new Api.ServiceAccountRouteServices(Open(), Setup.Current, clock);
        var secrets = new Api.SecretRouteServices(Open(), Setup.Current, () => vault, clock);
        var promotions = new Api.PromotionRouteServices(Open(), Setup.Current, options.DataDirectory, clock);
        var network = new Api.NetworkRouteServices(Open(), Setup.Current, clock);
        return group =>
        {
            Api.SecretRoutes.Map(group, secrets);
            Api.PromotionRoutes.Map(group, promotions);
            Api.PromotionPackageRoutes.Map(group, promotions);
            Api.NetworkRoutes.Map(group, network);
            Api.AuditRoutes.Map(group, auditing);
            Api.ServiceAccountRoutes.Map(group, serviceAccounts);
            Api.CatalogRoutes.Map(group, catalog);
            Api.RunRoutes.Map(group, runs);
            Api.FlowRoutes.Map(group, flows);
            Api.UserRoutes.Map(group, users);
            Api.ConfigRoutes.Map(group, configs);
            Api.StateRoutes.Map(group, state);
            Api.CalendarRoutes.Map(group, calendars);
            Api.MonitoringRoutes.Map(group, monitoring);
            Api.ScheduleRoutes.Map(group, schedules);
        };
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (notifier is not null)
        {
            try
            {
                await notifier.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (api is not null)
        {
            await api.DisposeAsync().ConfigureAwait(false);
        }

        if (events is not null)
        {
            await events.DisposeAsync().ConfigureAwait(false);
        }

        if (agents is not null)
        {
            await agents.DisposeAsync().ConfigureAwait(false);
        }

        if (admin is not null)
        {
            await admin.DisposeAsync().ConfigureAwait(false);
        }

        vault?.Dispose();
        foreach (var certificate in serverCertificates)
        {
            certificate.Dispose();
        }

        foreach (var connection in connections)
        {
            connection.Dispose();
        }

        stopping.Dispose();
        operationGate.Dispose();
    }
}
