using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Promotion;

/// <summary>The installation's promotion key as recorded (<c>promotion_keys</c>; ADR-010, decision 3).</summary>
/// <param name="Id">The row id.</param>
/// <param name="KeyId"><c>sha256:</c> and the hex of the public key.</param>
/// <param name="Provider">The key storage: <c>cng</c>, <c>tpm</c>, an HSM provider, or <c>dev-file</c> on Linux.</param>
/// <param name="KeyName">The key's name in the store.</param>
/// <param name="PublicKey">The SubjectPublicKeyInfo recorded at creation.</param>
/// <param name="Status"><c>active</c>, <c>retired</c> or <c>deleted</c>.</param>
/// <param name="CreatedAt">Unix milliseconds.</param>
public sealed record PromotionKey(string Id, string KeyId, string Provider, string KeyName, byte[] PublicKey, string Status, long CreatedAt);

/// <summary>An origin pinned by the local CLI (<c>promotion_origins</c>) with its keys.</summary>
/// <param name="Id">The row id.</param>
/// <param name="Name">The name the administrator gave it.</param>
/// <param name="InstallationId">The installation id its packages declare.</param>
/// <param name="AddedBy">The operating-system user who pinned it.</param>
/// <param name="AddedAt">Unix milliseconds.</param>
/// <param name="Keys">Its keys, active and removed.</param>
public sealed record PromotionOrigin(string Id, string Name, string InstallationId, string AddedBy, long AddedAt, IReadOnlyList<PinnedKey> Keys);

/// <summary>The trust of the promotion module (ADR-010, decisions 3 and 4): the installation's own signing key and
/// the origins it imports from, each pinned by public key. Every write joins the caller's shared transaction, which
/// must be open; the caller audits it (RF-020).</summary>
public sealed class PromotionTrust(SqliteConnection connection, TimeProvider clock)
{
    /// <summary>The active key, or null when the installation has none yet.</summary>
    public PromotionKey? ActiveKey() => Keys("status = 'active'").FirstOrDefault();

    /// <summary>The retired keys whose stored key is not deleted yet.</summary>
    public IReadOnlyList<PromotionKey> RetiredKeys() => Keys("status = 'retired'");

    /// <summary>Records <paramref name="publicKey"/> as the active key and retires the one before (ADR-010, rotation).</summary>
    /// <returns>The new key and the retired one, if any.</returns>
    public (PromotionKey Active, PromotionKey? Retired) Record(string provider, string keyName, byte[] publicKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        ArgumentNullException.ThrowIfNull(publicKey);
        var transaction = Shared();
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var retired = ActiveKey();
        if (retired is not null)
        {
            Execute(transaction, "UPDATE promotion_keys SET status = 'retired', retired_at = @at WHERE id = @id;", ("@at", now), ("@id", retired.Id));
        }

        var id = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
        Execute(transaction, """
            INSERT INTO promotion_keys (id, key_id, provider, key_name, spki, status, created_at) VALUES (@id, @keyId, @provider, @name, @spki, 'active', @at);
            """, ("@id", id), ("@keyId", PromotionPackage.KeyId(publicKey)), ("@provider", provider), ("@name", keyName), ("@spki", publicKey), ("@at", now));
        return (ActiveKey()!, retired is null ? null : retired with { Status = "retired" });
    }

