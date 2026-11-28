using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Identity;

/// <summary>A service account as the API shows it (RF-019; Data model, <c>service_accounts</c>).</summary>
/// <param name="Id">Its id.</param>
/// <param name="Name">Its unique name.</param>
/// <param name="Description">What it is for, or null.</param>
/// <param name="Status"><c>active</c> or <c>disabled</c>.</param>
/// <param name="CreatedBy">Who created it.</param>
/// <param name="CreatedAt">When, in Unix milliseconds.</param>
/// <param name="Version">The row version (ETag).</param>
public sealed record ServiceAccountRecord(string Id, string Name, string? Description, string Status, string CreatedBy, long CreatedAt, long Version);

/// <summary>One entry of a token's scope (CA-017.4, CA-019.5; Q-AP.6): a permission in an environment, on one
/// flow, one folder or, with neither, the whole environment.</summary>
/// <param name="Permission">One of <see cref="Permissions.TokenPermissions"/>.</param>
/// <param name="EnvironmentId">The environment's id.</param>
/// <param name="FlowId">The one flow, or null.</param>
/// <param name="FolderId">The one folder, or null.</param>
public sealed record TokenScope(string Permission, string EnvironmentId, string? FlowId, string? FolderId);

/// <summary>A token of a service account, never its value or hash.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Prefix">The public part of the value, to recognise it.</param>
/// <param name="CreatedBy">Who issued it.</param>
/// <param name="CreatedAt">When, in Unix milliseconds.</param>
/// <param name="ExpiresAt">When it stops working, in Unix milliseconds; always set (RF-019).</param>
/// <param name="RevokedAt">When it was revoked, or null.</param>
/// <param name="LastUsedAt">The last time it authenticated a request, or null.</param>
/// <param name="Scopes">What it may do.</param>
public sealed record ServiceTokenRecord(
    string Id, string Name, string Prefix, string CreatedBy, long CreatedAt, long ExpiresAt, long? RevokedAt, long? LastUsedAt, IReadOnlyList<TokenScope> Scopes);

/// <summary>A request authenticated by a service account's token: the account and its scope as grants.</summary>
/// <param name="AccountId">The service account's id.</param>
/// <param name="Name">The service account's name.</param>
/// <param name="TokenId">The token's id.</param>
/// <param name="ExpiresAt">When the token expires.</param>
/// <param name="Scopes">The token's scope, as grants that give one permission each (<see cref="RoleGrant.Scope"/>).</param>
public sealed record ServiceCredential(string AccountId, string Name, string TokenId, DateTimeOffset ExpiresAt, IReadOnlyList<RoleGrant> Scopes);

/// <summary>Service accounts and their tokens (RF-017, RF-019, CA-017.4, CA-019.4, CA-019.5; DEC-136). A service
/// account has no role: each token carries its own scope, and only <c>run.trigger</c>, <c>history.view</c>,
/// <c>data.view</c> and <c>metrics.read</c> may be in it (Q-AP.6). A token's value is <c>arp_&lt;prefix&gt;_&lt;secret&gt;</c>;
/// only the prefix and the SHA-256 of the secret are kept, and the value is shown once. A revocation, a disabled
/// account or a removed account refuses the token at the next request. Writes run in the caller's gate and shared
/// transaction and write their audit records in it (RF-020).</summary>
public sealed partial class ServiceAccounts(SqliteConnection connection, IAuditTrail audit, TimeProvider clock)
{
    /// <summary>The longest validity of a token (DEC-136).</summary>
    public static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(366);

