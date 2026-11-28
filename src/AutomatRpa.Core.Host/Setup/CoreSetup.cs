using System.Security.Cryptography.X509Certificates;
using AutomatRpa.Abstractions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Identity;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Vault;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Setup;

/// <summary>What the administrator gives the initial setup.</summary>
/// <param name="InstallationName">The installation's name.</param>
/// <param name="Mode"><c>production</c>, <c>development</c> or <c>mixed</c> (RF-026).</param>
/// <param name="AdminUsername">The first administrator's login name.</param>
/// <param name="AdminDisplayName">The first administrator's name.</param>
/// <param name="AdminPassword">Secret: the first administrator's password.</param>
/// <param name="RecoveryPassphrase">Secret: protects the recovery key file (ADR-012).</param>
/// <param name="Certificate">The core's TLS certificate with its private key; the setup disposes it.</param>
public sealed record SetupInput(
    string InstallationName, string Mode, string AdminUsername, string AdminDisplayName, char[] AdminPassword, char[] RecoveryPassphrase, X509Certificate2 Certificate);

/// <summary>What the initial setup made.</summary>
/// <param name="Installation">The installation and its environments.</param>
/// <param name="AdminUserId">The first administrator.</param>
/// <param name="VaultId">The new vault.</param>
/// <param name="RecoveryKeyFile">The private recovery key, an encrypted PKCS#8 (ADR-012, decision 3).</param>
public sealed record SetupResult(Installation Installation, string AdminUserId, string VaultId, byte[] RecoveryKeyFile);

/// <summary>The initial setup of the installation (RF-018, UC-07), run by the core for the local CLI: the
/// installation and its mode (RF-026), the first administrator (RF-019), the TLS certificate (RNF-002) and the
/// vault with its protector and recovery key (ADR-012). The platform database is written last and in one
/// transaction: until it commits the installation is not set up, and a setup that stopped half way is run again
/// from the start, replacing the vault and the key the stopped one left (no secret can exist in them yet).</summary>
public sealed class CoreSetup(string dataDirectory, SqliteConnection connection, IAuditTrail trail, ICoreCertificateStore certificates, HostProtectorKeys protectors, TimeProvider clock)
{
    /// <summary>The name of the vault's first protector key: one per data folder (DEC-118).</summary>
    public string ProtectorKeyName { get; } = AutomatRpa.Abstractions.Keys.VaultKeyNames.Protector(dataDirectory);

    private readonly InstallationSetup installation = new(connection, trail, clock);
    private readonly LocalUsers users = new(connection, trail, clock);

    /// <summary>The promotion key and the pinned origins (ADR-010), for the local CLI.</summary>
    public PromotionAdministration Promotion => new(dataDirectory, connection, trail, Current, clock);

    /// <summary>The vault file of this installation.</summary>
    public string VaultPath => Path.Combine(dataDirectory, VaultStore.FileName);

    /// <summary>The installation, or null before the initial setup.</summary>
    public Installation? Current()
    {
        lock (PlatformDatabase.Gate(connection))
        {
            return installation.Current();
        }
    }

