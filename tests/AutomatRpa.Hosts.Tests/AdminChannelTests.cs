extern alias CoreHost;

using System.Net.Sockets;
using System.Security.Cryptography;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using AutomatRpa.Core.Vault;
using AutomatRpa.Protocol.Admin.V1;
using CoreHost::AutomatRpa.Core.Host.Admin;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The local administration channel (ADR-013, RF-018) over its Linux development transport, a Unix
/// socket, with the real host, a real platform database and a real vault store: the caller comes from the
/// transport, the policy refuses everyone but an elevated administrator or SYSTEM, every call is audited with
/// the operating-system user, and exclusive commands run one at a time. The Windows named pipe and its token
/// checks are tested on Windows Server (N3).</summary>
public sealed class AdminChannelTests : IAsyncDisposable
{
    private static readonly RecoveryKeyFile Recovery = RecoveryKey.Create("fake recovery passphrase admin");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-admin-").FullName;
    private readonly RSA protector = RSA.Create(2048);
    private readonly SqliteConnection connection;
    private readonly VaultStore vault;
    private readonly AuditTrail trail;
    private readonly List<WebApplication> hosts = [];

    public AdminChannelTests()
    {
        var database = Path.Combine(directory, "platform.db");
        new Migrator(TimeProvider.System).Migrate(database, PlatformMigrations.All);
        connection = PlatformDatabase.Open(database);
        trail = new AuditTrail(connection, TimeProvider.System);
        var vaultPath = Path.Combine(directory, VaultStore.FileName);
        VaultStore.Create(vaultPath, new ProtectorKey("test", "p", protector.ExportSubjectPublicKeyInfo()), Recovery.PublicKey, TimeProvider.System);
        vault = VaultStore.Open(vaultPath, new Keys(protector), TimeProvider.System);
    }

    private string Socket => Path.Combine(directory, "admin", "admin.sock");

    public async ValueTask DisposeAsync()
    {
        foreach (var host in hosts)
        {
            await host.DisposeAsync();
        }

        vault.Dispose();
        connection.Dispose();
        protector.Dispose();
        SqliteConnection.ClearAllPools();
        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    private async Task<LocalAdmin.LocalAdminClient> Start(IAdminCallerSource? callers = null, VaultStore? withVault = null, bool noVault = false, Action<string>? log = null)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport; the named pipe has its own tests on Windows Server");
        var host = await AdminChannelHost.StartUnixSocketAsync(Socket, new LocalAdminContext("1.2.3-test", noVault ? null : withVault ?? vault) { Log = log },
            connection, trail, callers, TestContext.Current.CancellationToken);
        hosts.Add(host);
        return Client();
    }