    /// <summary>Marks a retired key as deleted, once the core deleted it from the store.</summary>
    public void MarkDeleted(string id)
    {
        Execute(Shared(), "UPDATE promotion_keys SET status = 'deleted', deleted_at = @at WHERE id = @id AND status = 'retired';",
            ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@id", id));
    }

    /// <summary>The pinned origins, by name.</summary>
    public IReadOnlyList<PromotionOrigin> Origins()
    {
        var origins = new List<(string Id, string Name, string Installation, string By, long At)>();
        using (var command = Command("SELECT id, name, installation_id, added_by_os_user, added_at FROM promotion_origins ORDER BY name;"))
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                origins.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetInt64(4)));
            }
        }

        return [.. origins.Select(o => new PromotionOrigin(o.Id, o.Name, o.Installation, o.By, o.At, OriginKeys(o.Id, o.Installation)))];
    }

    /// <summary>The pinned key <paramref name="keyId"/> with its origin, or null.</summary>
    public PinnedKey? Pinned(string keyId)
    {
        using var command = Command("""
            SELECT k.key_id, k.spki, o.installation_id, k.status FROM promotion_origin_keys k JOIN promotion_origins o ON o.id = k.origin_id WHERE k.key_id = @key;
            """, ("@key", keyId));
        using var rows = command.ExecuteReader();
        return rows.Read() ? new PinnedKey(rows.GetString(0), (byte[])rows.GetValue(1), rows.GetString(2), rows.GetString(3) == "active") : null;
    }

    /// <summary>The origin that pinned <paramref name="keyId"/>, or null.</summary>
    public PromotionOrigin? OriginOf(string keyId) => Origins().FirstOrDefault(o => o.Keys.Any(k => k.KeyId == keyId));

    /// <summary>Pins <paramref name="publicKey"/> for the origin <paramref name="name"/> of
    /// <paramref name="installationId"/>, creating the origin when it is new.</summary>
    /// <returns>The origin, or null when the name belongs to another installation, the installation has another
    /// name, or the key is pinned already.</returns>
    public PromotionOrigin? Pin(string name, string installationId, byte[] publicKey, string osUser)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        ArgumentNullException.ThrowIfNull(publicKey);
        var transaction = Shared();
        var keyId = PromotionPackage.KeyId(publicKey);
        var origins = Origins();
        var origin = origins.FirstOrDefault(o => o.Name == name);
        if ((origin is not null && origin.InstallationId != installationId) || (origin is null && origins.Any(o => o.InstallationId == installationId))
            || origins.Any(o => o.Keys.Any(k => k.KeyId == keyId)))
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var originId = origin?.Id ?? Guid.CreateVersion7(now).ToString();
        if (origin is null)
        {
            Execute(transaction, "INSERT INTO promotion_origins (id, name, installation_id, added_by_os_user, added_at) VALUES (@id, @name, @installation, @by, @at);",
                ("@id", originId), ("@name", name), ("@installation", installationId), ("@by", osUser), ("@at", now.ToUnixTimeMilliseconds()));
        }

        Execute(transaction, "INSERT INTO promotion_origin_keys (id, origin_id, key_id, spki, status, added_at) VALUES (@id, @origin, @key, @spki, 'active', @at);",
            ("@id", Guid.CreateVersion7(now).ToString()), ("@origin", originId), ("@key", keyId), ("@spki", publicKey), ("@at", now.ToUnixTimeMilliseconds()));
        return Origins().First(o => o.Id == originId);
    }

    /// <summary>Removes a pinned key at once (ADR-010, rotation): its packages are refused from now on, and the
    /// versions already imported stay. False when the key is not pinned or removed already.</summary>
    public bool Unpin(string keyId)
    {
        using var command = Command("UPDATE promotion_origin_keys SET status = 'removed', removed_at = @at WHERE key_id = @key AND status = 'active';",
            ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@key", keyId));
        command.Transaction = Shared();
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>Records an export or an import attempt (<c>promotion_packages</c>).</summary>
    /// <returns>The row's id.</returns>
    public string Log(string packageId, string direction, string? originId, string keyId, string flowKey, string flowVersion, string contentHash, string zipSha256,
        string outcome, string? refusal, string by)
    {
        var id = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
        Execute(Shared(), """
            INSERT INTO promotion_packages (id, package_id, direction, origin_id, signed_by_key_id, flow_key, flow_version, content_hash, zip_sha256, outcome,
                refusal_reason, at, by)
            VALUES (@id, @package, @direction, @origin, @key, @flow, @version, @hash, @zip, @outcome, @refusal, @at, @by);
            """, ("@id", id), ("@package", packageId), ("@direction", direction), ("@origin", originId), ("@key", keyId),
            ("@flow", flowKey), ("@version", flowVersion), ("@hash", contentHash), ("@zip", zipSha256), ("@outcome", outcome), ("@refusal", refusal),
            ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@by", by));
        return id;
    }

    /// <summary>The id of the row of an accepted import of <paramref name="packageId"/>, or null.</summary>
    public string? Imported(string packageId)
    {
        using var command = Command("SELECT id FROM promotion_packages WHERE package_id = @package AND direction = 'imported' AND outcome = 'imported';",
            ("@package", packageId));
        return command.ExecuteScalar() as string;
    }

    private List<PinnedKey> OriginKeys(string originId, string installationId)
    {
        using var command = Command("SELECT key_id, spki, status FROM promotion_origin_keys WHERE origin_id = @origin ORDER BY added_at, id;", ("@origin", originId));
        using var rows = command.ExecuteReader();
        var keys = new List<PinnedKey>();
        while (rows.Read())
        {
            keys.Add(new PinnedKey(rows.GetString(0), (byte[])rows.GetValue(1), installationId, rows.GetString(2) == "active"));
        }

        return keys;
    }

    private List<PromotionKey> Keys(string where)
    {
        using var command = Command($"SELECT id, key_id, provider, key_name, spki, status, created_at FROM promotion_keys WHERE {where} ORDER BY created_at, id;");
        using var rows = command.ExecuteReader();
        var keys = new List<PromotionKey>();
        while (rows.Read())
        {
            keys.Add(new PromotionKey(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), (byte[])rows.GetValue(4), rows.GetString(5), rows.GetInt64(6)));
        }

        return keys;
    }

    private SqliteTransaction Shared() =>
        PlatformDatabase.CurrentTransaction(connection) ?? throw new InvalidOperationException("the promotion trust writes in the caller's shared transaction");

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private void Execute(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }
}
