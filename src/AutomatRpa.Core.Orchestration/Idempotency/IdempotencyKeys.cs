using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Idempotency;

/// <summary>The idempotency key of a creation request (CA-017.2; API specification, section 2.6).</summary>
/// <param name="Scope">The principal and the route family, <c>user:&lt;id&gt;:&lt;family&gt;</c>: a key belongs to its
/// caller.</param>
/// <param name="Key">The <c>Idempotency-Key</c> header.</param>
/// <param name="RequestHash">Hash of the request: the same key with another request is refused.</param>
/// <param name="Lifetime">How long the key holds (at least 24 hours, provisional).</param>
public sealed record IdempotencyClaim(string Scope, string Key, string RequestHash, TimeSpan Lifetime);

/// <summary>The idempotency key was used before with another request (<c>idempotency_key_reused</c>).</summary>
public sealed class IdempotencyKeyReusedException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public IdempotencyKeyReusedException()
        : base("the idempotency key was used with another request")
    {
    }

    /// <summary>Creates the exception.</summary>
    public IdempotencyKeyReusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public IdempotencyKeyReusedException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>Idempotent creation (API specification, section 2.6; CA-017.2; Data model, section 6.5): the one
/// mechanism over <c>idempotency_keys</c> for every creation route (runs, flows, flow versions). The key is
/// written in the same transaction as the resource it points to; a live key with the same request returns that
/// resource, with another request it is refused; an expired key is forgotten.</summary>
public sealed class IdempotencyKeys(SqliteConnection connection, TimeProvider clock)
{
    /// <summary>The resource an unexpired <paramref name="claim"/> already created, or null when the key is free.
    /// Reads in <paramref name="transaction"/>, or the caller's shared transaction when it is null.</summary>
    /// <exception cref="IdempotencyKeyReusedException">The key was used with another request.</exception>
    public string? Claimed(IdempotencyClaim claim, SqliteTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(claim);
        using var command = connection.CreateCommand();
        command.Transaction = transaction ?? PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = "SELECT request_hash, resource_id FROM idempotency_keys WHERE scope = @scope AND key = @key AND expires_at > @now;";
        command.Parameters.AddWithValue("@scope", claim.Scope);
        command.Parameters.AddWithValue("@key", claim.Key);
        command.Parameters.AddWithValue("@now", clock.GetUtcNow().ToUnixTimeMilliseconds());
        using var rows = command.ExecuteReader();
        if (!rows.Read())
        {
            return null;
        }

        return rows.GetString(0) == claim.RequestHash ? rows.GetString(1) : throw new IdempotencyKeyReusedException();
    }

    /// <summary>Records <paramref name="claim"/> for the resource created in <paramref name="transaction"/>,
    /// replacing an expired row of the same key.</summary>
    public void Record(IdempotencyClaim claim, string resourceKind, string resourceId, SqliteTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
        ArgumentNullException.ThrowIfNull(transaction);
        var now = clock.GetUtcNow();
        using (var expired = connection.CreateCommand())
        {
            expired.Transaction = transaction;
            expired.CommandText = "DELETE FROM idempotency_keys WHERE scope = @scope AND key = @key;";
            expired.Parameters.AddWithValue("@scope", claim.Scope);
            expired.Parameters.AddWithValue("@key", claim.Key);
            expired.ExecuteNonQuery();
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO idempotency_keys (scope, key, request_hash, resource_kind, resource_id, created_at, expires_at)
            VALUES (@scope, @key, @hash, @kind, @resource, @at, @expires);
            """;
        command.Parameters.AddWithValue("@scope", claim.Scope);
        command.Parameters.AddWithValue("@key", claim.Key);
        command.Parameters.AddWithValue("@hash", claim.RequestHash);
        command.Parameters.AddWithValue("@kind", resourceKind);
        command.Parameters.AddWithValue("@resource", resourceId);
        command.Parameters.AddWithValue("@at", now.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("@expires", (now + claim.Lifetime).ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
    }
}
