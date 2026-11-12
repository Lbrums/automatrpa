using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Keys;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Scheduling.Agents;

/// <summary>Settings of agent credentials (DEC-94).</summary>
public sealed record AgentCredentialOptions
{
    /// <summary>How long a credential lasts, default 90 days. An expired one is refused like a revoked one (DEC-92).</summary>
    public TimeSpan Validity { get; init; } = TimeSpan.FromDays(90);

    /// <summary>How long an enrollment code can be used, default 24 hours.</summary>
    public TimeSpan EnrollmentValidity { get; init; } = TimeSpan.FromHours(24);
}

/// <summary>A new enrollment code. The code is shown once and never stored: the core keeps its hash.</summary>
/// <param name="Code">The code, 32 characters of Crockford base32 in groups of four (160 random bits).</param>
/// <param name="ExpiresAt">Until when it can be used.</param>
public sealed record EnrollmentCode(string Code, DateTimeOffset ExpiresAt);

/// <summary>An agent created by an enrollment.</summary>
/// <param name="AgentId">The new agent.</param>
/// <param name="EnvironmentId">Its environment, the one the code was made for.</param>
/// <param name="Environment">The environment's kind, production or development.</param>
/// <param name="ExpiresAt">When its credential expires.</param>
public sealed record EnrolledAgent(string AgentId, string EnvironmentId, string Environment, DateTimeOffset ExpiresAt);

/// <summary>Agent credentials, owned by the queue and schedule module (DEC-94, RF-012, T-01; Data model,
/// <c>agents</c>, <c>agent_credentials</c>, <c>agent_enrollments</c>):
/// <list type="bullet">
/// <item>a one-time enrollment code, made by the local CLI, kept only as a hash;</item>
/// <item>the enrollment itself: the code becomes an agent and the fingerprint of a key the agent created on its own
/// server;</item>
/// <item>renewal on an authenticated connection, with a new key and its proof of possession;</item>
/// <item>revocation, which refuses the next connection (CA-012.1) and which the channel applies to the open one.</item>
/// </list>
/// Every change and every refusal is audited, never with a code or a key.</summary>
public sealed class AgentCredentials(SqliteConnection connection, IAuditTrail audit, TimeProvider clock, AgentCredentialOptions? options = null)
{
    /// <summary>The prefix of what the new key signs when renewing (DEC-94).</summary>
    public const string RenewalContext = RenewalProof.Context;

    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int MaxNameLength = 128;

    private readonly AgentCredentialOptions settings = options ?? new AgentCredentialOptions();

    // The agent channel calls these from many threads, and the session hub uses the same connection.
    private readonly Lock gate = PlatformDatabase.Gate(connection);

    /// <summary>The bytes the new key signs to prove it holds the key (<see cref="RenewalProof.Data"/>).</summary>
    public static byte[] RenewalProofData(string agentId, string currentFingerprint) => RenewalProof.Data(agentId, currentFingerprint);

    /// <summary>Creates a one-time enrollment code for <paramref name="environmentId"/>.</summary>
    /// <exception cref="KeyNotFoundException">No such environment.</exception>
    public EnrollmentCode CreateEnrollment(string environmentId, AuditActor actor)
    {
        lock (gate)
        {
            return CreateEnrollmentLocked(environmentId, actor);
        }
    }

    private EnrollmentCode CreateEnrollmentLocked(string environmentId, AuditActor actor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentNullException.ThrowIfNull(actor);
        var now = clock.GetUtcNow();
        var expires = now + settings.EnrollmentValidity;
        var code = NewCode();
        using var tx = PlatformDatabase.BeginShared(connection);
        if (Scalar(tx, "SELECT 1 FROM environments WHERE id = @id;", ("@id", environmentId)) is null)
        {
            throw new KeyNotFoundException($"no environment '{environmentId}'");
        }

        Execute(tx, """
            INSERT INTO agent_enrollments (code_hash, environment_id, created_by_os_user, created_at, expires_at)
            VALUES (@hash, @environment, @by, @now, @expires);
            """, ("@hash", Hash(code)), ("@environment", environmentId), ("@by", actor.Label), ("@now", now.ToUnixTimeMilliseconds()),
            ("@expires", expires.ToUnixTimeMilliseconds()));
        Audit(actor, "agent.enrollment_create", "agent_enrollment", null, null, environmentId, "allowed",
            new JsonObject { ["expires_at"] = expires.ToUnixTimeMilliseconds() });
        tx.Commit();
        return new EnrollmentCode(code, expires);
    }

    /// <summary>The id of the environment named <paramref name="name"/>, the name an administrator types.</summary>
    /// <returns>Null when there is no such environment.</returns>
    public string? EnvironmentIdByName(string name)
    {
        lock (gate)
        {
            return EnvironmentIdByNameLocked(name);
        }
    }

