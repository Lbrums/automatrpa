using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Vault;

/// <summary>A protector of the master key as the vault records it (ADR-012, decision 2): where its RSA key lives
/// and its public key.</summary>
/// <param name="Kind">Key storage: <c>cng</c>, <c>tpm</c>, <c>hsm</c>, or a kind used only by tests.</param>
/// <param name="KeyName">Name of the key in that storage.</param>
/// <param name="PublicKey">SubjectPublicKeyInfo (DER).</param>
public sealed record ProtectorKey(string Kind, string KeyName, byte[] PublicKey);

/// <summary>Opens the private RSA key of a protector (ADR-012, decision 2). On Windows it is a non-exportable CNG
/// machine key that only the core's service account and SYSTEM may use; the implementation lives in the platform
/// module (AP-08).</summary>
public interface IProtectorKeys
{
    /// <summary>The private key, or null when this process cannot use it (missing key, access denied). The
    /// caller disposes it.</summary>
    RSA? Open(string kind, string keyName);
}

/// <summary>Which secret a value belongs to. All three are bound to the stored blobs: a value moved to another
/// secret, environment or kind no longer opens (ADR-012, decision 1).</summary>
/// <param name="SecretId">Id of the secret (<c>secrets.id</c>), or a vault-internal id such as a person's second
/// factor.</param>
/// <param name="EnvironmentId">Environment of the secret.</param>
/// <param name="Kind">Type of the secret (<c>secrets.type</c>), or <c>second_factor</c>.</param>
public sealed record SecretRef(string SecretId, string EnvironmentId, string Kind);

/// <summary>What a backup carries to recover the vault's active master key (CA-018.4): the ids that the recovered key
/// must start with and the recovery copy, the key wrapped with the recovery public key (RSA-OAEP, SHA-256).</summary>
public sealed record VaultRecoveryInfo(string VaultId, string MasterKeyId, byte[] RecoveryCopy);

