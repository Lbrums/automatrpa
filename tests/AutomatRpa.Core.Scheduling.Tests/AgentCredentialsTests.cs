using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Scheduling.Agents;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Core.Scheduling.Tests;

/// <summary>Agent credentials (DEC-94, RF-012, T-01): one-time enrollment codes kept as hashes, enrollment of a key
/// the agent created, renewal with proof of possession, revocation (CA-012.1), and the retirement of the old
/// credential on the first connection with the new one. Keys and names are fake.</summary>
public sealed class AgentCredentialsTests : IDisposable
{
    private static readonly AuditActor Admin = new("os_user", "S-1-5-21-0-0-0-500", "FAKE\\admin", "cli");

    private readonly SessionDatabase db = new();
    private readonly AuditTrail audit;
    private readonly AgentCredentials credentials;

    public AgentCredentialsTests()
    {
        audit = new AuditTrail(db.Connection, db.Clock);
        credentials = new AgentCredentials(db.Connection, audit, db.Clock);
    }

    public void Dispose() => db.Dispose();

    private static X509Certificate2 Certificate(string name, bool rsa = false)
    {
        using AsymmetricAlgorithm key = rsa ? RSA.Create(2048) : ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = rsa
            ? new CertificateRequest($"CN={name}", (RSA)key, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)
            : new CertificateRequest($"CN={name}", (ECDsa)key, HashAlgorithmName.SHA256);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
    }

    private static byte[] Proof(X509Certificate2 certificate, string agentId, string currentFingerprint)
    {
        var data = AgentCredentials.RenewalProofData(agentId, currentFingerprint);
        if (certificate.GetECDsaPrivateKey() is { } ecdsa)
        {
            using (ecdsa)
            {
                return ecdsa.SignData(data, HashAlgorithmName.SHA256);
            }
        }

        using var rsa = certificate.GetRSAPrivateKey()!;
        return rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }

    private List<(string Action, string Result, string Detail)> Audit()
    {
        using var command = db.Connection.CreateCommand();
        command.CommandText = "SELECT action, result, detail FROM audit_events WHERE action LIKE 'agent.%' ORDER BY id;";
        using var rows = command.ExecuteReader();
        var list = new List<(string, string, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        }

        return list;
    }

    private EnrolledAgent Enrolled(X509Certificate2 certificate, string name = "agent-new")
    {
        var code = credentials.CreateEnrollment("env-dev", Admin);
        return credentials.Enroll(code.Code, CertificateFingerprints.Of(certificate), name, "1.0.0")!;
    }

    [Fact]
    public void DEC_94_an_enrollment_code_becomes_an_agent_with_the_key_the_agent_created()
    {
        using var certificate = Certificate("agent-new");
        var code = credentials.CreateEnrollment("env-dev", Admin);

        var agent = credentials.Enroll(code.Code.ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal), CertificateFingerprints.Of(certificate), " agent-new ", "1.0.0");