    private string? EnvironmentIdByNameLocked(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        using var tx = PlatformDatabase.BeginShared(connection);
        var id = Scalar(tx, "SELECT id FROM environments WHERE name = @name;", ("@name", name)) as string;
        tx.Commit();
        return id;
    }

    /// <summary>Enrolls an agent: the code becomes a new agent of the code's environment, with
    /// <paramref name="fingerprint"/> as its credential, and the code is used up, all in one transaction (DEC-94,
    /// rule 3).</summary>
    /// <param name="code">The code the administrator gave the agent.</param>
    /// <param name="fingerprint">The fingerprint of the client certificate the transport authenticated.</param>
    /// <param name="name">The agent's name in its environment.</param>
    /// <param name="agentVersion">The agent's version, recorded on the agent.</param>
    /// <returns>The new agent, or null when the code is unknown, used or expired, the name is taken or the key is
    /// already a credential. The caller answers all of them alike; the audit record says which.</returns>
    public EnrolledAgent? Enroll(string code, string fingerprint, string name, string agentVersion)
    {
        lock (gate)
        {
            return EnrollLocked(code, fingerprint, name, agentVersion);
        }
    }

    private EnrolledAgent? EnrollLocked(string code, string fingerprint, string name, string agentVersion)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        var now = clock.GetUtcNow();
        var at = now.ToUnixTimeMilliseconds();
        using var tx = PlatformDatabase.BeginShared(connection);
        string? environmentId = null;
        string? refusal = null;
        using (var command = Command(tx, "SELECT environment_id, expires_at, used_at FROM agent_enrollments WHERE code_hash = @hash;", ("@hash", Hash(Normalize(code)))))
        using (var row = command.ExecuteReader())
        {
            if (!row.Read())
            {
                refusal = "code_unknown";
            }
            else if (!row.IsDBNull(2))
            {
                refusal = "code_used";
            }
            else if (row.GetInt64(1) <= at)
            {
                refusal = "code_expired";
            }
            else
            {
                environmentId = row.GetString(0);
            }
        }

