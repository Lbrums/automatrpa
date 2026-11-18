using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Agent.Connection;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Protocol.Agent.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;

namespace AutomatRpa.Integration.Tests;

/// <summary>Agent credentials over the real transport, gRPC with mutual TLS (DEC-94, RF-012, T-01): enrollment with a
/// certificate the core did not know, a session with the enrolled key, revocation that ends the open session
/// (CA-012.1), and renewal on the authenticated connection.</summary>
public class AgentEnrollmentTests
{
    private static readonly AuditActor Admin = new("os_user", null, "FAKE\\admin", "cli");

    /// <summary>A raw agent channel client with <paramref name="certificate"/>, pinning the core's certificate.</summary>
    private static AgentChannel.AgentChannelClient Client(CoreServer core, X509Certificate2 certificate)
    {
        var pinned = CertificateFingerprints.Of(CoreServer.ServerCertificate);
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = [certificate],
                RemoteCertificateValidationCallback = (_, server, _, _) => server is X509Certificate2 x && CertificateFingerprints.Of(x) == pinned,
            },
        };
        return new AgentChannel.AgentChannelClient(GrpcChannel.ForAddress(core.Address, new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true }));
    }

    [Fact]
    public async Task DEC_94_an_agent_enrolls_with_its_own_key_and_then_connects_with_it()
    {
        await using var core = await CoreServer.StartAsync();
        using var certificate = TestCertificates.Create("agent-new.test", server: false);
        var code = core.Credentials.CreateEnrollment("env-dev", Admin);

        var enrolled = await Client(core, certificate).EnrollAsync(
            new EnrollRequest { Code = code.Code, Name = "agent-new", AgentVersion = "1.0.0" }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("development", enrolled.Environment);
        Assert.Equal(CertificateFingerprints.Of(certificate), core.Scalar($"SELECT fingerprint FROM agent_credentials WHERE agent_id = '{enrolled.AgentId}'"));
        var agent = core.Agent(certificate, new RefusingWork());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var running = agent.RunAsync(stop.Token);
        await Until(() => agent.Session is not null, "the enrolled agent has a session");
        Assert.Equal(enrolled.AgentId, agent.Session!.AgentId);
        await stop.CancelAsync();
        await running;

        // The code works once; every refusal looks the same.
        using var other = TestCertificates.Create("other.test", server: false);
        var again = await Assert.ThrowsAsync<RpcException>(() => Client(core, other).EnrollAsync(
            new EnrollRequest { Code = code.Code, Name = "other", AgentVersion = "1.0.0" }, cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);
        Assert.Equal(StatusCode.PermissionDenied, again.StatusCode);
        Assert.Equal("the enrollment was refused: ask the administrator for a new code", again.Status.Detail);
    }

    [Fact]
    public async Task CA_012_1_revoking_a_connected_agent_ends_its_session_and_it_cannot_connect_again()
    {
        await using var core = await CoreServer.StartAsync();
        var agent = core.Agent(CoreServer.AgentA, new RefusingWork());
        var running = agent.RunAsync(TestContext.Current.CancellationToken);
        await Until(() => agent.Session is not null, "the agent has a session");

        Assert.True(await core.Channel.RevokeAsync("agent-a", Admin));

        var stop = await running.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.Equal(RejectReason.CredentialRevoked, stop.Reason);
        Assert.Empty(core.Hub.OpenSessions());
        Assert.Equal("disconnected", core.Scalar("SELECT status FROM agents WHERE id = 'agent-a'"));
        var again = await core.Agent(CoreServer.AgentA, new RefusingWork()).RunAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.Equal(RejectReason.CredentialRevoked, again.Reason);
        Assert.False(await core.Channel.RevokeAsync("no-such-agent", Admin));
    }

    [Fact]
    public async Task DEC_94_an_agent_renews_on_its_authenticated_connection_and_the_old_key_stops_working_once_it_uses_the_new_one()
    {
        await using var core = await CoreServer.StartAsync();
        using var next = TestCertificates.Create("agent-a-2.test", server: false);
        var current = CertificateFingerprints.Of(CoreServer.AgentA);
        byte[] proof;
        using (var key = next.GetECDsaPrivateKey()!)
        {
            proof = key.SignData(AgentCredentials.RenewalProofData("agent-a", current), HashAlgorithmName.SHA256);
        }

        var renewed = await Client(core, CoreServer.AgentA).RenewCredentialAsync(
            new RenewCredentialRequest { Certificate = ByteString.CopyFrom(next.RawData), Proof = ByteString.CopyFrom(proof) },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(renewed.ExpiresAtUnixMs > DateTimeOffset.UtcNow.AddDays(89).ToUnixTimeMilliseconds());
        var agent = core.Agent(next, new RefusingWork());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var running = agent.RunAsync(stop.Token);
        await Until(() => agent.Session is not null, "the agent connects with the renewed key");
        Assert.Equal("agent-a", agent.Session!.AgentId);
        await stop.CancelAsync();
        await running;
        Assert.NotNull(core.Scalar($"SELECT revoked_at FROM agent_credentials WHERE fingerprint = '{current}'"));

        // A renewal without the connection's credential, or with a key that proves nothing, is refused.
        using var stranger = TestCertificates.Create("stranger-2.test", server: false);
        var refused = await Assert.ThrowsAsync<RpcException>(() => Client(core, stranger).RenewCredentialAsync(
            new RenewCredentialRequest { Certificate = ByteString.CopyFrom(stranger.RawData), Proof = ByteString.CopyFrom([1, 2, 3]) },
            cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);
        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"timed out waiting until {what}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }
}