/// <summary>Settings of an open vault.</summary>
public sealed record VaultOptions
{
    /// <summary>How long a retired master key stays in memory after a rotation, for the reads that began before
    /// it committed (ADR-012, decision 4).</summary>
    public TimeSpan RetiredKeyGrace { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>The vault store <c>vault.db</c>, format <c>arp-vault/1</c> (ADR-012; schema
/// <c>docs/architecture/schema/vault.sql</c>). Values are encrypted under a data key per secret version, data
/// keys under the master key, and the master key under each protector and the recovery key. The value is
/// decrypted only for delivery to an attempt and never returned by any interface (RF-011, CA-011.1). Safe for
/// concurrent use: each operation takes its own connection, writes of the process go one at a time, and a rotation does not stop reads (CA-011.5).</summary>
public sealed class VaultStore : IDisposable
{
    /// <summary>The schema version this code reads and writes.</summary>
    public const int SchemaVersion = 1;

    /// <summary>The file name of the vault store.</summary>
    public const string FileName = "vault.db";

    private static readonly Lazy<string> Schema = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AutomatRpa.Core.Vault.vault.sql")
            ?? throw new InvalidOperationException("embedded vault schema not found");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    private readonly string path;
    private readonly string vaultId;
    private readonly TimeProvider clock;
    private readonly VaultOptions options;
    private readonly Lock gate = new();

    // Writes of this process one at a time: a value written during a rotation would otherwise be wrapped with the
    // key the rotation is retiring.
    private readonly Lock writes = new();
    private readonly Dictionary<string, byte[]> keys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> retiredUntil = new(StringComparer.Ordinal);
    private string activeKeyId;
    private bool disposed;

    private VaultStore(string path, string vaultId, string activeKeyId, byte[] activeKey, TimeProvider clock, VaultOptions options)
    {
        this.path = path;
        this.vaultId = vaultId;
        this.activeKeyId = activeKeyId;
        this.clock = clock;
        this.options = options;
        keys[activeKeyId] = activeKey;
    }

    /// <summary>Called inside a rotation's transaction just before it commits. Test builds use it to stop the
    /// process at that point (fault injection, Q-TS.4); null in the product.</summary>
    internal Action? BeforeRotationCommit { get; set; }

    /// <summary>Creates the vault with a first master key, wrapped for <paramref name="protector"/> and for the
    /// recovery key. Needs only public keys: the administrator's setup runs it without opening the master key
    /// (ADR-012, decisions 2 and 3).</summary>
    /// <returns>The vault id.</returns>
    /// <exception cref="InvalidOperationException">A vault already exists at <paramref name="path"/>.</exception>
    public static string Create(string path, ProtectorKey protector, ReadOnlySpan<byte> recoveryPublicKey, TimeProvider clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(clock);
        if (File.Exists(path))
        {
            throw new InvalidOperationException($"a vault already exists at {path}");
        }

        var now = clock.GetUtcNow();
        var vaultId = Guid.CreateVersion7(now).ToString();
        var masterKeyId = Guid.CreateVersion7(now).ToString();
        var recoveryKeyId = Guid.CreateVersion7(now).ToString();
        var protectorId = Guid.CreateVersion7(now).ToString();
        var masterKey = VaultEnvelope.NewKey();
        try
        {
            var toProtector = VaultEnvelope.Wrap(protector.PublicKey, vaultId, masterKeyId, masterKey);
            var toRecovery = VaultEnvelope.Wrap(recoveryPublicKey, vaultId, masterKeyId, masterKey);
            using var connection = Connect(path, SqliteOpenMode.ReadWriteCreate);
            Execute(connection, null, "PRAGMA journal_mode = WAL;");
            using var tx = connection.BeginTransaction();
            Execute(connection, tx, Schema.Value);
            Execute(connection, tx, string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {SchemaVersion};"));
            var at = now.ToUnixTimeMilliseconds();
            Execute(connection, tx, "INSERT INTO vault (singleton, id, format, created_at) VALUES (1, @id, @format, @at);",
                ("@id", vaultId), ("@format", VaultEnvelope.Format), ("@at", at));
            Execute(connection, tx, "INSERT INTO recovery_keys (id, public_key, state, created_at) VALUES (@id, @key, 'active', @at);",
                ("@id", recoveryKeyId), ("@key", recoveryPublicKey.ToArray()), ("@at", at));
            Execute(connection, tx, """
                INSERT INTO master_keys (id, state, recovery_key_id, recovery_copy, created_at) VALUES (@id, 'active', @recovery, @copy, @at);
                """, ("@id", masterKeyId), ("@recovery", recoveryKeyId), ("@copy", toRecovery), ("@at", at));
            InsertProtector(connection, tx, protectorId, protector, "active", at);
            Execute(connection, tx, "INSERT INTO master_key_wraps (master_key_id, protector_id, wrapped) VALUES (@key, @protector, @wrapped);",
                ("@key", masterKeyId), ("@protector", protectorId), ("@wrapped", toProtector));
            tx.Commit();
            return vaultId;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
        }
    }

    /// <summary>Opens the vault: unwraps the active master key with the first active protector whose private key
    /// this process can use (ADR-012, decision 2).</summary>
    /// <exception cref="VaultException">No active protector opens the master key here.</exception>
    public static VaultStore Open(string path, IProtectorKeys protectorKeys, TimeProvider clock, VaultOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(protectorKeys);
        ArgumentNullException.ThrowIfNull(clock);
        if (!File.Exists(path))
        {
            throw new VaultException($"no vault at {path}");
        }

        using var connection = Connect(path, SqliteOpenMode.ReadWrite);
        CheckVersion(connection);
        var vaultId = (string)Scalar(connection, null, "SELECT id FROM vault;")!;
        using var command = Command(connection, null, """
            SELECT m.id, p.kind, p.key_name, w.wrapped FROM master_keys m
            JOIN master_key_wraps w ON w.master_key_id = m.id
            JOIN protectors p ON p.id = w.protector_id AND p.state = 'active'
            WHERE m.state = 'active' ORDER BY p.activated_at DESC, p.id;
            """);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var (masterKeyId, kind, keyName) = (rows.GetString(0), rows.GetString(1), rows.GetString(2));
            using var rsa = protectorKeys.Open(kind, keyName);
            if (rsa is null)
            {
                continue;
            }

            var masterKey = VaultEnvelope.Unwrap(rsa, (byte[])rows[3], vaultId, masterKeyId);
            return new VaultStore(path, vaultId, masterKeyId, masterKey, clock, options ?? new VaultOptions());
        }

        throw new VaultException("no active protector of this vault can be used by this process");
    }

    /// <summary>Registers a protector whose key the administrator created, with its public key only. The core
    /// wraps the master key for it with <see cref="ActivatePendingProtectors"/> (ADR-012, decision 5).</summary>
    public static void AddPendingProtector(string path, ProtectorKey protector, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(clock);
        using var connection = Connect(path, SqliteOpenMode.ReadWrite);
        CheckVersion(connection);
        using var tx = connection.BeginTransaction();
        var now = clock.GetUtcNow();
        InsertProtector(connection, tx, Guid.CreateVersion7(now).ToString(), protector, "pending", now.ToUnixTimeMilliseconds());
        tx.Commit();
    }

    /// <summary>Restores the vault on a server where none of its protectors exist (CA-018.4; ADR-012, decision 6):
    /// opens the active master key from its recovery copy, wraps it for <paramref name="protector"/>, and retires
    /// every other protector. Runs in the administrator's CLI with the recovery key; the core then opens the
    /// vault normally.</summary>
    /// <returns>The protectors retired, whose keys the caller may delete where they exist.</returns>
    /// <exception cref="VaultException">The recovery key does not open this vault's master key.</exception>
    public static IReadOnlyList<ProtectorKey> Restore(string path, RSA recoveryPrivateKey, ProtectorKey protector, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(recoveryPrivateKey);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(clock);
        using var connection = Connect(path, SqliteOpenMode.ReadWrite);
        CheckVersion(connection);
        using var tx = connection.BeginTransaction();
        var vaultId = (string)Scalar(connection, tx, "SELECT id FROM vault;")!;
        string masterKeyId;
        byte[] copy;
        using (var command = Command(connection, tx, "SELECT id, recovery_copy FROM master_keys WHERE state = 'active';"))
        using (var rows = command.ExecuteReader())
        {
            if (!rows.Read())
            {
                throw new VaultException("the vault has no active master key");
            }

            (masterKeyId, copy) = (rows.GetString(0), (byte[])rows[1]);
        }

        var masterKey = VaultEnvelope.Unwrap(recoveryPrivateKey, copy, vaultId, masterKeyId);
        try
        {
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var retired = Protectors(connection, tx, "state IN ('active', 'pending')");
            Execute(connection, tx, "DELETE FROM master_key_wraps;");
            Execute(connection, tx, "UPDATE protectors SET state = 'retired', retired_at = @at WHERE state IN ('active', 'pending');", ("@at", now));
            var protectorId = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
            InsertProtector(connection, tx, protectorId, protector, "active", now);
            Execute(connection, tx, "INSERT INTO master_key_wraps (master_key_id, protector_id, wrapped) VALUES (@key, @protector, @wrapped);",
                ("@key", masterKeyId), ("@protector", protectorId), ("@wrapped", VaultEnvelope.Wrap(protector.PublicKey, vaultId, masterKeyId, masterKey)));
            tx.Commit();
            return retired;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
        }
    }

    /// <summary>What a backup carries so the CLI can recover the master key with the recovery key (CA-018.4; ADR-012,
    /// decision 6): the vault's id, its active master key's id and that key's recovery copy, which only the recovery
    /// private key opens.</summary>
    public static VaultRecoveryInfo RecoveryInfo(string path)
    {
        using var connection = Connect(path, SqliteOpenMode.ReadOnly);
        CheckVersion(connection);
        var vaultId = (string)Scalar(connection, null, "SELECT id FROM vault;")!;
        using var command = Command(connection, null, "SELECT id, recovery_copy FROM master_keys WHERE state = 'active';");
        using var rows = command.ExecuteReader();
        var info = rows.Read()
            ? new VaultRecoveryInfo(vaultId, rows.GetString(0), (byte[])rows[1])
            : throw new VaultException("the vault has no active master key");
        SqliteConnection.ClearPool(connection);
        return info;
    }

    /// <summary>Restores a vault from a backup with the master key the administrator's CLI recovered (CA-018.4;
    /// ADR-012, decision 6; ADR-013): <paramref name="recovered"/> is what the recovery private key opened from the
    /// recovery copy, the vault's and the key's ids followed by the key. It is checked against this vault and, when
    /// the vault holds a value, by opening a data key with it; then it is wrapped for <paramref name="protector"/>,
    /// this server's key, and every other protector is retired.</summary>
    /// <returns>The protectors retired, whose keys the caller deletes where they exist.</returns>
    /// <exception cref="VaultException">The key is not this vault's active master key.</exception>
    public static IReadOnlyList<ProtectorKey> RestoreWithRecoveredKey(string path, ReadOnlySpan<byte> recovered, ProtectorKey protector, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(clock);
        using var connection = Connect(path, SqliteOpenMode.ReadWrite);
        CheckVersion(connection);
        using var tx = connection.BeginTransaction();
        var vaultId = (string)Scalar(connection, tx, "SELECT id FROM vault;")!;
        var masterKeyId = Scalar(connection, tx, "SELECT id FROM master_keys WHERE state = 'active';") as string
            ?? throw new VaultException("the vault has no active master key");
        var masterKey = RecoveredKey(recovered, vaultId, masterKeyId);
        try
        {
            using (var probe = Command(connection, tx, """
                SELECT secret_id, version, environment_id, kind, data_key FROM secret_values WHERE master_key_id = @key LIMIT 1;
                """, ("@key", masterKeyId)))
            using (var rows = probe.ExecuteReader())
            {
                if (rows.Read())
                {
                    var secret = new SecretRef(rows.GetString(0), rows.GetString(2), rows.GetString(3));
                    var version = rows.GetInt32(1);
                    var data = VaultEnvelope.AssociatedData("data_key", vaultId, secret.SecretId, version.ToString(CultureInfo.InvariantCulture), secret.EnvironmentId,
                        secret.Kind, masterKeyId);
                    CryptographicOperations.ZeroMemory(VaultEnvelope.Open(masterKey, (byte[])rows[4], data));
                }
            }

            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var retired = Protectors(connection, tx, "state IN ('active', 'pending')")
                .Where(p => p.Kind != protector.Kind || p.KeyName != protector.KeyName).ToList();
            Execute(connection, tx, "DELETE FROM master_key_wraps;");
            Execute(connection, tx, "UPDATE protectors SET state = 'retired', retired_at = @at WHERE state IN ('active', 'pending');", ("@at", now));
            // The same server restoring its own backup finds its key among the retired ones: it becomes active again.
            var protectorId = Scalar(connection, tx, "SELECT id FROM protectors WHERE kind = @kind AND key_name = @name;",
                ("@kind", protector.Kind), ("@name", protector.KeyName)) as string;
            if (protectorId is null)
            {
                protectorId = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
                InsertProtector(connection, tx, protectorId, protector, "active", now);
            }
            else
            {
                Execute(connection, tx, """
                    UPDATE protectors SET public_key = @key, state = 'active', activated_at = @at, retired_at = NULL WHERE id = @id;
                    """, ("@key", protector.PublicKey), ("@at", now), ("@id", protectorId));
            }

            Execute(connection, tx, "INSERT INTO master_key_wraps (master_key_id, protector_id, wrapped) VALUES (@key, @protector, @wrapped);",
                ("@key", masterKeyId), ("@protector", protectorId), ("@wrapped", VaultEnvelope.Wrap(protector.PublicKey, vaultId, masterKeyId, masterKey)));
            tx.Commit();
            // The staged file is moved at the next start of the core: no pooled handle may keep it open.
            SqliteConnection.ClearPool(connection);
            return retired;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
        }
    }

    /// <summary>Copies the vault into <paramref name="destination"/>, a new file, with SQLite's online backup: a
    /// consistent copy while the core reads and writes it (Data model, section 8.3). The values stay encrypted.</summary>
    public static void Snapshot(string path, string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if (File.Exists(destination))
        {
            throw new IOException($"{destination} already exists");
        }

        using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        source.Open();
        CheckVersion(source);
        using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        target.Open();
        source.BackupDatabase(target);
    }

    /// <summary>The seal of a backup's manifest (CA-018.4): HMAC-SHA256 with a key derived (HKDF-SHA256) from the
    /// active master key, so only this vault's core makes it and only its master key, recovered with the recovery
    /// key, checks it.</summary>
    /// <param name="manifest">The manifest's bytes, as written in the backup.</param>
    /// <param name="masterKeyId">The master key the backup's copy of the vault has active.</param>
    /// <exception cref="VaultException">That key is no longer the active one.</exception>
    public byte[] SealBackup(ReadOnlySpan<byte> manifest, string masterKeyId)
    {
        var (activeId, key) = Active();
        if (!string.Equals(activeId, masterKeyId, StringComparison.Ordinal))
        {
            throw new VaultException("the master key changed during the backup");
        }

        return Seal(key, vaultId, masterKeyId, manifest);
    }

    /// <summary>Whether <paramref name="seal"/> is the seal of <paramref name="manifest"/> by the master key
    /// <paramref name="recovered"/> holds (the vault's and the key's ids, then the key, as the recovery copy opens).</summary>
    /// <exception cref="VaultException">The recovered key is not the master key <paramref name="masterKeyId"/> of
    /// the vault <paramref name="vaultId"/>.</exception>
    public static bool VerifyBackupSeal(ReadOnlySpan<byte> recovered, string vaultId, string masterKeyId, ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> seal)
    {
        var key = RecoveredKey(recovered, vaultId, masterKeyId);
        try
        {
            var expected = Seal(key, vaultId, masterKeyId, manifest);
            return seal.Length == expected.Length && CryptographicOperations.FixedTimeEquals(expected, seal);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] Seal(ReadOnlySpan<byte> masterKey, string vaultId, string masterKeyId, ReadOnlySpan<byte> manifest)
    {
        Span<byte> sealKey = stackalloc byte[32];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, sealKey, [], VaultEnvelope.AssociatedData("backup_seal", vaultId, masterKeyId));
            return HMACSHA256.HashData(sealKey, manifest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sealKey);
        }
    }

    private static byte[] RecoveredKey(ReadOnlySpan<byte> recovered, string vaultId, string masterKeyId)
    {
        var header = VaultEnvelope.AssociatedData(vaultId, masterKeyId);
        if (recovered.Length != header.Length + VaultEnvelope.KeySize || !CryptographicOperations.FixedTimeEquals(recovered[..header.Length], header))
        {
            throw new VaultException("the recovered key is not this vault's active master key");
        }

        var key = GC.AllocateUninitializedArray<byte>(VaultEnvelope.KeySize, pinned: true);
        recovered[header.Length..].CopyTo(key);
        return key;
    }

    /// <summary>Stores a new version of a secret's value and deletes the older versions in the same transaction
    /// (Q-12.6). The caller keeps ownership of <paramref name="value"/> and zeroes it.</summary>
    /// <returns>The version written.</returns>
    public int Put(SecretRef secret, ReadOnlySpan<byte> value)
    {
        ArgumentNullException.ThrowIfNull(secret);
        using var write = writes.EnterScope();
        var (masterKeyId, masterKey) = Active();
        using var connection = Connect(path, SqliteOpenMode.ReadWrite);
        using var tx = connection.BeginTransaction();
        var version = Convert.ToInt32(Scalar(connection, tx, "SELECT coalesce(max(version), 0) + 1 FROM secret_values WHERE secret_id = @id;",
            ("@id", secret.SecretId)), CultureInfo.InvariantCulture);
        var dataKey = VaultEnvelope.NewKey();
        try
        {
            var sealedValue = VaultEnvelope.Seal(dataKey, value, ValueData(secret, version));
            var sealedKey = VaultEnvelope.Seal(masterKey, dataKey, DataKeyData(secret, version, masterKeyId));
            Execute(connection, tx, """
                INSERT INTO secret_values (secret_id, version, environment_id, kind, master_key_id, data_key, value, created_at)
                VALUES (@id, @version, @environment, @kind, @key, @dataKey, @value, @at);
                DELETE FROM secret_values WHERE secret_id = @id AND version < @version;
                """, ("@id", secret.SecretId), ("@version", version), ("@environment", secret.EnvironmentId), ("@kind", secret.Kind),
                ("@key", masterKeyId), ("@dataKey", sealedKey), ("@value", sealedValue), ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()));
            tx.Commit();
            if (version > 1)
            {
                Erase(connection);
            }

            return version;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    /// <summary>Decrypts the current value of a secret, for delivery to an attempt only (RF-011). The result is a
    /// pinned array the caller zeroes with <see cref="CryptographicOperations.ZeroMemory"/> right after use
    /// (ADR-012, decision 7).</summary>
    /// <exception cref="VaultException">No value, or the stored value does not match the secret, its environment
    /// or its kind, or was changed.</exception>
    public byte[] Read(SecretRef secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ThrowIfDisposed();
        using var connection = Connect(path, SqliteOpenMode.ReadWrite);
        using var command = Command(connection, null, """
            SELECT version, master_key_id, data_key, value FROM secret_values WHERE secret_id = @id ORDER BY version DESC LIMIT 1;
            """, ("@id", secret.SecretId));
        using var rows = command.ExecuteReader();
        if (!rows.Read())
        {
            throw new VaultException("the secret has no value in the vault");
        }

        var (version, masterKeyId) = (rows.GetInt32(0), rows.GetString(1));
        var dataKey = VaultEnvelope.Open(Key(masterKeyId), (byte[])rows[2], DataKeyData(secret, version, masterKeyId));
        try
        {
            return VaultEnvelope.Open(dataKey, (byte[])rows[3], ValueData(secret, version));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    /// <summary>Deletes every version of a secret, and with it its data keys (crypto-shredding; RNF-016).</summary>
    /// <returns>False when the secret had no value.</returns>
    public bool Delete(string secretId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretId);
        ThrowIfDisposed();
        using var connection = Connect(path, SqliteOpenMode.ReadWrite);
        using var command = Command(connection, null, "DELETE FROM secret_values WHERE secret_id = @id;", ("@id", secretId));
        var deleted = command.ExecuteNonQuery() > 0;
        if (deleted)
        {
            Erase(connection);
        }

        return deleted;
    }

    /// <summary>After a version is deleted, moves the write-ahead log into the file and empties it, so the old
    /// ciphertext does not stay in the log's frames (RNF-016; secure_delete clears the pages of the main file).
    /// Best effort: a checkpoint blocked by a concurrent reader completes on a later write.</summary>
    private static void Erase(SqliteConnection connection) => Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");

    /// <summary>Rotates the master key in one transaction (CA-011.5; ADR-012, decision 4): a new key wrapped for
    /// every active protector and for the recovery key, every data key re-wrapped, the old key retired with its
    /// recovery copy and without wraps. Values are not re-encrypted. Reads go on during the rotation: the old key
    /// stays in memory for <see cref="VaultOptions.RetiredKeyGrace"/>. A failure before the commit leaves the
    /// old key active.</summary>
    /// <returns>The new master key id.</returns>
    public string RotateMasterKey()
    {
        using var write = writes.EnterScope();
        var (oldId, oldKey) = Active();
        var now = clock.GetUtcNow();
        var newId = Guid.CreateVersion7(now).ToString();
        var newKey = VaultEnvelope.NewKey();
        var kept = false;
        try
        {
            using var connection = Connect(path, SqliteOpenMode.ReadWrite);
            using var tx = connection.BeginTransaction();
            var at = now.ToUnixTimeMilliseconds();
            var (recoveryId, recoveryPublic) = ActiveRecoveryKey(connection, tx);
            Execute(connection, tx, "UPDATE master_keys SET state = 'retired', retired_at = @at WHERE id = @id;", ("@id", oldId), ("@at", at));
            Execute(connection, tx, """
                INSERT INTO master_keys (id, state, recovery_key_id, recovery_copy, created_at) VALUES (@id, 'active', @recovery, @copy, @at);
                """, ("@id", newId), ("@recovery", recoveryId), ("@copy", VaultEnvelope.Wrap(recoveryPublic, vaultId, newId, newKey)), ("@at", at));
            foreach (var (protectorId, publicKey) in ActiveProtectorKeys(connection, tx))
            {
                Execute(connection, tx, "INSERT INTO master_key_wraps (master_key_id, protector_id, wrapped) VALUES (@key, @protector, @wrapped);",
                    ("@key", newId), ("@protector", protectorId), ("@wrapped", VaultEnvelope.Wrap(publicKey, vaultId, newId, newKey)));
            }

            Execute(connection, tx, "DELETE FROM master_key_wraps WHERE master_key_id <> @id;", ("@id", newId));
            Rewrap(connection, tx, oldId, oldKey, newId, newKey);
            // The new key is held before the commit: a reader on another connection sees the re-wrapped rows as
            // soon as the commit lands, and must find the key that opens them. It becomes the active key only
            // once the commit succeeded.
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                keys[newId] = newKey;
            }

            BeforeRotationCommit?.Invoke();
            tx.Commit();
            lock (gate)
            {
                retiredUntil[oldId] = clock.GetUtcNow() + options.RetiredKeyGrace;
                activeKeyId = newId;
                kept = true;
            }

            return newId;
        }
        finally
        {
            if (!kept)
            {
                lock (gate)
                {
                    keys.Remove(newId);
                }

                CryptographicOperations.ZeroMemory(newKey);
            }
        }
    }

    /// <summary>Wraps the master key for each pending protector, activates them and retires the protectors that
    /// were active before (ADR-012, decision 5). Does nothing when no protector is pending.</summary>
    /// <returns>The protectors retired, whose keys the core deletes (ADR-012, decision 2).</returns>
    public IReadOnlyList<ProtectorKey> ActivatePendingProtectors()
    {
        using var write = writes.EnterScope();
        var (masterKeyId, masterKey) = Active();
        using var connection = Connect(path, SqliteOpenMode.ReadWrite);
        using var tx = connection.BeginTransaction();
        var pending = PendingProtectorKeys(connection, tx);
        if (pending.Count == 0)
        {
            return [];
        }

        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var retired = Protectors(connection, tx, "state = 'active'");
        Execute(connection, tx, "DELETE FROM master_key_wraps;");
        Execute(connection, tx, "UPDATE protectors SET state = 'retired', retired_at = @at WHERE state = 'active';", ("@at", at));
        foreach (var (protectorId, publicKey) in pending)
        {
            Execute(connection, tx, "INSERT INTO master_key_wraps (master_key_id, protector_id, wrapped) VALUES (@key, @protector, @wrapped);",
                ("@key", masterKeyId), ("@protector", protectorId), ("@wrapped", VaultEnvelope.Wrap(publicKey, vaultId, masterKeyId, masterKey)));
            Execute(connection, tx, "UPDATE protectors SET state = 'active', activated_at = @at WHERE id = @id;", ("@id", protectorId), ("@at", at));
        }

        tx.Commit();
        return retired;
    }

    /// <summary>Zeroes every key held in memory.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            foreach (var key in keys.Values)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            keys.Clear();
        }
    }

    private static byte[] ValueData(SecretRef secret, int version) =>
        VaultEnvelope.AssociatedData("value", secret.SecretId, version.ToString(CultureInfo.InvariantCulture), secret.EnvironmentId, secret.Kind);

    private byte[] DataKeyData(SecretRef secret, int version, string masterKeyId) =>
        VaultEnvelope.AssociatedData("data_key", vaultId, secret.SecretId, version.ToString(CultureInfo.InvariantCulture), secret.EnvironmentId, secret.Kind, masterKeyId);

    private void ThrowIfDisposed()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
        }
    }

    private (string Id, byte[] Key) Active()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return (activeKeyId, keys[activeKeyId]);
        }
    }

    /// <summary>The master key a stored data key was wrapped with: the active one, or a retired one still within
    /// its grace period.</summary>
    private byte[] Key(string masterKeyId)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var now = clock.GetUtcNow();
            foreach (var expired in retiredUntil.Where(r => r.Value <= now).Select(r => r.Key).ToList())
            {
                CryptographicOperations.ZeroMemory(keys[expired]);
                keys.Remove(expired);
                retiredUntil.Remove(expired);
            }

            return keys.TryGetValue(masterKeyId, out var key) ? key : throw new VaultException("the value is wrapped with a master key this vault no longer holds");
        }
    }

    private void Rewrap(SqliteConnection connection, SqliteTransaction tx, string oldId, byte[] oldKey, string newId, byte[] newKey)
    {
        var rows = new List<(SecretRef Secret, int Version, byte[] DataKey)>();
        using (var command = Command(connection, tx, "SELECT secret_id, version, environment_id, kind, data_key FROM secret_values WHERE master_key_id = @id;", ("@id", oldId)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add((new SecretRef(reader.GetString(0), reader.GetString(2), reader.GetString(3)), reader.GetInt32(1), (byte[])reader[4]));
            }
        }

        using var update = Command(connection, tx, "UPDATE secret_values SET master_key_id = @key, data_key = @dataKey WHERE secret_id = @id AND version = @version;");
        var key = update.Parameters.Add("@key", SqliteType.Text);
        var dataKeyParameter = update.Parameters.Add("@dataKey", SqliteType.Blob);
        var id = update.Parameters.Add("@id", SqliteType.Text);
        var versionParameter = update.Parameters.Add("@version", SqliteType.Integer);
        key.Value = newId;
        foreach (var (secret, version, sealedKey) in rows)
        {
            var dataKey = VaultEnvelope.Open(oldKey, sealedKey, DataKeyData(secret, version, oldId));
            try
            {
                dataKeyParameter.Value = VaultEnvelope.Seal(newKey, dataKey, DataKeyData(secret, version, newId));
                id.Value = secret.SecretId;
                versionParameter.Value = version;
                update.ExecuteNonQuery();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dataKey);
            }
        }
    }

    private static (string Id, byte[] PublicKey) ActiveRecoveryKey(SqliteConnection connection, SqliteTransaction tx)
    {
        using var command = Command(connection, tx, "SELECT id, public_key FROM recovery_keys WHERE state = 'active';");
        using var rows = command.ExecuteReader();
        return rows.Read() ? (rows.GetString(0), (byte[])rows[1]) : throw new VaultException("the vault has no active recovery key");
    }

    private static List<(string Id, byte[] PublicKey)> ActiveProtectorKeys(SqliteConnection connection, SqliteTransaction tx) =>
        ProtectorRows(connection, tx, "SELECT id, public_key FROM protectors WHERE state = 'active' ORDER BY id;");

    private static List<(string Id, byte[] PublicKey)> PendingProtectorKeys(SqliteConnection connection, SqliteTransaction tx) =>
        ProtectorRows(connection, tx, "SELECT id, public_key FROM protectors WHERE state = 'pending' ORDER BY id;");

    private static List<(string Id, byte[] PublicKey)> ProtectorRows(SqliteConnection connection, SqliteTransaction tx, string sql)
    {
        using var command = Command(connection, tx, sql);
        using var rows = command.ExecuteReader();
        var list = new List<(string, byte[])>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), (byte[])rows[1]));
        }

        return list;
    }

    private static List<ProtectorKey> Protectors(SqliteConnection connection, SqliteTransaction tx, string where)
    {
        using var command = Command(connection, tx, $"SELECT kind, key_name, public_key FROM protectors WHERE {where} ORDER BY id;");
        using var rows = command.ExecuteReader();
        var list = new List<ProtectorKey>();
        while (rows.Read())
        {
            list.Add(new ProtectorKey(rows.GetString(0), rows.GetString(1), (byte[])rows[2]));
        }

        return list;
    }

    private static void InsertProtector(SqliteConnection connection, SqliteTransaction tx, string id, ProtectorKey protector, string state, long at) =>
        Execute(connection, tx, """
            INSERT INTO protectors (id, kind, key_name, public_key, state, created_at, activated_at)
            VALUES (@id, @kind, @name, @key, @state, @at, CASE WHEN @state = 'active' THEN @at END);
            """, ("@id", id), ("@kind", protector.Kind), ("@name", protector.KeyName), ("@key", protector.PublicKey), ("@state", state), ("@at", at));

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = true }.ToString());
        connection.Open();
        // secure_delete: a replaced value leaves no ciphertext in free pages (ADR-012, decision 1; PoC-08 F-8).
        Execute(connection, null, "PRAGMA secure_delete = ON; PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 10000;");
        return connection;
    }

    private static void CheckVersion(SqliteConnection connection)
    {
        var version = Convert.ToInt32(Scalar(connection, null, "PRAGMA user_version;"), CultureInfo.InvariantCulture);
        if (version != SchemaVersion)
        {
            throw new VaultException(string.Create(CultureInfo.InvariantCulture, $"vault schema version {version} is not supported; this build reads version {SchemaVersion}"));
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, tx, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, tx, sql, parameters);
        return command.ExecuteScalar();
    }
}