        name = name?.Trim() ?? string.Empty;
        if (refusal is null && (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl)))
        {
            refusal = "name_invalid";
        }
        else if (refusal is null && Scalar(tx, "SELECT 1 FROM agents WHERE environment_id = @environment AND name = @name;", ("@environment", environmentId), ("@name", name)) is not null)
        {
            refusal = "name_taken";
        }
        else if (refusal is null && Scalar(tx, "SELECT 1 FROM agent_credentials WHERE fingerprint = @fingerprint;", ("@fingerprint", fingerprint)) is not null)
        {
            refusal = "key_in_use";
        }

        var agent = AuditActor.Core with { Kind = "agent", Label = name.Length is > 0 and <= MaxNameLength ? name : "unknown", Source = "agent" };
        if (refusal is not null)
        {
            Audit(agent, "agent.enroll", "agent", null, null, environmentId, "denied", new JsonObject { ["code"] = refusal, ["fingerprint"] = fingerprint });
            tx.Commit();
            return null;
        }

        var agentId = Guid.CreateVersion7(now).ToString();
        var expires = now + settings.Validity;
        Execute(tx, "INSERT INTO agents (id, environment_id, name, version, created_at) VALUES (@id, @environment, @name, @version, @now);",
            ("@id", agentId), ("@environment", environmentId), ("@name", name), ("@version", agentVersion), ("@now", at));
        Execute(tx, """
            INSERT INTO agent_credentials (id, agent_id, fingerprint, issued_by_os_user, issued_at, expires_at)
            VALUES (@id, @agent, @fingerprint, (SELECT created_by_os_user FROM agent_enrollments WHERE code_hash = @hash), @now, @expires);
            UPDATE agent_enrollments SET used_at = @now, agent_id = @agent WHERE code_hash = @hash;
            """, ("@id", Guid.CreateVersion7(now).ToString()), ("@agent", agentId), ("@fingerprint", fingerprint), ("@hash", Hash(Normalize(code))),
            ("@now", at), ("@expires", expires.ToUnixTimeMilliseconds()));
        var kind = (string)Scalar(tx, "SELECT kind FROM environments WHERE id = @id;", ("@id", environmentId))!;
        Audit(agent with { Id = agentId }, "agent.enroll", "agent", agentId, name, environmentId, "allowed",
            new JsonObject { ["fingerprint"] = fingerprint, ["expires_at"] = expires.ToUnixTimeMilliseconds() });
        tx.Commit();
        return new EnrolledAgent(agentId, environmentId!, kind, expires);
    }

    /// <summary>Renews the credential of the agent whose current credential is <paramref name="currentFingerprint"/>
    /// (DEC-94, rule 5): the new key's certificate and its signature over <see cref="RenewalProofData"/> become a
    /// new credential with a new validity. The current one stays valid until the agent first connects with the new
    /// one.</summary>
    /// <param name="currentFingerprint">The fingerprint of the client certificate the transport authenticated.</param>
    /// <param name="certificate">The DER of a self-signed certificate of the new key.</param>
    /// <param name="proof">The new key's signature: ECDSA P-256 with SHA-256 (IEEE P1363 format) or RSA-PSS with
    /// SHA-256.</param>
    /// <returns>The new credential's expiry, or null when refused (unknown, revoked or expired current credential;
    /// unreadable certificate; wrong proof; key already in use).</returns>
    public DateTimeOffset? Renew(string currentFingerprint, byte[] certificate, byte[] proof)
    {
        lock (gate)
        {
            return RenewLocked(currentFingerprint, certificate, proof);
        }
    }

    private DateTimeOffset? RenewLocked(string currentFingerprint, byte[] certificate, byte[] proof)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentFingerprint);
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(proof);
        var now = clock.GetUtcNow();
        var at = now.ToUnixTimeMilliseconds();
        using var tx = PlatformDatabase.BeginShared(connection);
        string? agentId = null;
        string? name = null;
        string? environmentId = null;
        string? issuedBy = null;
        using (var command = Command(tx, """
            SELECT a.id, a.name, a.environment_id, c.issued_by_os_user FROM agent_credentials c JOIN agents a ON a.id = c.agent_id
            WHERE c.fingerprint = @fingerprint AND c.revoked_at IS NULL AND c.expires_at > @now;
            """, ("@fingerprint", currentFingerprint), ("@now", at)))
        using (var row = command.ExecuteReader())
        {
            if (row.Read())
            {
                (agentId, name, environmentId, issuedBy) = (row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3));
            }
        }

        var newFingerprint = Fingerprint(certificate);
        var refusal = agentId is null ? "credential_invalid"
            : newFingerprint is null ? "certificate_invalid"
            : !ProofHolds(certificate, RenewalProofData(agentId, currentFingerprint), proof) ? "proof_invalid"
            : Scalar(tx, "SELECT 1 FROM agent_credentials WHERE fingerprint = @fingerprint;", ("@fingerprint", newFingerprint)) is not null ? "key_in_use"
            : null;
        var actor = AuditActor.Core with { Kind = "agent", Id = agentId, Label = name ?? "unknown", Source = "agent" };
        if (refusal is not null)
        {
            Audit(actor, "agent.credential_renew", "agent", agentId, name, environmentId, "denied", new JsonObject { ["code"] = refusal });
            tx.Commit();
            return null;
        }

        var expires = now + settings.Validity;
        Execute(tx, """
            INSERT INTO agent_credentials (id, agent_id, fingerprint, issued_by_os_user, issued_at, expires_at)
            VALUES (@id, @agent, @fingerprint, @by, @now, @expires);
            """, ("@id", Guid.CreateVersion7(now).ToString()), ("@agent", agentId), ("@fingerprint", newFingerprint), ("@by", issuedBy),
            ("@now", at), ("@expires", expires.ToUnixTimeMilliseconds()));
        Audit(actor, "agent.credential_renew", "agent", agentId, name, environmentId, "allowed",
            new JsonObject { ["fingerprint"] = newFingerprint, ["previous"] = currentFingerprint, ["expires_at"] = expires.ToUnixTimeMilliseconds() });
        tx.Commit();
        return expires;
    }

    /// <summary>The agent of a certificate fingerprint and its environment, when the credential is in force: not
    /// revoked and not expired (T-01, CA-012.1). For the calls outside a session, such as the step type files.</summary>
    /// <returns>Null when no credential in force has this fingerprint.</returns>
    public (string AgentId, string EnvironmentId)? Authenticate(string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        lock (gate)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT a.id, a.environment_id FROM agent_credentials c JOIN agents a ON a.id = c.agent_id
                WHERE c.fingerprint = @fingerprint AND c.revoked_at IS NULL AND c.expires_at > @now;
                """;
            command.Parameters.AddWithValue("@fingerprint", fingerprint);
            command.Parameters.AddWithValue("@now", clock.GetUtcNow().ToUnixTimeMilliseconds());
            using var reader = command.ExecuteReader();
            return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : null;
        }
    }

    /// <summary>Revokes every credential of <paramref name="agentId"/> still in force (CA-012.1). The channel ends the
    /// agent's open session.</summary>
    /// <returns>False when the agent does not exist.</returns>
    public bool Revoke(string agentId, AuditActor actor)
    {
        lock (gate)
        {
            return RevokeLocked(agentId, actor);
        }
    }

    private bool RevokeLocked(string agentId, AuditActor actor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(actor);
        using var tx = PlatformDatabase.BeginShared(connection);
        if (Scalar(tx, "SELECT name FROM agents WHERE id = @id;", ("@id", agentId)) is not string name)
        {
            return false;
        }

        var environmentId = (string?)Scalar(tx, "SELECT environment_id FROM agents WHERE id = @id;", ("@id", agentId));
        using var command = Command(tx, "UPDATE agent_credentials SET revoked_at = @now WHERE agent_id = @id AND revoked_at IS NULL;",
            ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@id", agentId));
        var revoked = command.ExecuteNonQuery();
        Audit(actor, "agent.credential_revoke", "agent", agentId, name, environmentId, "allowed", new JsonObject { ["credentials"] = revoked });
        tx.Commit();
        return true;
    }

    /// <summary>Puts the agent in drain, or takes it out (RF-012, CA-012.5): a draining agent gets no new step,
    /// finishes the ones it runs and keeps its session, so it can then be updated or stopped without losing runs.
    /// The change and its audit record commit together (RF-020).</summary>
    /// <returns>False when the agent does not exist.</returns>
    public bool SetDraining(string agentId, bool draining, AuditActor actor)
    {
        lock (gate)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
            ArgumentNullException.ThrowIfNull(actor);
            using var tx = PlatformDatabase.BeginShared(connection);
            if (Scalar(tx, "SELECT name FROM agents WHERE id = @id;", ("@id", agentId)) is not string name)
            {
                return false;
            }

            var environmentId = (string?)Scalar(tx, "SELECT environment_id FROM agents WHERE id = @id;", ("@id", agentId));
            using (var command = Command(tx, """
                UPDATE agents SET resource_version = resource_version + 1, draining = @draining WHERE id = @id AND draining <> @draining;
                """, ("@draining", draining ? 1L : 0L), ("@id", agentId)))
            {
                var changed = command.ExecuteNonQuery() == 1;
                Audit(actor, draining ? "agent.drain" : "agent.undrain", "agent", agentId, name, environmentId, "allowed", new JsonObject { ["changed"] = changed });
            }

            tx.Commit();
            return true;
        }
    }

    /// <summary>When an agent connects with a renewed credential, the credentials issued before it are revoked
    /// (DEC-94, rule 5). Runs in the caller's shared transaction.</summary>
    /// <returns>How many credentials were revoked.</returns>
    internal static int RetirePredecessors(SqliteConnection connection, SqliteTransaction tx, string agentId, string fingerprint, long now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE agent_credentials SET revoked_at = @now
            WHERE agent_id = @agent AND revoked_at IS NULL AND fingerprint <> @fingerprint
              AND issued_at <= (SELECT issued_at FROM agent_credentials WHERE fingerprint = @fingerprint);
            """;
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@agent", agentId);
        command.Parameters.AddWithValue("@fingerprint", fingerprint);
        return command.ExecuteNonQuery();
    }

    /// <summary>The code as typed: groups and case do not matter.</summary>
    internal static string Normalize(string code) => new([.. code.Where(c => c != '-' && !char.IsWhiteSpace(c)).Select(char.ToUpperInvariant)]);

    private static string NewCode()
    {
        Span<byte> random = stackalloc byte[20];
        RandomNumberGenerator.Fill(random);
        var text = new StringBuilder(39);
        var bits = 0;
        var buffer = 0;
        foreach (var b in random)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                if (text.Length % 5 == 4)
                {
                    text.Append('-');
                }

                text.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        return text.ToString();
    }

    private static string Hash(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(code))));

    private static string? Fingerprint(byte[] der)
    {
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(der);
            return CertificateFingerprints.Of(certificate);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static bool ProofHolds(byte[] der, byte[] data, byte[] proof)
    {
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(der);
            if (certificate.GetECDsaPublicKey() is { } ecdsa)
            {
                using (ecdsa)
                {
                    return ecdsa.VerifyData(data, proof, HashAlgorithmName.SHA256);
                }
            }

            if (certificate.GetRSAPublicKey() is { } rsa)
            {
                using (rsa)
                {
                    return rsa.VerifyData(data, proof, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
                }
            }

            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private void Audit(AuditActor actor, string action, string targetKind, string? targetId, string? targetLabel, string? environmentId, string result, JsonObject detail) =>
        audit.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, action, targetKind, targetId, targetLabel, environmentId, actor.Source, result, null,
            detail.ToJsonString()));

    private SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private void Execute(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        command.ExecuteNonQuery();
    }

    private object? Scalar(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }
}