    private LocalAdmin.LocalAdminClient Client()
    {
        var path = Socket;
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellation) =>
            {
                var socket = new System.Net.Sockets.Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellation);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
        return new LocalAdmin.LocalAdminClient(channel);
    }

    private List<(string Actor, string? Sid, string Action, string Result, string Detail)> Audit()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT actor_label, actor_id, action, result, detail FROM audit_events WHERE actor_kind = 'os_user' AND source = 'cli' ORDER BY id;";
        using var rows = command.ExecuteReader();
        var list = new List<(string, string?, string, string, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4)));
        }

        return list;
    }

    private static AdminCaller Caller(bool administrators = true, bool high = true, bool system = false, bool remote = false) =>
        new("FAKE\\someone", "S-1-5-21-1-2-3-1001", "interactive", 4242, 2, administrators, high, system, remote);

    [Fact]
    public async Task CA_018_1_root_on_the_unix_socket_reaches_the_core_and_sees_itself_as_the_caller()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Environment.UserName == "root", "the Unix socket accepts only root; run as root on Linux");
        var client = await Start();

        var status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(("1.2.3-test", true, false), (status.ProductVersion, status.VaultOpen, status.Maintenance));
        Assert.Equal(("root", "0", "peer", (uint)Environment.ProcessId), (status.Caller.User, status.Caller.Sid, status.Caller.Logon, status.Caller.ProcessId));
        var (actor, sid, action, result, detail) = Assert.Single(Audit());
        Assert.Equal(("root", "0", "admin.get_status", "allowed"), (actor, sid, action, result));
        Assert.Contains($"\"process_id\":{Environment.ProcessId}", detail, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(Socket)!));
        }
    }

    [Fact]
    public async Task RNF_006_an_unexpected_failure_of_a_call_is_written_to_the_cores_log_and_audited_as_failed()
    {
        // A vault already closed fails inside the method with an error that is not an answer of the channel.
        var closed = VaultStore.Open(Path.Combine(directory, VaultStore.FileName), new Keys(protector), TimeProvider.System);
        closed.Dispose();
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var client = await Start(new FixedCallers(Caller()), withVault: closed, log: lines.Enqueue);

        using var call = client.RotateMasterKey(new RotateMasterKeyRequest(), cancellationToken: TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            while (await call.ResponseStream.MoveNext(TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(StatusCode.Unknown, error.StatusCode);
        var line = Assert.Single(lines);
        Assert.StartsWith("admin.rotate_master_key failed on an unexpected error: System.ObjectDisposedException", line, StringComparison.Ordinal);
        Assert.Equal(("admin.rotate_master_key", "failed"), Audit() is [.., var last] ? (last.Action, last.Result) : default);
    }

    [Theory]
    [InlineData(false, true, false, false)]   // a filtered administrator token: Administrators only for deny
    [InlineData(true, false, false, false)]   // an administrator at medium or low integrity
    [InlineData(false, false, false, false)]  // a standard user
    [InlineData(true, true, false, true)]     // a remote client
    [InlineData(false, false, true, true)]    // SYSTEM of another computer
    public async Task CA_018_1_a_caller_without_an_elevated_administrator_token_is_refused_and_audited(bool administrators, bool high, bool system, bool remote)
    {
        var client = await Start(new FixedCallers(Caller(administrators, high, system, remote)));

        var error = await Assert.ThrowsAsync<RpcException>(() => client.GetStatusAsync(new GetStatusRequest(), cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);

        Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
        Assert.Contains("administrator", error.Status.Detail, StringComparison.Ordinal);
        var (actor, sid, action, result, detail) = Assert.Single(Audit());
        Assert.Equal(("FAKE\\someone", "S-1-5-21-1-2-3-1001", "admin.get_status", "denied"), (actor, sid, action, result));
        Assert.Contains("\"session_id\":2", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_018_1_a_connection_whose_caller_cannot_be_read_is_refused_and_audited()
    {
        var client = await Start(new FixedCallers(null));

        var error = await Assert.ThrowsAsync<RpcException>(() => client.GetStatusAsync(new GetStatusRequest(), cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);

        Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
        Assert.Equal(("unknown", null, "denied"), (Audit()[0].Actor, Audit()[0].Sid, Audit()[0].Result));
    }

    [Theory]
    [InlineData(true, true, false)]   // an elevated administrator
    [InlineData(false, true, true)]   // SYSTEM
    public async Task CA_020_5_an_allowed_call_is_audited_with_the_operating_system_user(bool administrators, bool high, bool system)
    {
        var client = await Start(new FixedCallers(Caller(administrators, high, system)));

        var status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(("FAKE\\someone", "S-1-5-21-1-2-3-1001", "interactive", 4242u, 2u),
            (status.Caller.User, status.Caller.Sid, status.Caller.Logon, status.Caller.ProcessId, status.Caller.SessionId));
        var row = Assert.Single(Audit());
        Assert.Equal(("admin.get_status", "allowed"), (row.Action, row.Result));
        Assert.Contains("\"logon\":\"interactive\"", row.Detail, StringComparison.Ordinal);
        Assert.Null(trail.FirstBroken());
    }

    [Fact]
    public async Task ADR_013_rotating_the_master_key_streams_progress_and_keeps_every_secret_readable()
    {
        var client = await Start(new FixedCallers(Caller()));
        var secret = new SecretRef("s1", "env-dev", "token");
        vault.Put(secret, """{"token":"fake-admin-token"}"""u8);

        var progress = new List<Progress>();
        using (var call = client.RotateMasterKey(new RotateMasterKeyRequest(), cancellationToken: TestContext.Current.CancellationToken))
        {
            await foreach (var message in call.ResponseStream.ReadAllAsync(TestContext.Current.CancellationToken))
            {
                progress.Add(message);
            }
        }

        Assert.Equal(["rotating", "done"], progress.Select(p => p.Stage));
        Assert.True(progress[^1].Done);
        Assert.False(string.IsNullOrEmpty(progress[^1].Result));
        var value = vault.Read(secret);
        Assert.Equal("""{"token":"fake-admin-token"}""", System.Text.Encoding.UTF8.GetString(value));
        CryptographicOperations.ZeroMemory(value);
        Assert.Equal(("admin.rotate_master_key", "allowed"), (Audit()[0].Action, Audit()[0].Result));
        Assert.DoesNotContain(Audit(), r => r.Detail.Contains("fake-admin-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADR_013_an_exclusive_command_is_refused_while_another_one_runs()
    {
        var gate = new ExclusiveCommands();
        using (gate.TryEnter("restore"))
        {
            Assert.Null(gate.TryEnter("rotate_master_key"));
            Assert.Equal("restore", gate.Running);
        }

        Assert.Null(gate.Running);
        using var again = gate.TryEnter("rotate_master_key");
        Assert.NotNull(again);
        again.Dispose();
        again.Dispose();
        Assert.Null(gate.Running);

        // Through the channel: one rotation runs at a time.
        var client = await Start(new FixedCallers(Caller()));
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async attempt =>
        {
            try
            {
                using var call = client.RotateMasterKey(new RotateMasterKeyRequest(), cancellationToken: TestContext.Current.CancellationToken);
                await foreach (var _ in call.ResponseStream.ReadAllAsync(TestContext.Current.CancellationToken))
                {
                }

                return StatusCode.OK;
            }
            catch (RpcException error)
            {
                return error.StatusCode;
            }
        }));

        Assert.Contains(StatusCode.OK, results);
        Assert.All(results, code => Assert.True(code is StatusCode.OK or StatusCode.FailedPrecondition, code.ToString()));
        Assert.Equal(results.Count(r => r == StatusCode.FailedPrecondition), Audit().Count(r => r.Result == "failed" && r.Detail.Contains("FailedPrecondition", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ADR_013_a_rotation_without_an_open_vault_fails_and_is_audited_as_failed()
    {
        var client = await Start(new FixedCallers(Caller()), noVault: true);

        var status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: TestContext.Current.CancellationToken);
        using var call = client.RotateMasterKey(new RotateMasterKeyRequest(), cancellationToken: TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(TestContext.Current.CancellationToken));

        Assert.False(status.VaultOpen);
        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
        Assert.Equal(("admin.rotate_master_key", "failed"), (Audit()[^1].Action, Audit()[^1].Result));
    }

    [Theory]
    [InlineData("/automatrpa.admin.v1.LocalAdmin/RotateMasterKey", "admin.rotate_master_key")]
    [InlineData("/automatrpa.admin.v1.LocalAdmin/GetStatus", "admin.get_status")]
    [InlineData("Ping", "admin.ping")]
    public void RF_020_the_audit_action_is_the_method_in_snake_case(string method, string action) =>
        Assert.Equal(action, AdminAuthorization.Action(method));

    [Fact]
    public void ADR_013_the_unix_peer_name_comes_from_passwd_or_is_the_uid()
    {
        var passwd = Path.Combine(directory, "passwd");
        File.WriteAllLines(passwd, ["root:x:0:0:root:/root:/bin/sh", "broken", "fake:x:1234:1234::/home/fake:/bin/sh"]);

        Assert.Equal("fake", UnixPeerCallerSource.UserName(1234, passwd));
        Assert.Equal("4321", UnixPeerCallerSource.UserName(4321, passwd));
        Assert.Equal("7", UnixPeerCallerSource.UserName(7, Path.Combine(directory, "missing")));
        Assert.Null(new UnixPeerCallerSource().Read(new DefaultHttpContext()));
    }

    private sealed class FixedCallers(AdminCaller? caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }

    private sealed class Keys(RSA key) : IProtectorKeys
    {
        public RSA? Open(string kind, string keyName)
        {
            var copy = RSA.Create();
            copy.ImportParameters(key.ExportParameters(includePrivateParameters: true));
            return copy;
        }
    }
}