        Assert.NotNull(agent);
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){7}$", code.Code);
        Assert.Equal(db.Clock.Now.AddHours(24), code.ExpiresAt);
        Assert.Equal(("env-dev", "development", db.Clock.Now.AddDays(90)), (agent.EnvironmentId, agent.Environment, agent.ExpiresAt));
        Assert.Equal("agent-new", db.Scalar($"SELECT name FROM agents WHERE id = '{agent.AgentId}'"));
        Assert.Equal(CertificateFingerprints.Of(certificate), db.Scalar($"SELECT fingerprint FROM agent_credentials WHERE agent_id = '{agent.AgentId}'"));
        Assert.Equal("FAKE\\admin", db.Scalar($"SELECT issued_by_os_user FROM agent_credentials WHERE agent_id = '{agent.AgentId}'"));
        Assert.Equal(agent.AgentId, db.Scalar("SELECT agent_id FROM agent_enrollments WHERE used_at IS NOT NULL"));
        // The core keeps only the code's hash.
        Assert.Equal(0L, db.Scalar($"SELECT count(*) FROM agent_enrollments WHERE code_hash LIKE '%{code.Code[..4]}%' OR code_hash = '{code.Code}'"));
        Assert.Equal(["agent.enrollment_create", "agent.enroll"], Audit().Select(a => a.Action));
        Assert.DoesNotContain(Audit(), a => a.Detail.Contains(code.Code, StringComparison.Ordinal));
        Assert.Null(audit.FirstBroken());

        // The agent connects with its certificate.
        Assert.Equal(CoreMessage.BodyOneofCase.Welcome, db.Hub.Open(CertificateFingerprints.Of(certificate), SessionDatabase.Hello()).Replies[0].BodyCase);
    }

    [Fact]
    public void DEC_94_a_used_expired_or_unknown_code_and_a_taken_name_or_key_are_refused_and_audited()
    {
        using var first = Certificate("first");
        using var second = Certificate("second");
        var code = credentials.CreateEnrollment("env-dev", Admin);
        Assert.NotNull(credentials.Enroll(code.Code, CertificateFingerprints.Of(first), "first", "1.0.0"));

        Assert.Null(credentials.Enroll(code.Code, CertificateFingerprints.Of(second), "second", "1.0.0"));
        Assert.Null(credentials.Enroll("0000-0000-0000-0000-0000-0000-0000-0000", CertificateFingerprints.Of(second), "second", "1.0.0"));
        var name = credentials.CreateEnrollment("env-dev", Admin);
        Assert.Null(credentials.Enroll(name.Code, CertificateFingerprints.Of(second), "first", "1.0.0"));
        Assert.Null(credentials.Enroll(name.Code, CertificateFingerprints.Of(first), "other", "1.0.0"));
        Assert.Null(credentials.Enroll(name.Code, CertificateFingerprints.Of(second), "  ", "1.0.0"));
        Assert.Null(credentials.Enroll(name.Code, CertificateFingerprints.Of(second), "bad\nname", "1.0.0"));
        Assert.Null(credentials.Enroll(name.Code, CertificateFingerprints.Of(second), new string('x', 129), "1.0.0"));
        var expired = credentials.CreateEnrollment("env-dev", Admin);
        db.Clock.Now = db.Clock.Now.AddHours(24);
        Assert.Null(credentials.Enroll(expired.Code, CertificateFingerprints.Of(second), "second", "1.0.0"));

        var refusals = Audit().Where(a => a is ("agent.enroll", "denied", _)).Select(a => a.Detail).ToList();
        Assert.Equal(8, refusals.Count);
        foreach (var (detail, reason) in refusals.Zip(["code_used", "code_unknown", "name_taken", "key_in_use", "name_invalid", "name_invalid", "name_invalid", "code_expired"]))
        {
            Assert.Contains($"\"code\":\"{reason}\"", detail, StringComparison.Ordinal);
        }

        Assert.Throws<KeyNotFoundException>(() => credentials.CreateEnrollment("env-none", Admin));
        Assert.Equal(1L, db.Scalar("SELECT count(*) FROM agents WHERE name IN ('first', 'second', 'other')"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DEC_94_renewal_with_proof_of_possession_adds_a_credential_and_the_first_connection_with_it_retires_the_old_one(bool rsa)
    {
        using var current = Certificate("agent-new");
        var agent = Enrolled(current);
        db.Clock.Now = db.Clock.Now.AddDays(61);
        using var next = Certificate("agent-new-2", rsa);

        var expires = credentials.Renew(CertificateFingerprints.Of(current), next.RawData, Proof(next, agent.AgentId, CertificateFingerprints.Of(current)));

        Assert.Equal(db.Clock.Now.AddDays(90), expires);
        // Until the agent uses the new one, both are valid.
        Assert.Equal(2L, db.Scalar($"SELECT count(*) FROM agent_credentials WHERE agent_id = '{agent.AgentId}' AND revoked_at IS NULL"));
        Assert.Equal(CoreMessage.BodyOneofCase.Welcome, db.Hub.Open(CertificateFingerprints.Of(next), SessionDatabase.Hello()).Replies[0].BodyCase);
        Assert.NotNull(db.Scalar($"SELECT revoked_at FROM agent_credentials WHERE fingerprint = '{CertificateFingerprints.Of(current)}'"));
        Assert.Equal(RejectReason.CredentialRevoked, db.Hub.Open(CertificateFingerprints.Of(current), SessionDatabase.Hello()).Replies[0].Reject.Reason);
        Assert.Contains(Audit(), a => a is ("agent.credential_renew", "allowed", _));
    }

    [Fact]
    public void DEC_94_a_renewal_without_a_valid_current_credential_proof_or_certificate_is_refused()
    {
        using var current = Certificate("agent-new");
        using var other = Certificate("other");
        var agent = Enrolled(current);
        using var next = Certificate("next");
        var fingerprint = CertificateFingerprints.Of(current);

        Assert.Null(credentials.Renew(CertificateFingerprints.Of(other), next.RawData, Proof(next, agent.AgentId, CertificateFingerprints.Of(other))));
        Assert.Null(credentials.Renew(fingerprint, next.RawData, Proof(other, agent.AgentId, fingerprint)));
        Assert.Null(credentials.Renew(fingerprint, next.RawData, Proof(next, "another-agent", fingerprint)));
        Assert.Null(credentials.Renew(fingerprint, Encoding.UTF8.GetBytes("not a certificate"), [1, 2, 3]));
        Assert.Null(credentials.Renew(fingerprint, current.RawData, Proof(current, agent.AgentId, fingerprint)));
        db.Clock.Now = db.Clock.Now.AddDays(90);
        Assert.Null(credentials.Renew(fingerprint, next.RawData, Proof(next, agent.AgentId, fingerprint)));

        var codes = Audit().Where(a => a is ("agent.credential_renew", "denied", _)).Select(a => a.Detail).ToList();
        Assert.Equal(6, codes.Count);
        Assert.Contains("credential_invalid", codes[0], StringComparison.Ordinal);
        Assert.Contains("proof_invalid", codes[1], StringComparison.Ordinal);
        Assert.Contains("proof_invalid", codes[2], StringComparison.Ordinal);
        Assert.Contains("certificate_invalid", codes[3], StringComparison.Ordinal);
        Assert.Contains("key_in_use", codes[4], StringComparison.Ordinal);
        Assert.Contains("credential_invalid", codes[5], StringComparison.Ordinal);
        Assert.Equal(1L, db.Scalar($"SELECT count(*) FROM agent_credentials WHERE agent_id = '{agent.AgentId}'"));
    }

    [Fact]
    public void CA_012_1_a_revoked_agent_can_no_longer_connect()
    {
        using var certificate = Certificate("agent-new");
        var agent = Enrolled(certificate);

        Assert.True(credentials.Revoke(agent.AgentId, Admin));
        Assert.False(credentials.Revoke("no-such-agent", Admin));

        Assert.Equal(RejectReason.CredentialRevoked, db.Hub.Open(CertificateFingerprints.Of(certificate), SessionDatabase.Hello()).Replies[0].Reject.Reason);
        Assert.Contains(Audit(), a => a is ("agent.credential_revoke", "allowed", """{"credentials":1}"""));
    }

    [Fact]
    public void DEC_94_an_expired_credential_is_refused_like_a_revoked_one()
    {
        using var certificate = Certificate("agent-new");
        Enrolled(certificate);

        db.Clock.Now = db.Clock.Now.AddDays(90);

        Assert.Equal(RejectReason.CredentialRevoked, db.Hub.Open(CertificateFingerprints.Of(certificate), SessionDatabase.Hello()).Replies[0].Reject.Reason);
    }

    [Fact]
    public async Task DEC_94_credentials_and_another_component_on_the_same_connection_never_begin_transactions_at_once()
    {
        // The agent channel calls the credentials from many threads while the session hub uses the same connection.
        // Each takes the connection's one gate; with locks of their own, two transactions would start at once and
        // SQLite would refuse one (seen as an Unknown gRPC status in CI).
        var other = new AgentCredentials(db.Connection, audit, db.Clock);
        Assert.True(AutomatRpa.Core.Persistence.PlatformDatabase.Gate(db.Connection) == AutomatRpa.Core.Persistence.PlatformDatabase.Gate(db.Connection));

        var calls = Enumerable.Range(0, 200).Select(i => Task.Run(() => i % 2 == 0
            ? credentials.CreateEnrollment("env-dev", Admin).Code
            : other.EnvironmentIdByName("dev")));
        var results = await Task.WhenAll(calls);

        Assert.All(results, r => Assert.False(string.IsNullOrEmpty(r)));
        using var count = db.Connection.CreateCommand();
        count.CommandText = "SELECT count(*) FROM agent_enrollments;";
        Assert.Equal(100L, (long)count.ExecuteScalar()!);
    }
}
