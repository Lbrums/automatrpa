using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Keys;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Agent.Credentials;
using AutomatRpa.Agent.Hosting;

namespace AutomatRpa.Integration.Tests;

/// <summary>The agent's side of DEC-94 over the real transport: enrollment with the token the core's CLI prints,
/// a session with the enrolled key, renewal with a new key, the switch to it on a new connection and the deletion
/// of the old key once the core accepted the new one (RF-012, T-01). The machine key store is an in-memory fake;
/// the CNG store has its own tests on Windows.</summary>
public sealed class AgentCredentialManagerTests : IDisposable
{
    private static readonly AuditActor Admin = new("os_user", null, "FAKE\\admin", "cli");

    // A pipe of its own: an installed agent service on this server (the demonstration on CI) serves the default one.
    private static readonly string TestPipe = "automatrpa-agent-admin-test-" + Guid.NewGuid().ToString("N");

    private readonly string state = Directory.CreateTempSubdirectory("arp-agent-cred-").FullName;
    private readonly MemoryKeys keys = new();

    public void Dispose()
    {
        keys.Dispose();
        Directory.Delete(state, recursive: true);
    }

    private static string Token(CoreServer core) =>
        EnrollmentTokens.Format(core.Credentials.CreateEnrollment("env-dev", Admin).Code, CertificateFingerprints.Of(CoreServer.ServerCertificate));

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"timed out waiting until {what}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task DEC_94_the_agent_enrolls_connects_renews_and_switches_to_the_new_key()
    {
        await using var core = await CoreServer.StartAsync();
        var manager = new AgentCredentialManager(state, keys, TimeProvider.System);

        var enrolled = await manager.EnrollAsync(core.Address, Token(core), "agent-new", "1.0.0", TestContext.Current.CancellationToken);

        Assert.Equal("development", enrolled.Environment);
        Assert.Equal(CertificateFingerprints.Of(CoreServer.ServerCertificate), enrolled.CoreKeyFingerprint);
        Assert.Equal([enrolled.Current.KeyName], keys.Names);
        Assert.False(manager.RenewalDue());
        var agent = new AgentConnection(new AgentConnectionOptions(core.Address, manager.ConnectionCertificate(), enrolled.CoreKeyFingerprint, "1.0.0", 1, [])
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
            ClientCertificateSource = manager.ConnectionCertificate,
            Welcomed = _ => manager.Promote(),
        }, new RefusingWork(), TimeProvider.System);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var running = agent.RunAsync(stop.Token);
        await Until(() => agent.Session is not null, "the enrolled agent has a session");
        Assert.Equal(enrolled.AgentId, agent.Session!.AgentId);

        var renewed = await manager.RenewAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(renewed.Next);
        Assert.Equal(2, keys.Names.Count);
        var old = CertificateFingerprints.Of(X509CertificateLoader.LoadCertificate(renewed.Current.CertificateBytes));
        agent.RestartSession();

