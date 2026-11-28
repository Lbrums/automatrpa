extern alias AgentHost;
extern alias CliHost;
extern alias CoreHost;

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AgentHost::AutomatRpa.Agent.Admin;
using AgentHost::AutomatRpa.Agent.Connection;
using AgentHost::AutomatRpa.Agent.Credentials;
using AgentHost::AutomatRpa.Agent.Hosting;
using AgentHost::AutomatRpa.Agent.Network;
using AutomatRpa.Abstractions.Keys;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host;
using CoreHost::AutomatRpa.Core.Host.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The audit of the agent's local administration channel, end to end, with the real core and the real
/// agent connected (Delivery plan, M2; DEC-97; ADR-013, item 9; RF-020, CA-020.5): the core is set up by the CLI,
/// the agent enrolls with a code of the CLI and connects over mutual TLS, an administrator calls the agent's
/// channel with the CLI, and the record lands in the core's audit trail with the operating-system user. Each side
/// has its own tests; this one joins them over the Linux development transports.</summary>
public sealed class AgentAuditEndToEndTests : IAsyncDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("arp-audit-e2e-").FullName;
    private readonly MemoryKeys keys = new();
    private readonly CancellationTokenSource stop = new();
    private CoreRuntime? core;
    private WebApplication? agentAdmin;
    private Task<AgentStop>? agent;
    private AgentService? service;

    private string CoreSocket => Path.Combine(directory, "core-admin", "admin.sock");

    private string AgentSocket => Path.Combine(directory, "agent-admin", "admin.sock");

    private string AgentState => Path.Combine(directory, "agent");

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        if (agent is not null)
        {
            try
            {
                await agent;
            }
            catch (OperationCanceledException)
            {
            }
        }

        service?.Dispose();
        if (agentAdmin is not null)
        {
            await agentAdmin.DisposeAsync();
        }

        if (core is not null)
        {
            await core.DisposeAsync();
        }

        keys.Dispose();
        stop.Dispose();
        SqliteConnection.ClearAllPools();
        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    private static (int Code, string Out, string Err) Run(string? input, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var reader = new StringReader(input ?? string.Empty);
        return (Cli.Run(args, reader, output, error), output.ToString(), error.ToString());
    }

    private List<(string Kind, string Label, string? Sid, string Action, string Result, string Source, string? Environment, string Detail)> Audit(string action)
    {
        using var connection = PlatformDatabase.Open(Path.Combine(directory, "core", "platform.db"));
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT actor_kind, actor_label, actor_id, action, result, source, environment_id, detail FROM audit_events WHERE action = @action ORDER BY id;";
        command.Parameters.AddWithValue("@action", action);
        using var rows = command.ExecuteReader();
        var list = new List<(string, string, string?, string, string, string, string?, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetString(5),
                rows.IsDBNull(6) ? null : rows.GetString(6), rows.GetString(7)));
        }

        return list;
    }

    private static async Task<T> Eventually<T>(Func<T> read, Func<T, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var value = read();
            if (done(value) || DateTime.UtcNow > deadline)
            {
                return value;
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task CA_020_5_a_call_of_the_agents_channel_reaches_the_cores_audit_trail_with_the_operating_system_user()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix sockets are the Linux development transports; the pipes have their own tests on Windows Server");
        var cancellation = TestContext.Current.CancellationToken;

        // The core, set up by the local CLI.
        core = await CoreRuntime.StartAsync(new CoreOptions(Path.Combine(directory, "core"), "1.2.3-test")
        {
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = CoreSocket,
            AdminCallers = new CoreCallers(new AdminCaller("FAKE\\core-admin", "S-1-5-21-1-2-3-500", "interactive", 70, 1, true, true, false, false)),
            Sessions = new AutomatRpa.Core.Scheduling.Agents.AgentSessionOptions { HeartbeatIntervalMs = 200, LeaseMs = 5000, LostAfterMs = 8000 },
        }, cancellation: cancellation);
        var setup = Run("fake-Admin-pass-0001\nfake recovery passphrase 0001\n", "setup", "--name", "Fake Corp", "--mode", "development", "--admin", "root.admin",
            "--tls-self-signed", "localhost,127.0.0.1", "--recovery-key-out", Path.Combine(directory, "recovery.key"), "--admin-socket", CoreSocket);
        Assert.True(setup.Code == Cli.Ok, setup.Err);

        // The agent: enrolled with a one-time code of the CLI, connected with its own key over mutual TLS.
        var code = Run(null, "agent", "enrollment-code", "--environment", "development", "--admin-socket", CoreSocket);
        Assert.True(code.Code == Cli.Ok, code.Err);
        var credentials = new AgentCredentialManager(AgentState, keys, TimeProvider.System);
        var enrolled = await credentials.EnrollAsync(new Uri($"https://localhost:{core.AgentAddress!.Port}"), code.Out.Trim(), "agent-e2e", "9.8.7-test", cancellation);
        var audit = new CoreAgentAdminAudit(AgentState, TimeProvider.System);
        agentAdmin = await AgentAdminHost.StartUnixSocketAsync(AgentSocket, new AgentAdminOptions("9.8.7-test", new NoSlots()), audit,
            new AgentCallers(new AgentAdminCaller("FAKE\\agent-admin", "S-1-5-21-9-9-9-500", "interactive", 42, 2, true, HighIntegrity: true, System: false, Remote: false)), cancellation);
        // A blocked connection of an attempt this agent was never dispatched waits in its outbox (CA-029.1, DEC-143).
        var processes = new AttemptProcesses(TimeProvider.System);
        processes.Track(new AutomatRpa.Protocol.Agent.V1.AttemptRef { AttemptId = Guid.NewGuid().ToString(), DispatchSeq = 1 }, new OneProcess(4242));
        var log = new OneBlock();
        var blocked = new BlockedConnectionAudit(AgentState, log, processes, TimeProvider.System);
        await blocked.PollAsync();
        log.Ready = true;
        Assert.Equal(1, await blocked.PollAsync());
        service = new AgentService(credentials, new AuditingWork(new RefusingWork(), audit, blocked), new AgentServiceOptions("9.8.7-test", 1, []), TextWriter.Null, TimeProvider.System);
        agent = service.RunAsync(stop.Token);
        Assert.Contains(enrolled.AgentId, await Eventually(() => core.AgentChannel!.ConnectedAgents, connected => connected.Contains(enrolled.AgentId)));

        // An administrator of the agent's server calls its channel with the CLI.
        var status = Run(null, "slot", "status", "--agent-socket", AgentSocket);
        Assert.True(status.Code == Cli.Ok, status.Err);

        // The record is in the core's trail, written by the core (AP-04), with the caller the agent read from its
        // transport, the agent and its environment; and the agent's outbox is empty once the core acknowledged it.
        var records = await Eventually(() => Audit("agent_admin.get_agent_status"), found => found.Count > 0);
        var record = Assert.Single(records);
        Assert.Equal(("os_user", "FAKE\\agent-admin", "S-1-5-21-9-9-9-500", "allowed", "agent"), (record.Kind, record.Label, record.Sid, record.Result, record.Source));
        Assert.NotNull(record.Environment);
        Assert.Contains($"\"agent_id\":\"{enrolled.AgentId}\"", record.Detail, StringComparison.Ordinal);
        Assert.Contains("\"process_id\":42", record.Detail, StringComparison.Ordinal);
        Assert.Empty(await Eventually(audit.Pending, pending => pending.Count == 0));

        // The core acknowledged the block and recorded nothing: the attempt was never this agent's.
        Assert.Empty(await Eventually(blocked.Pending, pending => pending.Count == 0));
        Assert.Empty(Audit("network.connection_blocked"));

        // The enrollment itself is audited on the core's side with the core's administrator.
        Assert.Contains(Audit("agent.enrollment_create"), a => a.Label == "FAKE\\core-admin");
    }

    [Fact]
    public async Task CA_020_5_a_call_made_while_the_core_is_away_is_audited_when_the_agent_connects_again()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix sockets are the Linux development transports; the pipes have their own tests on Windows Server");
        var cancellation = TestContext.Current.CancellationToken;
        var options = new CoreOptions(Path.Combine(directory, "core"), "1.2.3-test")
        {
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = CoreSocket,
            AdminCallers = new CoreCallers(new AdminCaller("FAKE\\core-admin", "S-1-5-21-1-2-3-500", "interactive", 70, 1, true, true, false, false)),
            Sessions = new AutomatRpa.Core.Scheduling.Agents.AgentSessionOptions { HeartbeatIntervalMs = 200, LeaseMs = 5000, LostAfterMs = 8000 },
        };
        core = await CoreRuntime.StartAsync(options, cancellation: cancellation);
        Assert.Equal(Cli.Ok, Run("fake-Admin-pass-0001\nfake recovery passphrase 0001\n", "setup", "--name", "Fake Corp", "--mode", "production", "--admin", "root.admin",
            "--tls-self-signed", "localhost", "--recovery-key-out", Path.Combine(directory, "recovery.key"), "--admin-socket", CoreSocket).Code);
        var code = Run(null, "agent", "enrollment-code", "--environment", "production", "--admin-socket", CoreSocket);
        var port = core.AgentAddress!.Port;
        var credentials = new AgentCredentialManager(AgentState, keys, TimeProvider.System);
        var enrolled = await credentials.EnrollAsync(new Uri($"https://localhost:{port}"), code.Out.Trim(), "agent-e2e", "9.8.7-test", cancellation);

        // The core stops; the agent's channel still answers and keeps the record in its durable outbox.
        await core.DisposeAsync();
        core = null;
        var audit = new CoreAgentAdminAudit(AgentState, TimeProvider.System);
        agentAdmin = await AgentAdminHost.StartUnixSocketAsync(AgentSocket, new AgentAdminOptions("9.8.7-test", new NoSlots()), audit,
            new AgentCallers(new AgentAdminCaller("FAKE\\agent-admin", "S-1-5-21-9-9-9-500", "interactive", 42, 2, true, HighIntegrity: true, System: false, Remote: false)), cancellation);
        Assert.Equal(Cli.Ok, Run(null, "slot", "status", "--agent-socket", AgentSocket).Code);
        Assert.Single(audit.Pending());

        // The core comes back on the same address, from its data folder alone; the agent connects and delivers.
        core = await CoreRuntime.StartAsync(options with { AgentEndpoint = new IPEndPoint(IPAddress.Loopback, port) }, cancellation: cancellation);
        service = new AgentService(credentials, new AuditingWork(new RefusingWork(), audit), new AgentServiceOptions("9.8.7-test", 1, []), TextWriter.Null, TimeProvider.System);
        agent = service.RunAsync(stop.Token);

        var record = Assert.Single(await Eventually(() => Audit("agent_admin.get_agent_status"), found => found.Count > 0));
        Assert.Equal(("FAKE\\agent-admin", "allowed", "agent"), (record.Label, record.Result, record.Source));
        Assert.Contains($"\"agent_id\":\"{enrolled.AgentId}\"", record.Detail, StringComparison.Ordinal);
        Assert.Empty(await Eventually(audit.Pending, pending => pending.Count == 0));
    }

    private sealed class CoreCallers(AdminCaller caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }

    private sealed class AgentCallers(AgentAdminCaller caller) : IAgentAdminCallerSource
    {
        public AgentAdminCaller? Read(HttpContext context) => caller;
    }

    private sealed class OneBlock : AutomatRpa.Abstractions.Isolation.IBlockedConnectionSource
    {
        public bool Ready { get; set; }

        public long Latest() => 0;

        public IReadOnlyList<AutomatRpa.Abstractions.Isolation.BlockedConnection> After(long recordId, int max) =>
            Ready && recordId < 1 ? [new(1, DateTimeOffset.UtcNow, 4242, "python.exe", "192.0.2.1", 443, "tcp")] : [];
    }

    private sealed class OneProcess(int id) : AutomatRpa.Abstractions.Isolation.IHostedStep
    {
        public StreamWriter Input => throw new NotSupportedException();

        public StreamReader Output => throw new NotSupportedException();

        public StreamReader ErrorOutput => throw new NotSupportedException();

        public bool HasExited => false;

        public int ExitCode => 0;

        public string? LimitExceeded => null;

        public IReadOnlyCollection<int> ProcessIds => [id];

        public Task WaitForExitAsync(CancellationToken cancellation = default) => Task.Delay(Timeout.Infinite, cancellation);

        public void Kill()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class NoSlots : ISlotPasswords
    {
        public IReadOnlyCollection<string> Slots => [];

        public (bool HasPassword, bool RotationPending) State(string slot) => (false, false);

        public void Stage(string slot, ReadOnlySpan<char> password) => throw new InvalidOperationException("no slot");

        public bool Commit(string slot) => false;
    }

    /// <summary>An in-memory key store standing for the CNG machine keys, which exist only on Windows.</summary>
    private sealed class MemoryKeys : IMachineKeyStore, IDisposable
    {
        private readonly Dictionary<string, ECDsa> stored = new(StringComparer.Ordinal);

        public X509Certificate2 Create(string name, string subject)
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            lock (stored)
            {
                stored.Add(name, key);
            }

            var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256);
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(400));
            return Open(name, created.RawData)!;
        }

        public X509Certificate2? Open(string name, byte[] certificate)
        {
            lock (stored)
            {
                if (!stored.TryGetValue(name, out var key))
                {
                    return null;
                }

                using var publicOnly = X509CertificateLoader.LoadCertificate(certificate);
                using var withKey = publicOnly.CopyWithPrivateKey(key);
                return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
            }
        }

        public void Delete(string name)
        {
            lock (stored)
            {
                if (stored.Remove(name, out var key))
                {
                    key.Dispose();
                }
            }
        }

        public void Dispose()
        {
            lock (stored)
            {
                foreach (var key in stored.Values)
                {
                    key.Dispose();
                }

                stored.Clear();
            }
        }
    }
}