    /// <summary>Changes the installation's mode for the local CLI (RF-026, DEC-35, DEC-134): only to Mixed, which adds
    /// the missing environment, and <paramref name="administrator"/> becomes the Administrator of that environment,
    /// so it never starts without one. One transaction, with the audit records of both changes (CA-026.4).</summary>
    /// <param name="mode">The new mode.</param>
    /// <param name="administrator">The user name of an existing person.</param>
    /// <param name="actor">The operating-system user of the local CLI.</param>
    /// <returns>The installation in its new mode and the added environment.</returns>
    /// <exception cref="ArgumentException">A bad mode.</exception>
    /// <exception cref="KeyNotFoundException">No such user.</exception>
    /// <exception cref="InvalidOperationException">The change is refused.</exception>
    public (Installation Installation, InstallationEnvironment Added) ChangeMode(string mode, string administrator, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var user = (string.IsNullOrWhiteSpace(administrator) ? null : users.FindByUsername(administrator.Trim()))
                ?? throw new KeyNotFoundException("no user with that name: name the person who administers the added environment");
            var (changed, added) = installation.ChangeMode(mode, actor);
            var at = clock.GetUtcNow();
            var grant = new RoleGrants(connection).Create(user.Id, "administrator", added.Id, null, actor.Id ?? actor.Label, at);
            trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "role_grant.create", "role_grant", grant.Id, $"{user.Username}:administrator", added.Id,
                actor.Source, "allowed", null, new System.Text.Json.Nodes.JsonObject { ["user"] = user.Id, ["role"] = "administrator" }.ToJsonString()));
            tx.Commit();
            return (changed, added);
        }
    }

    /// <summary>The audit trail's retention in days, or null when it keeps every record (RF-020, DEC-135).</summary>
    /// <exception cref="InvalidOperationException">The installation is not set up.</exception>
    public int? AuditRetention()
    {
        lock (PlatformDatabase.Gate(connection))
        {
            var current = installation.Current() ?? throw new InvalidOperationException("the installation is not set up");
            return new ConfigValues(connection, clock).AuditRetentionDays(current.Id);
        }
    }

    /// <summary>Sets the audit trail's retention for the local CLI, audited with the previous and the new value
    /// (RF-020, DEC-135): only the server's administrator decides how long the trail keeps its evidence, never a
    /// role of the application.</summary>
    /// <param name="days">Days, at least 30, or null to keep every record.</param>
    /// <param name="actor">The operating-system user of the local CLI.</param>
    /// <exception cref="ArgumentException">Fewer than 30 days.</exception>
    /// <exception cref="InvalidOperationException">The installation is not set up.</exception>
    public void SetAuditRetention(int? days, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var current = installation.Current() ?? throw new InvalidOperationException("the installation is not set up");
            var values = new ConfigValues(connection, clock);
            var before = values.AuditRetentionDays(current.Id);
            values.SetAuditRetention(current.Id, days, actor.Label);
            trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "audit.retention_set", "installation", current.Id, current.Name, null, actor.Source, "allowed",
                null, new System.Text.Json.Nodes.JsonObject { ["before_days"] = before, ["days"] = days }.ToJsonString()));
            tx.Commit();
        }
    }

    /// <summary>Whether the requester of a promotion may approve it (RF-027, DEC-27).</summary>
    /// <exception cref="InvalidOperationException">The installation is not set up.</exception>
    public bool SelfApproval()
    {
        lock (PlatformDatabase.Gate(connection))
        {
            var current = installation.Current() ?? throw new InvalidOperationException("the installation is not set up");
            return new ConfigValues(connection, clock).SelfApprovalAllowed(current.Id);
        }
    }

    /// <summary>Allows or refuses self-approval of a promotion for the local CLI, audited with the previous and the
    /// new value (RF-027, DEC-27, DEC-53): only the server's administrator decides it, never a role of the
    /// application.</summary>
    /// <exception cref="InvalidOperationException">The installation is not set up.</exception>
    public void SetSelfApproval(bool allowed, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var current = installation.Current() ?? throw new InvalidOperationException("the installation is not set up");
            var values = new ConfigValues(connection, clock);
            var before = values.SelfApprovalAllowed(current.Id);
            values.SetSelfApproval(current.Id, allowed, actor.Label);
            trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "promotion.self_approval_set", "installation", current.Id, current.Name, null, actor.Source,
                "allowed", null, new System.Text.Json.Nodes.JsonObject { ["before"] = before, ["allowed"] = allowed }.ToJsonString()));
            tx.Commit();
        }
    }

    /// <summary>The Active Directory people log in with, or null (DEC-36, DEC-137).</summary>
    /// <exception cref="InvalidOperationException">The installation is not set up.</exception>
    public DirectorySettings? Directory()
    {
        lock (PlatformDatabase.Gate(connection))
        {
            var current = installation.Current() ?? throw new InvalidOperationException("the installation is not set up");
            return new ConfigValues(connection, clock).Directory(current.Id);
        }
    }

    /// <summary>Sets or removes the directory for the local CLI, audited as <c>directory.set</c> with the previous
    /// and the new settings (RF-019, RF-020, DEC-137). The settings hold no credential.</summary>
    /// <exception cref="ArgumentException">The settings are not valid.</exception>
    /// <exception cref="InvalidOperationException">The installation is not set up.</exception>
    public void SetDirectory(DirectorySettings? settings, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var current = installation.Current() ?? throw new InvalidOperationException("the installation is not set up");
            var values = new ConfigValues(connection, clock);
            var before = values.Directory(current.Id);
            values.SetDirectory(current.Id, settings, actor.Label);
            static System.Text.Json.Nodes.JsonNode? Json(DirectorySettings? d) => d is null ? null : new System.Text.Json.Nodes.JsonObject
            {
                ["hosts"] = new System.Text.Json.Nodes.JsonArray([.. d.Hosts.Select(h => (System.Text.Json.Nodes.JsonNode)h)]),
                ["port"] = d.Port,
                ["baseDn"] = d.BaseDn,
                ["domain"] = d.Domain,
            };
            trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "directory.set", "installation", current.Id, current.Name, null, actor.Source, "allowed",
                null, new System.Text.Json.Nodes.JsonObject { ["before"] = Json(before), ["after"] = Json(settings) }.ToJsonString()));
            tx.Commit();
        }
    }

    /// <summary>The fingerprint of the stored TLS key, or null when no certificate is stored.</summary>
    public string? TlsKeyFingerprint()
    {
        using var certificate = certificates.LoadPublic();
        return certificate is null ? null : CertificateFingerprints.Of(certificate);
    }

    /// <summary>Why <paramref name="input"/> cannot be used, or null. Checked before anything is created.</summary>
    public static string? Problem(SetupInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return !InstallationSetup.Modes.Contains(input.Mode, StringComparer.Ordinal) ? "the mode is production, development or mixed"
            : string.IsNullOrWhiteSpace(input.InstallationName) || input.InstallationName.Length > 100 ? "the installation name has 1 to 100 characters"
            : PasswordHasher.Problem(input.AdminPassword) is { } password ? password
            : input.RecoveryPassphrase.Length < RecoveryKey.MinimumPassphraseLength ? $"the recovery passphrase needs at least {RecoveryKey.MinimumPassphraseLength} characters"
            : input.RecoveryPassphrase.AsSpan().SequenceEqual(input.AdminPassword) ? "the recovery passphrase must differ from the administrator's password"
            : null;
    }

    /// <summary>Runs the initial setup.</summary>
    /// <exception cref="ArgumentException">A value of <paramref name="input"/> is wrong.</exception>
    /// <exception cref="InvalidOperationException">The installation is already set up.</exception>
    public SetupResult Run(SetupInput input, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(actor);
        using var certificate = input.Certificate;
        if (Problem(input) is { } problem)
        {
            throw new ArgumentException(problem, nameof(input));
        }

        // The slow part (an RSA-3072 key and 600 000 PBKDF2 iterations) runs before the database lock, so the
        // status stays answerable meanwhile.
        var recovery = RecoveryKey.Create(input.RecoveryPassphrase);
        lock (PlatformDatabase.Gate(connection))
        {
            if (installation.Current() is not null)
            {
                throw new InvalidOperationException("the installation is already set up");
            }

            // What a stopped setup left holds no secret yet, since nothing writes one before the installation is
            // recorded. A vault that holds any is never deleted: it belongs to an installation whose platform
            // database is missing, and only the restore path of ADR-012 may take it.
            if (SecretValues() is > 0)
            {
                throw new InvalidOperationException(
                    $"a vault with secrets exists at {VaultPath} but the platform database has no installation: restore the backup of this installation instead of a new setup (ADR-012)");
            }

            File.Delete(VaultPath);
            File.Delete(VaultPath + "-wal");
            File.Delete(VaultPath + "-shm");
            // On Windows the key the installer prepared for the core's account is used (DEC-118); one a stopped
            // setup left protects nothing yet and is used again. The Linux development key is made anew.
            if (!OperatingSystem.IsWindows())
            {
                protectors.Delete(HostProtectorKeys.DevelopmentKind, ProtectorKeyName);
            }

            var protector = protectors.Create(ProtectorKeyName);
            var vaultId = VaultStore.Create(VaultPath, protector, recovery.PublicKey, clock);
            certificates.Save(certificate);

            using var tx = PlatformDatabase.BeginShared(connection);
            var created = installation.Initialize(input.InstallationName, input.Mode, actor);
            var admin = users.CreateFirstAdministrator(input.AdminUsername, input.AdminDisplayName, input.AdminPassword, [.. created.Environments.Select(e => e.Id)], actor);
            trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "tls.set_certificate", "installation", created.Id, created.Name, null, actor.Source, "allowed", null,
                new System.Text.Json.Nodes.JsonObject { ["key_fingerprint"] = CertificateFingerprints.Of(certificate), ["not_after"] = certificate.NotAfter.ToUniversalTime().ToString("O") }.ToJsonString()));
            trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "vault.create", "vault", vaultId, null, null, actor.Source, "allowed", null,
                new System.Text.Json.Nodes.JsonObject { ["protector_kind"] = protector.Kind }.ToJsonString()));
            tx.Commit();
            return new SetupResult(created, admin, vaultId, recovery.EncryptedPrivateKey);
        }
    }

    /// <summary>How many secret values the vault file at <see cref="VaultPath"/> holds, or null when there is no
    /// file. A file that does not open as a vault counts as holding secrets: it is never deleted.</summary>
    private long? SecretValues()
    {
        if (!File.Exists(VaultPath))
        {
            return null;
        }

        try
        {
            using var vault = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = VaultPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            vault.Open();
            using var command = vault.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM secret_values;";
            return (long)command.ExecuteScalar()!;
        }
        catch (SqliteException)
        {
            return long.MaxValue;
        }
    }

    /// <summary>Replaces the TLS certificate after the setup. The core serves it after its next start.</summary>
    /// <exception cref="InvalidOperationException">The installation is not set up yet.</exception>
    public void ReplaceCertificate(X509Certificate2 certificate, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(actor);
        lock (PlatformDatabase.Gate(connection))
        {
            var current = installation.Current() ?? throw new InvalidOperationException("the installation is not set up yet");
            certificates.Save(certificate);
            using var tx = PlatformDatabase.BeginShared(connection);
            trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "tls.set_certificate", "installation", current.Id, current.Name, null, actor.Source, "allowed", null,
                new System.Text.Json.Nodes.JsonObject { ["key_fingerprint"] = CertificateFingerprints.Of(certificate), ["not_after"] = certificate.NotAfter.ToUniversalTime().ToString("O") }.ToJsonString()));
            tx.Commit();
        }
    }
}