        await Until(() => manager.State!.Next is null, "the agent switches to the renewed key");
        Assert.Equal(renewed.Next.KeyName, manager.State!.Current.KeyName);
        Assert.Equal([renewed.Next.KeyName], keys.Names);
        await Until(() => agent.Session is not null, "the agent has a session with the renewed key");
        Assert.NotNull(core.Scalar($"SELECT revoked_at FROM agent_credentials WHERE fingerprint = '{old}'"));
        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public async Task DEC_94_an_enrollment_refused_or_with_a_core_of_another_key_leaves_no_key_and_no_state()
    {
        await using var core = await CoreServer.StartAsync();
        var manager = new AgentCredentialManager(state, keys, TimeProvider.System);

        await Assert.ThrowsAsync<CredentialException>(() => manager.EnrollAsync(core.Address, "not a token", "a", "1.0.0", TestContext.Current.CancellationToken));
        var stranger = EnrollmentTokens.Format(core.Credentials.CreateEnrollment("env-dev", Admin).Code, "sha256:" + new string('0', 64));
        var wrongCore = await Assert.ThrowsAsync<CredentialException>(() => manager.EnrollAsync(core.Address, stranger, "a", "1.0.0", TestContext.Current.CancellationToken));
        Assert.Contains("could not be reached", wrongCore.Message, StringComparison.Ordinal);
        var unknown = EnrollmentTokens.Format("AAAA-BBBB-CCCC-DDDD-EEEE-FFFF-GGGG-HHHH", CertificateFingerprints.Of(CoreServer.ServerCertificate));
        var refused = await Assert.ThrowsAsync<CredentialException>(() => manager.EnrollAsync(core.Address, unknown, "a", "1.0.0", TestContext.Current.CancellationToken));
        Assert.Contains("refused", refused.Message, StringComparison.Ordinal);

        Assert.Empty(keys.Names);
        Assert.Null(manager.State);
        Assert.Throws<CredentialException>(manager.ConnectionCertificate);
        await Assert.ThrowsAsync<CredentialException>(() => manager.RenewAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DEC_94_renewal_is_due_with_a_third_of_the_validity_left_and_only_once()
    {
        await using var core = await CoreServer.StartAsync();
        var clock = new MovableClock(DateTimeOffset.UtcNow);
        var manager = new AgentCredentialManager(state, keys, clock);
        await manager.EnrollAsync(core.Address, Token(core), "agent-due", "1.0.0", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<CredentialException>(() => manager.EnrollAsync(core.Address, Token(core), "again", "1.0.0", TestContext.Current.CancellationToken));

        clock.Now += TimeSpan.FromDays(59);
        Assert.False(manager.RenewalDue());
        clock.Now += TimeSpan.FromDays(2);
        Assert.True(manager.RenewalDue());

        await manager.RenewAsync(TestContext.Current.CancellationToken);
        Assert.False(manager.RenewalDue());
        await Assert.ThrowsAsync<CredentialException>(() => manager.RenewAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DEC_94_the_agent_command_reads_the_token_from_standard_input_and_enrolls()
    {
        await using var core = await CoreServer.StartAsync();
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = AutomatRpa.Agent.Program.Run(["enroll", "--core", core.Address.ToString(), "--name", "agent-cli", "--state", state],
            new StringReader(Token(core) + "\n"), output, error, keys, TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Equal(AutomatRpa.Agent.Program.Ok, code);
        Assert.Contains("enrolled as ", output.ToString(), StringComparison.Ordinal);
        Assert.Single(keys.Names);
        Assert.Equal(AutomatRpa.Agent.Program.Failed, AutomatRpa.Agent.Program.Run(["enroll", "--core", core.Address.ToString(), "--name", "x", "--state", state],
            new StringReader(Token(core)), output, error, keys, TimeProvider.System, TestContext.Current.CancellationToken));
        Assert.Contains("already enrolled", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("enroll")]
    [InlineData("enroll", "--name", "a")]
    [InlineData("enroll", "--core", "http://plain.test", "--name", "a")]
    [InlineData("enroll", "--core", "https://core.test", "--name", "a", "--token", "x")]
    [InlineData("run", "--slots", "0")]
    [InlineData("run", "--slots", "many")]
    [InlineData("run", "--core", "https://core.test")]
    public void DEC_94_a_wrong_agent_command_line_shows_the_usage(params string[] args)
    {
        using var error = new StringWriter();

        Assert.Equal(AutomatRpa.Agent.Program.Usage, AutomatRpa.Agent.Program.Run(args, new StringReader(string.Empty), TextWriter.Null, error, keys, TimeProvider.System, TestContext.Current.CancellationToken));
        Assert.Contains("standard input", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DEC_94_without_a_machine_key_store_the_agent_cannot_enroll()
    {
        using var error = new StringWriter();

        Assert.Equal(AutomatRpa.Agent.Program.Unavailable, AutomatRpa.Agent.Program.Run(["enroll", "--core", "https://core.test", "--name", "a"],
            new StringReader("token"), TextWriter.Null, error, null, TimeProvider.System, TestContext.Current.CancellationToken));
        Assert.Contains("Windows", error.ToString(), StringComparison.Ordinal);
    }

    private static string Read(StringWriter log)
    {
        lock (log)
        {
            return log.ToString();
        }
    }

    private static AgentServiceOptions FastService() => new("1.0.0", 1, [])
    {
        RenewalCheckInterval = TimeSpan.FromMilliseconds(100),
        ReconnectDelay = TimeSpan.FromMilliseconds(100),
    };

    [Fact]
    public async Task DEC_94_the_running_agent_renews_its_credential_when_due_and_switches_to_the_new_key()
    {
        await using var core = await CoreServer.StartAsync();
        var clock = new MovableClock(DateTimeOffset.UtcNow);
        var manager = new AgentCredentialManager(state, keys, clock);
        var enrolled = await manager.EnrollAsync(core.Address, Token(core), "agent-service", "1.0.0", TestContext.Current.CancellationToken);
        var old = CertificateFingerprints.Of(X509CertificateLoader.LoadCertificate(enrolled.Current.CertificateBytes));
        clock.Now += TimeSpan.FromDays(61);
        using var log = new StringWriter();
        using var service = new AgentService(manager, new RefusingWork(), FastService(), log, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var running = service.RunAsync(stop.Token);

        await Until(() => manager.State!.Next is null && manager.State.Current.KeyName != enrolled.Current.KeyName, "the service renews and promotes the new key");
        Assert.Equal([manager.State!.Current.KeyName], keys.Names);
        // Promoted only by the Welcome of a session opened with the new key, which the core accepted and on which it
        // retired the old one.
        Assert.NotNull(core.Scalar($"SELECT revoked_at FROM agent_credentials WHERE fingerprint = '{old}'"));
        await Until(() => service.Connection?.Session is not null, "the service has a session with the new key");
        Assert.Equal(enrolled.AgentId, service.Connection!.Session!.AgentId);
        // The new credential is not due: later checks renew nothing more.
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Single(keys.Names);
        await stop.CancelAsync();
        Assert.Equal(AutomatRpa.Protocol.Agent.V1.RejectReason.Unspecified, (await running).Reason);
        var text = Read(log);
        Assert.Contains("credential renewed", text, StringComparison.Ordinal);
        Assert.Contains("the core accepted key " + manager.State.Current.KeyName, text, StringComparison.Ordinal);
        Assert.Null(service.Connection);
    }

    [Fact]
    public async Task DEC_94_a_session_opened_with_the_old_key_does_not_promote_the_renewed_one()
    {
        await using var core = await CoreServer.StartAsync();
        var manager = new AgentCredentialManager(state, keys, TimeProvider.System);
        var enrolled = await manager.EnrollAsync(core.Address, Token(core), "agent-promote", "1.0.0", TestContext.Current.CancellationToken);
        var oldFingerprint = CertificateFingerprints.Of(X509CertificateLoader.LoadCertificate(enrolled.Current.CertificateBytes));
        var renewed = await manager.RenewAsync(TestContext.Current.CancellationToken);
        var newFingerprint = CertificateFingerprints.Of(X509CertificateLoader.LoadCertificate(renewed.Next!.CertificateBytes));

        Assert.False(manager.Promote(oldFingerprint));
        Assert.Equal(2, keys.Names.Count);
        Assert.NotNull(manager.State!.Next);
        Assert.True(manager.Promote(newFingerprint));
        Assert.Equal([renewed.Next.KeyName], keys.Names);
        Assert.False(manager.Promote(newFingerprint));
    }

    [Fact]
    public async Task DEC_94_a_failed_renewal_is_logged_and_the_agent_keeps_its_session_and_key()
    {
        await using var core = await CoreServer.StartAsync();
        var clock = new MovableClock(DateTimeOffset.UtcNow);
        var manager = new AgentCredentialManager(state, keys, clock);
        var enrolled = await manager.EnrollAsync(core.Address, Token(core), "agent-fails", "1.0.0", TestContext.Current.CancellationToken);
        clock.Now += TimeSpan.FromDays(61);
        keys.FailCreate = true;
        using var log = new StringWriter();
        using var service = new AgentService(manager, new RefusingWork(), FastService(), log, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var running = service.RunAsync(stop.Token);

        await Until(() => service.Connection?.Session is not null && Read(log).Contains("renewal failed", StringComparison.Ordinal), "a renewal fails with a session up");
        Assert.Equal(enrolled, manager.State);
        Assert.Equal([enrolled.Current.KeyName], keys.Names);
        keys.FailCreate = false;
        await Until(() => manager.State!.Current.KeyName != enrolled.Current.KeyName, "the next check renews");
        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public async Task DEC_94_the_run_command_connects_with_the_enrolled_key_and_stops_when_asked()
    {
        await using var core = await CoreServer.StartAsync();
        var enrolled = await new AgentCredentialManager(state, keys, TimeProvider.System).EnrollAsync(core.Address, Token(core), "agent-run", "1.0.0", TestContext.Current.CancellationToken);
        using var log = new StringWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var running = Task.Run(() => AutomatRpa.Agent.Program.Run(["run", "--state", state, "--slots", "2", "--admin-pipe", TestPipe], new StringReader(string.Empty), TextWriter.Null, log, keys, TimeProvider.System, stop.Token),
            TestContext.Current.CancellationToken);

        await Until(() => core.Scalar($"SELECT status || ' ' || slots_total FROM agents WHERE id = '{enrolled.AgentId}'") is "connected 2", "the agent connects with two slots");
        await stop.CancelAsync();
        Assert.Equal(AutomatRpa.Agent.Program.Ok, await running);
        Assert.Contains($"agent {enrolled.AgentId} connecting to {core.Address}", Read(log), StringComparison.Ordinal);
    }

    [Fact]
    public void DEC_94_the_run_command_fails_before_the_enrollment_and_without_a_key_store()
    {
        using var error = new StringWriter();

        Assert.Equal(AutomatRpa.Agent.Program.Failed, AutomatRpa.Agent.Program.Run(["run", "--state", state, "--admin-pipe", TestPipe], new StringReader(string.Empty), TextWriter.Null, error, keys, TimeProvider.System, TestContext.Current.CancellationToken));
        Assert.Contains("not enrolled", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(AutomatRpa.Agent.Program.Unavailable, AutomatRpa.Agent.Program.Run(["run"], new StringReader(string.Empty), TextWriter.Null, error, null, TimeProvider.System, TestContext.Current.CancellationToken));
    }

    /// <summary>Keys held in memory, for the tests on Linux.</summary>
    private sealed class MemoryKeys : IMachineKeyStore, IDisposable
    {
        private readonly Dictionary<string, ECDsa> stored = new(StringComparer.Ordinal);

        public List<string> Names
        {
            get
            {
                lock (stored)
                {
                    return [.. stored.Keys.Order(StringComparer.Ordinal)];
                }
            }
        }

        /// <summary>Makes <see cref="Create"/> fail, as a key store that cannot create a key would.</summary>
        public bool FailCreate { get; set; }

        public X509Certificate2 Create(string name, string subject)
        {
            if (FailCreate)
            {
                throw new CryptographicException("fake: the key store cannot create a key");
            }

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
                // A PKCS#12 round trip, as the tests' own certificates do, so TLS can use the key on every platform.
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

    private sealed class MovableClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