    /// <summary>The most entries a token's scope may have.</summary>
    public const int MaximumScopes = 50;

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]{1,63}\z")]
    private static partial Regex NamePattern();

    /// <summary>Whether <paramref name="name"/> is a valid account or token name: 2 to 64 lowercase letters,
    /// digits, dots, dashes and underscores, starting with a letter or digit.</summary>
    public static bool ValidName(string? name) => name is not null && NamePattern().IsMatch(name);

    /// <summary>Creates an active service account, audited as <c>service_account.create</c>.</summary>
    public ServiceAccountRecord Create(string name, string? description, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!ValidName(name))
        {
            throw new ArgumentException("the name has 2 to 64 lowercase letters, digits, dots, dashes and underscores", nameof(name));
        }

        if (description is { Length: > 500 })
        {
            throw new ArgumentException("the description has at most 500 characters", nameof(description));
        }

        var tx = Transaction();
        if (FindByName(name) is not null)
        {
            throw new InvalidOperationException("a service account with this name exists");
        }

        var now = clock.GetUtcNow();
        var id = Guid.CreateVersion7(now).ToString();
        Execute(tx, "INSERT INTO service_accounts (id, name, description, created_by, created_at) VALUES (@id, @name, @description, @by, @at)",
            ("@id", id), ("@name", name), ("@description", description), ("@by", actor.Label), ("@at", now.ToUnixTimeMilliseconds()));
        Record(actor, "service_account.create", id, name, null, new JsonObject { ["description"] = description });
        return Find(id)!;
    }

    /// <summary>The account <paramref name="id"/>, or null.</summary>
    public ServiceAccountRecord? Find(string id) => One("id = @value", id);

    /// <summary>The account named <paramref name="name"/>, or null.</summary>
    public ServiceAccountRecord? FindByName(string name) => One("name = @value", name);

    /// <summary>Every account, by name.</summary>
    public IReadOnlyList<ServiceAccountRecord> List()
    {
        using var command = Command(null, "SELECT id, name, description, status, created_by, created_at, version FROM service_accounts ORDER BY name LIMIT 500");
        return [.. Read(command)];
    }

    /// <summary>Changes the description or the status; a disabled account's tokens are refused at once.
    /// Audited as <c>service_account.update</c>.</summary>
    public ServiceAccountRecord? Update(string id, string? description, bool changeDescription, string? status, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (status is not (null or "active" or "disabled"))
        {
            throw new ArgumentException("the status is active or disabled", nameof(status));
        }

        if (description is { Length: > 500 })
        {
            throw new ArgumentException("the description has at most 500 characters", nameof(description));
        }

        var tx = Transaction();
        if (Find(id) is not { } before)
        {
            return null;
        }

        Execute(tx, """
            UPDATE service_accounts SET description = CASE WHEN @change THEN @description ELSE description END, status = COALESCE(@status, status),
              version = version + 1 WHERE id = @id
            """, ("@change", changeDescription), ("@description", description), ("@status", status), ("@id", id));
        var after = Find(id)!;
        Record(actor, "service_account.update", id, before.Name, null, new JsonObject
        {
            ["before"] = new JsonObject { ["status"] = before.Status, ["description"] = before.Description },
            ["after"] = new JsonObject { ["status"] = after.Status, ["description"] = after.Description },
        });
        return after;
    }

    /// <summary>Removes the account and every token of it, audited as <c>service_account.delete</c>.</summary>
    public bool Delete(string id, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var tx = Transaction();
        if (Find(id) is not { } account)
        {
            return false;
        }

        Execute(tx, "DELETE FROM api_tokens WHERE owner_service_account_id = @id", ("@id", id));
        Execute(tx, "DELETE FROM service_accounts WHERE id = @id", ("@id", id));
        Record(actor, "service_account.delete", id, account.Name, null, new JsonObject());
        return true;
    }

    /// <summary>Issues a token with <paramref name="scopes"/>, valid until <paramref name="expiresAt"/>, audited as
    /// <c>service_account.token_create</c> with its scope and never its value.</summary>
    /// <returns>The token and its value, which is never shown again; null when the account does not exist.</returns>
    public (ServiceTokenRecord Token, string Value)? IssueToken(string accountId, string name, DateTimeOffset expiresAt, IReadOnlyList<TokenScope> scopes, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(actor);
        if (!ValidName(name))
        {
            throw new ArgumentException("the token name has 2 to 64 lowercase letters, digits, dots, dashes and underscores", nameof(name));
        }

        var now = clock.GetUtcNow();
        if (expiresAt <= now || expiresAt - now > MaximumLifetime)
        {
            throw new ArgumentException("the token expires in the future, within 366 days", nameof(expiresAt));
        }

        if (scopes.Count is 0 or > MaximumScopes)
        {
            throw new ArgumentException($"the scope has 1 to {MaximumScopes} entries", nameof(scopes));
        }

        var tx = Transaction();
        if (Find(accountId) is not { } account)
        {
            return null;
        }

        foreach (var scope in scopes)
        {
            Check(tx, scope);
        }

        string prefix;
        do
        {
            prefix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        }
        while ((long)Scalar(tx, "SELECT COUNT(*) FROM api_tokens WHERE prefix = @prefix", ("@prefix", prefix))! != 0);
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var id = Guid.CreateVersion7(now).ToString();
        Execute(tx, """
            INSERT INTO api_tokens (id, owner_service_account_id, name, prefix, secret_hash, created_by, created_at, expires_at)
            VALUES (@id, @account, @name, @prefix, @hash, @by, @at, @expires)
            """, ("@id", id), ("@account", accountId), ("@name", name), ("@prefix", prefix), ("@hash", Hash(secret)), ("@by", actor.Label),
            ("@at", now.ToUnixTimeMilliseconds()), ("@expires", expiresAt.ToUnixTimeMilliseconds()));
        foreach (var scope in scopes.Distinct())
        {
            Execute(tx, "INSERT INTO token_scopes (token_id, permission, environment_id, flow_id, folder_id) VALUES (@token, @permission, @env, @flow, @folder)",
                ("@token", id), ("@permission", scope.Permission), ("@env", scope.EnvironmentId), ("@flow", scope.FlowId), ("@folder", scope.FolderId));
        }

        var detail = new JsonObject
        {
            ["tokenId"] = id,
            ["name"] = name,
            ["expiresAt"] = expiresAt.ToUnixTimeMilliseconds(),
            ["scopes"] = new JsonArray([.. scopes.Distinct().Select(s => (JsonNode)new JsonObject
            {
                ["permission"] = s.Permission, ["environment"] = s.EnvironmentId, ["flow"] = s.FlowId, ["folder"] = s.FolderId,
            })]),
        };
        Record(actor, "service_account.token_create", accountId, account.Name, null, detail);
        return (Tokens(accountId).Single(t => t.Id == id), $"arp_{prefix}_{secret}");
    }

    /// <summary>The tokens of <paramref name="accountId"/>, newest first, revoked ones included.</summary>
    public IReadOnlyList<ServiceTokenRecord> Tokens(string accountId)
    {
        var tx = PlatformDatabase.CurrentTransaction(connection);
        var tokens = new List<ServiceTokenRecord>();
        using (var command = Command(tx, """
            SELECT id, name, prefix, created_by, created_at, expires_at, revoked_at, last_used_at FROM api_tokens
            WHERE owner_service_account_id = @account ORDER BY created_at DESC, id DESC LIMIT 200
            """, ("@account", accountId)))
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                tokens.Add(new ServiceTokenRecord(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetInt64(4), rows.GetInt64(5),
                    rows.IsDBNull(6) ? null : rows.GetInt64(6), rows.IsDBNull(7) ? null : rows.GetInt64(7), []));
            }
        }

        return [.. tokens.Select(t => t with { Scopes = Scopes(tx, t.Id) })];
    }

    /// <summary>Revokes the token <paramref name="tokenId"/> of a service account at once (CA-019.4), audited as
    /// <c>auth.token.revoke</c>. False when there is no such active token.</summary>
    public bool RevokeToken(string tokenId, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var tx = Transaction();
        if (Scalar(tx, "SELECT owner_service_account_id FROM api_tokens WHERE id = @id AND owner_service_account_id IS NOT NULL AND revoked_at IS NULL",
            ("@id", tokenId)) is not string accountId)
        {
            return false;
        }

        Execute(tx, "UPDATE api_tokens SET revoked_at = @at WHERE id = @id", ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@id", tokenId));
        Record(actor, "auth.token.revoke", accountId, Find(accountId)?.Name, null, new JsonObject { ["tokenId"] = tokenId });
        return true;
    }

    /// <summary>Resolves a service account's token: active account, token neither revoked nor expired, and the
    /// scope as grants. Null for anything else, a person's token included. Takes the database gate.</summary>
    public ServiceCredential? Authenticate(string token)
    {
        var parts = token?.Split('_', 3);
        if (parts is not { Length: 3 } || parts[0] != "arp" || parts[1].Length != 16
            || !parts[1].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') || parts[2] is not { Length: 43 } secret
            || !secret.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return null;
        }

        lock (PlatformDatabase.Gate(connection))
        {
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            string tokenId, accountId, name;
            long expires, lastUsed;
            using (var command = Command(null, """
                SELECT t.id, t.secret_hash, t.expires_at, a.id, a.name, COALESCE(t.last_used_at, 0) FROM api_tokens t
                JOIN service_accounts a ON a.id = t.owner_service_account_id
                WHERE t.prefix = @prefix AND t.revoked_at IS NULL AND a.status = 'active'
                """, ("@prefix", parts[1])))
            using (var row = command.ExecuteReader())
            {
                if (!row.Read() || row.GetInt64(2) <= now
                    || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Hash(secret)), Encoding.UTF8.GetBytes(row.GetString(1))))
                {
                    return null;
                }

                (tokenId, expires, accountId, name, lastUsed) = (row.GetString(0), row.GetInt64(2), row.GetString(3), row.GetString(4), row.GetInt64(5));
            }

            // The last use is written at most once a minute, so a busy integration does not write on every request.
            if (now - lastUsed >= 60_000)
            {
                Execute(null, "UPDATE api_tokens SET last_used_at = @at WHERE id = @id", ("@at", now), ("@id", tokenId));
            }

            var grants = new List<RoleGrant>();
            using (var command = Command(null, """
                SELECT s.permission, e.id, e.name, e.kind, s.flow_id, s.folder_id FROM token_scopes s JOIN environments e ON e.id = s.environment_id
                WHERE s.token_id = @token ORDER BY e.name, s.permission
                """, ("@token", tokenId)))
            using (var rows = command.ExecuteReader())
            {
                while (rows.Read())
                {
                    grants.Add(RoleGrant.Scope(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4),
                        rows.IsDBNull(5) ? null : rows.GetString(5)));
                }
            }

            return new ServiceCredential(accountId, name, tokenId, DateTimeOffset.FromUnixTimeMilliseconds(expires), grants);
        }
    }

    private void Check(SqliteTransaction tx, TokenScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!Permissions.TokenPermissions.Contains(scope.Permission))
        {
            throw new ArgumentException("a token's scope gives only run.trigger, history.view, data.view or metrics.read", nameof(scope));
        }

        if (scope.FlowId is not null && scope.FolderId is not null)
        {
            throw new ArgumentException("a scope names one flow or one folder, not both", nameof(scope));
        }

        if (Scalar(tx, "SELECT COUNT(*) FROM environments WHERE id = @id", ("@id", scope.EnvironmentId)) is not 1L)
        {
            throw new ArgumentException("the scope names an environment of the installation", nameof(scope));
        }

        if (scope.FlowId is not null
            && Scalar(tx, "SELECT COUNT(*) FROM flows WHERE id = @id AND environment_id = @env", ("@id", scope.FlowId), ("@env", scope.EnvironmentId)) is not 1L)
        {
            throw new ArgumentException("the scope names a flow of its environment", nameof(scope));
        }

        if (scope.FolderId is not null
            && Scalar(tx, "SELECT COUNT(*) FROM folders WHERE id = @id AND environment_id = @env", ("@id", scope.FolderId), ("@env", scope.EnvironmentId)) is not 1L)
        {
            throw new ArgumentException("the scope names a folder of its environment", nameof(scope));
        }
    }

    private List<TokenScope> Scopes(SqliteTransaction? tx, string tokenId)
    {
        using var command = Command(tx, "SELECT permission, environment_id, flow_id, folder_id FROM token_scopes WHERE token_id = @token ORDER BY environment_id, permission",
            ("@token", tokenId));
        using var rows = command.ExecuteReader();
        var list = new List<TokenScope>();
        while (rows.Read())
        {
            list.Add(new TokenScope(rows.GetString(0), rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3)));
        }

        return list;
    }

    private ServiceAccountRecord? One(string predicate, string value)
    {
        using var command = Command(PlatformDatabase.CurrentTransaction(connection),
            $"SELECT id, name, description, status, created_by, created_at, version FROM service_accounts WHERE {predicate}", ("@value", value));
        return Read(command).FirstOrDefault();
    }

    private static List<ServiceAccountRecord> Read(SqliteCommand command)
    {
        using var rows = command.ExecuteReader();
        var list = new List<ServiceAccountRecord>();
        while (rows.Read())
        {
            list.Add(new ServiceAccountRecord(rows.GetString(0), rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetString(2), rows.GetString(3), rows.GetString(4),
                rows.GetInt64(5), rows.GetInt64(6)));
        }

        return list;
    }

    private void Record(AuditActor actor, string action, string targetId, string? targetLabel, string? environmentId, JsonObject detail) =>
        audit.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, action, "service_account", targetId, targetLabel, environmentId, actor.Source, "allowed", null,
            detail.ToJsonString()));

    private SqliteTransaction Transaction() => PlatformDatabase.CurrentTransaction(connection)
        ?? throw new InvalidOperationException("a change of a service account runs in the shared transaction");

    private SqliteCommand Command(SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx ?? PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private object? Scalar(SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        return command.ExecuteScalar();
    }

    private void Execute(SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
