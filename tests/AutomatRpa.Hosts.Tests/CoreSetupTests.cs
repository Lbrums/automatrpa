extern alias CliHost;
extern alias CoreHost;

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AutomatRpa.Abstractions;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Vault;
using CoreHost::AutomatRpa.Core.Host;
using CoreHost::AutomatRpa.Core.Host.Admin;
using CoreHost::AutomatRpa.Core.Host.Setup;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The initial setup by the local CLI against the real core process composition (Delivery plan, M2;
/// RF-018, UC-07): the installation's mode and environments (RF-026, DEC-26), the first administrator (RF-019),
/// the TLS certificate (RNF-002) and the vault with its recovery key (ADR-012), over the Linux development
/// transport of the administration channel; and the maintenance mode of the core (ADR-013, rule 7). The named
/// pipe has its own tests on Windows Server.</summary>
public sealed class CoreSetupTests : IAsyncDisposable
{
    private const string AdminPassword = "fake-Admin-pass-0001";
    private const string Passphrase = "fake recovery passphrase 0001";

    private readonly string directory = Directory.CreateTempSubdirectory("arp-core-setup-").FullName;
    private CoreRuntime? core;

    private string Data => Path.Combine(directory, "data");

    private string Socket => Path.Combine(directory, "admin", "admin.sock");

    private string RecoveryFile => Path.Combine(directory, "recovery.key");

    public async ValueTask DisposeAsync()
    {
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

    private async Task Start(bool maintenance = false, bool allowed = true, int agentPort = 0, ICoreCertificateStore? certificates = null)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport; the named pipe has its own tests on Windows Server");
        if (core is not null)
        {
            await core.DisposeAsync();
        }

        core = await CoreRuntime.StartAsync(new CoreOptions(Data, "1.2.3-test")
        {
            Maintenance = maintenance,
            CertificateStore = certificates,
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, agentPort),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = Socket,
            AdminCallers = new FixedCallers(new AdminCaller("FAKE\\admin", "S-1-5-21-1-2-3-500", "interactive", 77, 1, allowed, allowed, false, false)),
        }, cancellation: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DEC_102_setup_status_and_restart_share_the_selected_tls_storage_provider()
    {
        using var store = new MemoryCertificates();
        await Start(certificates: store);
        var setup = Setup("development");
        Assert.Equal(0, setup.Code);
        Assert.True(core!.Operating);
        Assert.Equal(1, store.Saves);
        Assert.True(store.Loads > 0);
        Assert.False(Directory.Exists(Path.Combine(Data, "tls")));

        var status = Run(null, "admin", "status");
        Assert.Equal(0, status.Code);
        Assert.True(store.PublicLoads > 0);
        var previousLoads = store.Loads;
        await Start(certificates: store);
        Assert.True(core!.Operating);
        Assert.True(store.Loads > previousLoads);
        Assert.Equal(1, store.Saves);
        Assert.False(Directory.Exists(Path.Combine(Data, "tls")));
    }

    private sealed class MemoryCertificates : ICoreCertificateStore, IDisposable
    {
        private byte[]? bytes;
        public int Saves { get; private set; }
        public int Loads { get; private set; }
        public int PublicLoads { get; private set; }

        public X509Certificate2? Load()
        {
            Loads++;
            return bytes is null ? null : X509CertificateLoader.LoadPkcs12(bytes, null);
        }

        public X509Certificate2? LoadPublic()
        {
            PublicLoads++;
            using var certificate = Load();
            return certificate is null ? null : X509CertificateLoader.LoadCertificate(certificate.RawData);
        }

        public void Save(X509Certificate2 certificate)
        {
            Saves++;
            Dispose();
            bytes = certificate.Export(X509ContentType.Pkcs12);
        }

        public void Dispose()
        {
            if (bytes is not null)
            {
                CryptographicOperations.ZeroMemory(bytes);
                bytes = null;
            }
        }
    }

    private (int Code, string Out, string Err) Run(string? input, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var reader = new StringReader(input ?? string.Empty);
        var code = Cli.Run([.. args, "--admin-socket", Socket], reader, output, error);
        return (code, output.ToString(), error.ToString());
    }

    private (int Code, string Out, string Err) Setup(string mode = "mixed", string password = AdminPassword, string passphrase = Passphrase) =>
        Run($"{password}\n{passphrase}\n", "setup", "--name", "Fake Corp", "--mode", mode, "--admin", "root.admin", "--admin-name", "Root Admin",
            "--tls-self-signed", "localhost,127.0.0.1", "--recovery-key-out", RecoveryFile);

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read)
    {
        using var connection = PlatformDatabase.Open(Path.Combine(Data, "platform.db"));
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var rows = command.ExecuteReader();
        var list = new List<T>();
        while (rows.Read())
        {
            list.Add(read(rows));
        }

        return list;
    }

    [Fact]
    public async Task RF_018_before_the_setup_only_the_administration_channel_answers()
    {
        await Start();

        Assert.False(core!.Operating);
        var (code, output, _) = Run(null, "admin", "status");
        Assert.Equal(Cli.Ok, code);
        Assert.Contains("configured: no", output, StringComparison.Ordinal);
        Assert.Contains("vault open: no", output, StringComparison.Ordinal);
        var enrollment = Run(null, "agent", "enrollment-code", "--environment", "production");
        Assert.Equal(1, enrollment.Code);
        Assert.Contains("agent channel does not run", enrollment.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RF_026_the_setup_records_the_mode_and_creates_its_environments()
    {
        await Start();

        var (code, output, error) = Setup("mixed");

        Assert.True(code == Cli.Ok, error);
        Assert.Contains("environments: production, development", output, StringComparison.Ordinal);
        Assert.Equal([("mixed", "Fake Corp")], Query("SELECT mode, name FROM installation;", r => (r.GetString(0), r.GetString(1))));
        Assert.Equal([("development", "development"), ("production", "production")],
            Query("SELECT kind, name FROM environments ORDER BY kind;", r => (r.GetString(0), r.GetString(1))));
        var status = Run(null, "admin", "status");
        Assert.Contains("configured: yes, mixed", status.Out, StringComparison.Ordinal);
        Assert.Contains("vault open: yes", status.Out, StringComparison.Ordinal);
        Assert.Contains("tls key fingerprint: sha256:", status.Out, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("production", "production")]
    [InlineData("development", "development")]
    public async Task RF_026_production_and_development_installations_have_one_environment(string mode, string environment)
    {
        await Start();

        Assert.Equal(Cli.Ok, Setup(mode).Code);

        Assert.Equal([environment], Query("SELECT kind FROM environments;", r => r.GetString(0)));
    }

    [Fact]
    public async Task RF_019_the_setup_creates_the_first_administrator_with_the_role_in_every_environment()
    {
        await Start();

        Assert.Equal(Cli.Ok, Setup("mixed").Code);

        var user = Assert.Single(Query("SELECT id, username, display_name, kind, password_hash FROM users;",
            r => (Id: r.GetString(0), Name: r.GetString(1), Display: r.GetString(2), Kind: r.GetString(3), Hash: r.GetString(4))));
        Assert.Equal(("root.admin", "Root Admin", "local"), (user.Name, user.Display, user.Kind));
        Assert.StartsWith("pbkdf2-sha256$600000$", user.Hash, StringComparison.Ordinal);
        Assert.True(PasswordHasher.Verify(user.Hash, AdminPassword));
        Assert.False(PasswordHasher.Verify(user.Hash, AdminPassword + "x"));
        Assert.Equal([("administrator", "development"), ("administrator", "production")],
            Query("SELECT g.role, e.kind FROM role_grants g JOIN environments e ON e.id = g.environment_id WHERE g.user_id = '" + user.Id + "' ORDER BY e.kind;",
                r => (r.GetString(0), r.GetString(1))));
    }

    [Fact]
    public async Task RF_018_the_setup_runs_once()
    {
        await Start();
        Assert.Equal(Cli.Ok, Setup().Code);
        File.Delete(RecoveryFile);

        var (code, _, error) = Setup();

        Assert.Equal(1, code);
        Assert.Contains("already set up", error, StringComparison.Ordinal);
        Assert.False(File.Exists(RecoveryFile));
        Assert.Equal(1L, Assert.Single(Query("SELECT COUNT(*) FROM users;", r => r.GetInt64(0))));
    }

    [Theory]
    [InlineData("mixed", "short", Passphrase, "at least 12 characters")]
    [InlineData("mixed", AdminPassword, "too short", "at least 16 characters")]
    [InlineData("mixed", AdminPassword, AdminPassword, "must differ")]
    [InlineData("staging", AdminPassword, Passphrase, "production, development or mixed")]
    public async Task RF_018_a_setup_with_a_bad_value_changes_nothing_and_can_be_run_again(string mode, string password, string passphrase, string message)
    {
        await Start();

        var (code, _, error) = Setup(mode, password, passphrase);

        Assert.Equal(1, code);
        Assert.Contains(message, error, StringComparison.Ordinal);
        Assert.DoesNotContain(password, error, StringComparison.Ordinal);
        Assert.Null(core!.Setup.Current());
        Assert.False(core.Operating);
        Assert.False(File.Exists(RecoveryFile));
        Assert.Equal(Cli.Ok, Setup().Code);
        Assert.True(core.Operating);
    }

    [Fact]
    public async Task ADR_012_the_setup_creates_the_vault_and_hands_out_the_recovery_key_once()
    {
        await Start();

        var (code, output, error) = Setup();

        Assert.Equal(Cli.Ok, code);
        Assert.Contains("keep it offline", error, StringComparison.Ordinal);
        Assert.Contains($"recovery key: {RecoveryFile}", output, StringComparison.Ordinal);
        // The file is the encrypted private key: it opens only with the passphrase, and its public half is the
        // one the vault keeps for the master key's recovery copy.
        var file = File.ReadAllBytes(RecoveryFile);
        using var recovery = RecoveryKey.Open(file, Passphrase);
        Assert.Throws<VaultException>(() => RecoveryKey.Open(file, Passphrase + "!"));
        using var vault = new SqliteConnection($"Data Source={Path.Combine(Data, VaultStore.FileName)};Mode=ReadOnly;Pooling=False");
        vault.Open();
        using var command = vault.CreateCommand();
        command.CommandText = "SELECT public_key FROM recovery_keys WHERE state = 'active';";
        Assert.Equal(recovery.ExportSubjectPublicKeyInfo(), (byte[])command.ExecuteScalar()!);
    }

    [Fact]
    public async Task CA_018_3_the_secrets_of_the_setup_reach_no_argument_log_audit_or_file_in_clear()
    {
        await Start();

        var (code, output, error) = Setup();

        Assert.Equal(Cli.Ok, code);
        foreach (var secret in new[] { AdminPassword, Passphrase })
        {
            Assert.DoesNotContain(secret, output + error, StringComparison.Ordinal);
            foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".sock", StringComparison.Ordinal)))
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var memory = new MemoryStream();
                await stream.CopyToAsync(memory, TestContext.Current.CancellationToken);
                Assert.True(memory.ToArray().AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0, $"{file} holds a secret of the setup in clear");
                Assert.True(memory.ToArray().AsSpan().IndexOf(Encoding.Unicode.GetBytes(secret)) < 0, $"{file} holds a secret of the setup in clear");
            }
        }

        // A secret option is refused before anything is sent (CA-018.3).
        var refused = Run(null, "setup", "--name", "x", "--mode", "mixed", "--admin", "a", "--admin-password", AdminPassword);
        Assert.Equal(Cli.Usage, refused.Code);
        Assert.Contains("never passed as command-line arguments", refused.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_020_5_the_setup_is_audited_with_the_operating_system_user()
    {
        await Start();

        Assert.Equal(Cli.Ok, Setup().Code);

        var audit = Query("SELECT actor_kind, actor_label, actor_id, action, result, source, detail FROM audit_events ORDER BY id;",
            // The core's own records (the initial catalog, DEC-116) have no actor id.
            r => (Kind: r.GetString(0), Label: r.GetString(1), Sid: r.IsDBNull(2) ? null : r.GetString(2), Action: r.GetString(3), Result: r.GetString(4), Source: r.GetString(5),
                Detail: r.IsDBNull(6) ? string.Empty : r.GetString(6)));
        foreach (var action in new[] { "installation.setup", "user.create_first_administrator", "tls.set_certificate", "vault.create", "admin.initial_setup" })
        {
            var record = Assert.Single(audit, a => a.Action == action);
            Assert.Equal(("os_user", "FAKE\\admin", "S-1-5-21-1-2-3-500", "allowed", "cli"), (record.Kind, record.Label, record.Sid, record.Result, record.Source));
        }

        Assert.DoesNotContain(audit, a => a.Detail.Contains(AdminPassword, StringComparison.Ordinal) || a.Detail.Contains(Passphrase, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CA_018_1_a_caller_who_is_not_an_elevated_administrator_cannot_set_the_installation_up()
    {
        await Start(allowed: false);

        var (code, _, error) = Setup();

        Assert.Equal(77, code);
        Assert.Contains("administrator", error, StringComparison.Ordinal);
        Assert.Null(core!.Setup.Current());
        Assert.False(File.Exists(RecoveryFile));
        Assert.Contains(("admin.initial_setup", "denied"), Query("SELECT action, result FROM audit_events;", r => (r.GetString(0), r.GetString(1))));
    }

    [Fact]
    public async Task RF_018_after_the_setup_the_core_operates_and_issues_enrollment_codes_with_its_tls_key()
    {
        await Start();
        Assert.Equal(Cli.Ok, Setup("production").Code);

        Assert.True(core!.Operating);
        Assert.NotNull(core.AgentAddress);
        var (code, output, _) = Run(null, "agent", "enrollment-code", "--environment", "production");
        Assert.Equal(Cli.Ok, code);
        Assert.True(EnrollmentTokens.TryParse(output.Trim(), out _, out var coreKey));
        Assert.Equal(core.Setup.TlsKeyFingerprint(), coreKey);

        // The agent endpoint serves that certificate and wants a client certificate (ADR-007, mutual TLS).
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, core.AgentAddress!.Port, TestContext.Current.CancellationToken);
        string? served = null;
        await using var tls = new System.Net.Security.SslStream(client.GetStream(), false, (_, certificate, _, _) =>
        {
            // Pinned by the key in the enrollment code, as the agent does (DEC-94).
            served = CertificateFingerprints.Of(new X509Certificate2(certificate!));
            return served == coreKey;
        });
        await tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ApplicationProtocols = [System.Net.Security.SslApplicationProtocol.Http2],
        }, TestContext.Current.CancellationToken);
        Assert.Equal(coreKey, served);
        Assert.True(tls.SslProtocol >= System.Security.Authentication.SslProtocols.Tls12);
    }

    [Fact]
    public async Task RF_009_a_restarted_core_opens_the_vault_and_operates_from_the_data_folder_alone()
    {
        await Start();
        Assert.Equal(Cli.Ok, Setup().Code);
        var fingerprint = core!.Setup.TlsKeyFingerprint();

        await Start();

        Assert.True(core!.Operating);
        Assert.Equal(fingerprint, core.Setup.TlsKeyFingerprint());
        var status = Run(null, "admin", "status");
        Assert.Contains("vault open: yes", status.Out, StringComparison.Ordinal);
        Assert.Equal(Cli.Ok, Run(null, "vault", "rotate-master-key").Code);
    }

    [Fact]
    public async Task ADR_013_rule_7_in_maintenance_mode_only_the_administration_channel_answers_and_nothing_is_dispatched()
    {
        await Start();
        Assert.Equal(Cli.Ok, Setup("development").Code);
        var port = core!.AgentAddress!.Port;

        await Start(maintenance: true);

        Assert.False(core!.Operating);
        Assert.Null(core.AgentAddress);
        var status = Run(null, "admin", "status");
        Assert.Equal(Cli.Ok, status.Code);
        Assert.Contains("maintenance: yes", status.Out, StringComparison.Ordinal);
        Assert.Contains("configured: yes, development", status.Out, StringComparison.Ordinal);
        // No agent listener: an agent cannot connect, so nothing can be dispatched.
        using var client = new System.Net.Sockets.TcpClient();
        await Assert.ThrowsAnyAsync<System.Net.Sockets.SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken).AsTask());
        // A queued run stays queued while the core is in maintenance.
        using (var connection = PlatformDatabase.Open(Path.Combine(Data, "platform.db")))
        using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO folders (id, environment_id, name, created_at) SELECT 'folder', id, 'f', 0 FROM environments;
                INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) SELECT 'flow', id, 'folder', 'sample', 't', 0 FROM environments;
                INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, created_by, created_at)
                  VALUES ('flow-v1', 'flow', 1, 'fake', 'sha256:00', 'automatrpa/flow/v1', 'cli', 't', 0);
                INSERT INTO runs (id, environment_id, flow_id, flow_version_id, state, queue_seq, trigger_kind, triggered_by, parameters_hash, requested_at, store_path)
                  SELECT 'run', id, 'flow', 'flow-v1', 'queued', 1, 'manual', 't', 'sha256:00', 0, 'runs/run' FROM environments;
                """;
            seed.ExecuteNonQuery();
        }

        await Task.Delay(TimeSpan.FromMilliseconds(800), TestContext.Current.CancellationToken);
        Assert.Equal(["queued"], Query("SELECT state FROM runs;", r => r.GetString(0)));
    }

    [Fact]
    public async Task RNF_002_the_tls_certificate_is_replaced_by_one_of_the_organization_from_a_file()
    {
        await Start();
        Assert.Equal(Cli.Ok, Setup().Code);
        var before = core!.Setup.TlsKeyFingerprint();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=core.fake.example", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
        var pfx = Path.Combine(directory, "core.pfx");
        await File.WriteAllBytesAsync(pfx, certificate.Export(X509ContentType.Pkcs12, "fake-pfx-pass"), TestContext.Current.CancellationToken);

        var wrong = Run("not the password\n", "tls", "set-certificate", "--tls-pfx", pfx);
        var (code, output, error) = Run("fake-pfx-pass\n", "tls", "set-certificate", "--tls-pfx", pfx);

        Assert.Equal(1, wrong.Code);
        Assert.Contains("opens with this password", wrong.Err, StringComparison.Ordinal);
        Assert.True(code == Cli.Ok, error);
        Assert.Contains("CN=core.fake.example", output, StringComparison.Ordinal);
        Assert.Contains("after its next restart", error, StringComparison.Ordinal);
        Assert.Equal(CertificateFingerprints.Of(certificate), core.Setup.TlsKeyFingerprint());
        Assert.NotEqual(before, core.Setup.TlsKeyFingerprint());
        Assert.Equal(2, Query("SELECT 1 FROM audit_events WHERE action = 'tls.set_certificate' AND result = 'allowed';", _ => 1).Count);
        await Start();
        Assert.True(core!.Operating);
    }

    [Theory]
    [InlineData("setup")]
    [InlineData("setup", "--name", "x", "--mode", "mixed", "--admin", "root.admin", "--recovery-key-out", "r.key")]
    [InlineData("setup", "--name", "x", "--mode", "mixed", "--admin", "root.admin", "--recovery-key-out", "r.key", "--tls-self-signed", "a", "--tls-pfx", "b")]
    [InlineData("setup", "--name", "x", "--name", "y")]
    [InlineData("setup", "--unknown", "x")]
    [InlineData("tls", "set-certificate")]
    [InlineData("tls", "set-certificate", "--tls-self-signed")]
    public async Task RF_018_a_setup_command_with_wrong_options_prints_the_usage_and_sends_nothing(params string[] args)
    {
        await Start();

        var (code, _, error) = Run(null, args);

        Assert.Equal(Cli.Usage, code);
        Assert.Contains("usage", error, StringComparison.Ordinal);
        Assert.Empty(Query("SELECT 1 FROM audit_events;", _ => 1));
    }

    [Fact]
    public async Task RF_018_the_setup_never_overwrites_a_file_with_the_recovery_key_and_reports_an_unreadable_certificate()
    {
        await Start();
        await File.WriteAllTextAsync(RecoveryFile, "fake existing file", TestContext.Current.CancellationToken);

        var existing = Setup();
        File.Delete(RecoveryFile);
        var unreadable = Run($"{AdminPassword}\n{Passphrase}\n\n", "setup", "--name", "Fake Corp", "--mode", "mixed", "--admin", "root.admin",
            "--tls-pfx", Path.Combine(directory, "missing.pfx"), "--recovery-key-out", RecoveryFile);
        var bad = Run(null, "tls", "set-certificate", "--tls-self-signed", "not a host name!");

        Assert.Equal(Cli.NoInput, existing.Code);
        Assert.Contains("already exists", existing.Err, StringComparison.Ordinal);
        Assert.Equal(Cli.NoInput, unreadable.Code);
        Assert.Contains("cannot read", unreadable.Err, StringComparison.Ordinal);
        Assert.Equal(1, bad.Code);
        Assert.Contains("neither a DNS name nor an IP address", bad.Err, StringComparison.Ordinal);
        Assert.Null(core!.Setup.Current());
    }

    [Fact]
    public async Task RF_018_the_tls_certificate_cannot_be_replaced_before_the_setup()
    {
        await Start();

        var (code, _, error) = Run(null, "tls", "set-certificate", "--tls-self-signed", "localhost");

        Assert.Equal(1, code);
        Assert.Contains("not set up yet", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADR_012_a_setup_whose_core_cannot_start_operating_still_hands_out_the_recovery_key()
    {
        // The agent port is taken by another program: the core cannot start operating right after the setup.
        using var taken = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var port = ((IPEndPoint)taken.LocalEndpoint).Port;
        await Start(agentPort: port);

        var (code, output, error) = Setup();

        Assert.True(code == Cli.Ok, error);
        Assert.Contains("recovery key:", output, StringComparison.Ordinal);
        using (RecoveryKey.Open(File.ReadAllBytes(RecoveryFile), Passphrase))
        {
        }

        Assert.NotNull(core!.Setup.Current());
        Assert.False(core.Operating);
        // Nothing of the failed start stays open: once the port is free, the next start of the core operates.
        taken.Stop();
        await Start(agentPort: port);
        Assert.True(core!.Operating);
    }

    [Fact]
    public async Task ADR_012_a_new_setup_never_deletes_a_vault_that_holds_secrets()
    {
        await Start();
        Assert.Equal(Cli.Ok, Setup().Code);
        var vaultPath = Path.Combine(Data, VaultStore.FileName);
        using (var vault = VaultStore.Open(vaultPath, new CoreHost::AutomatRpa.Core.Host.Setup.HostProtectorKeys(Data), TimeProvider.System))
        {
            vault.Put(new SecretRef("secret-1", "env", "token"), Encoding.UTF8.GetBytes("""{"token":"fake-token-0001"}"""));
        }

        // The platform database is lost, the vault is not.
        await core!.DisposeAsync();
        core = null;
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(Data, "platform.db*"))
        {
            File.Delete(file);
        }

        await Start();
        File.Delete(RecoveryFile);
        var before = File.ReadAllBytes(vaultPath);

        var (code, _, error) = Setup();

        Assert.Equal(1, code);
        Assert.Contains("restore the backup", error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(vaultPath));
        Assert.Null(core!.Setup.Current());
        Assert.False(File.Exists(RecoveryFile));
    }

    private sealed class FixedCallers(AdminCaller? caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }
}
