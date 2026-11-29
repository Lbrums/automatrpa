using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Identity;

/// <summary>Durable local login, browser sessions and CLI person tokens (RF-019, RNF-002, DEC-112).
/// All changes, including failed attempts and their audits, commit together before returning (AP-05).
/// No HTTP dependency: the public API supplies origin, CSRF and rate-limit middleware.</summary>
public sealed class LocalAuthentication
{
    private static readonly string DummyHash = PasswordHasher.Hash("fake-dummy-password-not-a-user");
    private readonly SqliteConnection connection;
    private readonly IAuditTrail audit;
    private readonly TimeProvider clock;
    private readonly AuthenticationPolicy policy;

    /// <summary>Uses the identity module's connection and the audit trail sharing that connection.</summary>
    public LocalAuthentication(SqliteConnection connection, IAuditTrail audit, TimeProvider clock, AuthenticationPolicy? policy = null)
    {
        this.connection = connection ?? throw new ArgumentNullException(nameof(connection));
        this.audit = audit ?? throw new ArgumentNullException(nameof(audit));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        this.policy = policy ?? new AuthenticationPolicy();
        this.policy.Validate();
    }

    /// <summary>The idle time after which a browser session ends; a request that is not a background one renews
    /// it.</summary>
    public TimeSpan SessionIdle => policy.SessionIdle;

    /// <summary>Authenticates a local person, issuing either a browser cookie or a CLI bearer token.
    /// Passwords and raw credentials never enter audit records or database rows. A person whose second factor is on
    /// also gives the code of the moment (<paramref name="code"/>, DEC-144): without it the answer is
    /// <c>auth.second_factor_required</c>, and a wrong or reused code counts as a failed attempt (CA-019.3).</summary>
    public LoginResult Login(string username, ReadOnlySpan<char> password, bool personToken = false, string? code = null)
    {
        ArgumentNullException.ThrowIfNull(username);
        // A name that is not a local account goes to the directory, outside the gate (DEC-36, DEC-137). A local
        // account never does, so the local administrator logs in with the directory down (CA-019.9).
        if (Directory is { Configured: true } directory && username.Length is > 0 and <= 256)
        {
            string? kind;
            lock (PlatformDatabase.Gate(connection))
            {
                kind = Scalar("SELECT kind FROM users WHERE username = @name COLLATE NOCASE", ("@name", username)) as string;
            }

            if (kind != "local")
            {
                return DirectoryLogin(username, directory.Authenticate(username, password), personToken);
            }
        }

        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var now = clock.GetUtcNow();
            var user = Find("username = @value COLLATE NOCASE", username);
            // Do the same password work for unknown, disabled, non-local and locked identities.
            var valid = PasswordHasher.Verify(user?.Hash ?? DummyHash, password);
            var error = user?.LockedUntil > now.ToUnixTimeMilliseconds() ? "auth.account_locked" : "auth.invalid_credentials";
            if (user is null || user.Kind != "local" || user.Status != "active" || !valid || error == "auth.account_locked")
            {
                if (user is { Kind: "local", Status: "active" } && error != "auth.account_locked")
                {
                    error = Failed(user, now) ?? error;
                }

                Record(user?.Identity, "auth.login.failed", "denied", new { code = error });
                tx.Commit();
                return new(null, null, null, null, error);
            }

            // The second factor (DEC-144): asked once the password is right; a wrong or reused code is a failure.
            long? step = null;
            if (user.SecondFactor == "active")
            {
                if (string.IsNullOrEmpty(code))
                {
                    Record(user.Identity, "auth.login.failed", "denied", new { code = "auth.second_factor_required" });
                    tx.Commit();
                    return new(null, null, null, null, "auth.second_factor_required");
                }

                step = SecondFactors?.Match(user.Identity.Id, code, now);
                if (step is null || step <= user.SecondFactorStep)
                {
                    var refused = Failed(user, now) ?? "auth.invalid_credentials";
                    Record(user.Identity, "auth.login.failed", "denied", new { code = refused, secondFactor = true });
                    tx.Commit();
                    return new(null, null, null, null, refused);
                }

                Execute("UPDATE users SET second_factor_step = @step WHERE id = @id", ("@step", step), ("@id", user.Identity.Id));
            }

            Execute("UPDATE users SET failed_attempts = 0, locked_until = NULL, last_login_at = @at WHERE id = @id",
                ("@at", now.ToUnixTimeMilliseconds()), ("@id", user.Identity.Id));
            Execute("DELETE FROM auth_login_failures WHERE user_id = @id", ("@id", user.Identity.Id));
            if (PasswordHasher.NeedsRehash(user.Hash))
            {
                Execute("UPDATE users SET password_hash = @hash WHERE id = @id", ("@hash", PasswordHasher.Hash(password)), ("@id", user.Identity.Id));
            }

            var result = Issue(user.Identity, now, personToken, step is null ? new { } : new { secondFactor = true });
            tx.Commit();
            return result;
        }
    }

    // Counts a failed attempt of an active local account in the open transaction and locks it at the limit
    // (CA-019.3); returns auth.account_locked when it locked.
    private string? Failed(UserRow user, DateTimeOffset now)
    {
        Execute("DELETE FROM auth_login_failures WHERE user_id = @id AND (at <= @before OR @reset = 1)",
            ("@id", user.Identity.Id), ("@before", (now - policy.FailureWindow).ToUnixTimeMilliseconds()),
            ("@reset", user.LockedUntil is not null ? 1 : 0));
        Execute("INSERT INTO auth_login_failures (user_id, at) VALUES (@id, @at)",
            ("@id", user.Identity.Id), ("@at", now.ToUnixTimeMilliseconds()));
        var count = (long)Scalar("SELECT COUNT(*) FROM auth_login_failures WHERE user_id = @id", ("@id", user.Identity.Id))!;
        var until = count >= policy.FailureLimit ? (now + policy.Lockout).ToUnixTimeMilliseconds() : (long?)null;
        Execute("UPDATE users SET failed_attempts = @count, locked_until = @until WHERE id = @id",
            ("@count", count), ("@until", until), ("@id", user.Identity.Id));
        if (until is null)
        {
            return null;
        }

        Record(user.Identity, "auth.account.locked", "denied", new { lockedUntil = until });
        return "auth.account_locked";
    }

    /// <summary>Where the secrets of the second factor are kept and checked (the vault module, DEC-144); without
    /// it no one enables a second factor, and a person who has one cannot log in (fail closed). The core sets it once
    /// the vault opens.</summary>
    public ISecondFactorSecrets? SecondFactors { get; set; }

    /// <summary>The state of the person's second factor: <c>none</c>, <c>pending</c> or <c>active</c>; null for a
    /// person who is not a local account (the directory has its own).</summary>
    public string? SecondFactorState(string userId)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            var user = Find("id = @value", userId);
            return user is not { Kind: "local" } ? null : user.SecondFactor ?? "none";
        }
    }

    /// <summary>Starts the enrollment of the person's second factor (DEC-144): with the current password, a new
    /// secret replaces any earlier one and waits for its first code. Returns the secret, to show the person once
    /// (the caller zeroes it), or the stable error code.</summary>
    public (byte[]? Secret, string? Error) StartSecondFactor(string userId, ReadOnlySpan<char> password)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var user = Find("id = @value", userId);
            if (user is not { Kind: "local", Status: "active" })
            {
                return (null, "auth.local_user_required");
            }

            if (!PasswordHasher.Verify(user.Hash, password))
            {
                return (null, "auth.invalid_credentials");
            }

            if (user.SecondFactor == "active")
            {
                return (null, "auth.second_factor_active");
            }

            if (SecondFactors is null)
            {
                return (null, "auth.second_factor_unavailable");
            }

            // 160 bits, the length RFC 4226 recommends for HMAC-SHA-1.
            var secret = RandomNumberGenerator.GetBytes(20);
            SecondFactors.Store(userId, secret);
            Execute("UPDATE users SET second_factor_state = 'pending', second_factor_step = NULL, version = version + 1 WHERE id = @id", ("@id", userId));
            Record(user.Identity, "auth.second_factor.start", "allowed", new { });
            tx.Commit();
            return (secret, null);
        }
    }

    /// <summary>Turns the pending second factor on with its first code. Returns a stable error code, or null.</summary>
    public string? ConfirmSecondFactor(string userId, string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var user = Find("id = @value", userId);
            if (user is not { Kind: "local", Status: "active" })
            {
                return "auth.local_user_required";
            }

            if (user.SecondFactor != "pending")
            {
                return "auth.second_factor_not_pending";
            }

            if (SecondFactors?.Match(userId, code, clock.GetUtcNow()) is not { } step)
            {
                Record(user.Identity, "auth.second_factor.enable", "denied", new { code = "auth.second_factor_invalid" });
                tx.Commit();
                return "auth.second_factor_invalid";
            }

            Execute("UPDATE users SET second_factor_state = 'active', second_factor_step = @step, version = version + 1 WHERE id = @id",
                ("@step", step), ("@id", userId));
            Record(user.Identity, "auth.second_factor.enable", "allowed", new { });
            tx.Commit();
            return null;
        }
    }

    /// <summary>Turns the person's own second factor off, with the password and a code of the moment (or, while it
    /// is still pending, the password alone). Returns a stable error code, or null.</summary>
    public string? DisableSecondFactor(string userId, ReadOnlySpan<char> password, string? code)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var user = Find("id = @value", userId);
            if (user is not { Kind: "local", Status: "active" })
            {
                return "auth.local_user_required";
            }

            if (!PasswordHasher.Verify(user.Hash, password))
            {
                return "auth.invalid_credentials";
            }

            if (user.SecondFactor is null)
            {
                return "auth.second_factor_not_set";
            }

            var now = clock.GetUtcNow();
            if (user.SecondFactor == "active"
                && (string.IsNullOrEmpty(code) || SecondFactors?.Match(userId, code, now) is not { } step || step <= user.SecondFactorStep))
            {
                Record(user.Identity, "auth.second_factor.disable", "denied", new { code = "auth.second_factor_invalid" });
                tx.Commit();
                return "auth.second_factor_invalid";
            }

            Execute("UPDATE users SET second_factor_state = NULL, second_factor_step = NULL, version = version + 1 WHERE id = @id", ("@id", userId));
            Record(user.Identity, "auth.second_factor.disable", "allowed", new { });
            tx.Commit();
        }

        // After the commit: a secret left by a failure here opens nothing, since the account no longer asks for it.
        SecondFactors?.Remove(userId);
        return null;
    }

    /// <summary>An administrator turns off the second factor of a person who lost it (DEC-144), with the
    /// administrator as the actor of the record. False when the person is not a local account with one.</summary>
    public bool ResetSecondFactor(string userId, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var user = Find("id = @value", userId);
            if (user is not { Kind: "local", SecondFactor: not null })
            {
                return false;
            }

            Execute("UPDATE users SET second_factor_state = NULL, second_factor_step = NULL, version = version + 1 WHERE id = @id", ("@id", userId));
            audit.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "user.second_factor_reset", "user", user.Identity.Id, user.Identity.Username,
                null, actor.Source, "allowed", null, "{}"));
            tx.Commit();
        }

        SecondFactors?.Remove(userId);
        return true;
    }

    /// <summary>Issues the cookie or the person token of a login that succeeded, with its audit record, in the
    /// open transaction.</summary>
    private LoginResult Issue(AuthenticatedUser user, DateTimeOffset now, bool personToken, object loginDetail)
    {
        var secret = Base64Url(RandomNumberGenerator.GetBytes(32));
        var expires = now + (personToken ? policy.PersonTokenLifetime : policy.SessionIdle);
        string? csrf = null;
        string credential;
        if (personToken)
        {
            string prefix;
            do
            {
                prefix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            }
            while ((long)Scalar("SELECT COUNT(*) FROM api_tokens WHERE prefix = @prefix", ("@prefix", prefix))! != 0);
            credential = $"arp_{prefix}_{secret}";
            var id = Guid.CreateVersion7(now).ToString();
            Execute("""
                INSERT INTO api_tokens (id, owner_user_id, name, prefix, secret_hash, created_by, created_at, expires_at)
                VALUES (@id, @user, 'CLI login', @prefix, @hash, @user, @at, @expires)
                """, ("@id", id), ("@user", user.Id), ("@prefix", prefix), ("@hash", Hash(secret)),
                ("@at", now.ToUnixTimeMilliseconds()), ("@expires", expires.ToUnixTimeMilliseconds()));
            Record(user, "auth.token.issue", "allowed", new { tokenId = id });
        }
        else
        {
            credential = secret;
            csrf = Csrf(secret);
            Execute("""
                INSERT INTO sessions (id_hash, user_id, csrf_hash, created_at, last_activity_at, expires_at)
                VALUES (@hash, @user, @csrf, @at, @at, @expires)
                """, ("@hash", Hash(secret)), ("@user", user.Id), ("@csrf", Hash(csrf)),
                ("@at", now.ToUnixTimeMilliseconds()), ("@expires", expires.ToUnixTimeMilliseconds()));
            Record(user, "auth.login", "allowed", loginDetail);
        }
        return new(user, credential, csrf, expires, null);
    }

    /// <summary>The directory used for the names that are not local accounts (DEC-36); null for local logins
    /// only.</summary>
    public IDirectory? Directory { get; init; }

    /// <summary>Completes a login the directory answered: a refusal or an outage is audited and refused; an
    /// accepted person gets its user row (kind <c>directory</c>, by SID) and the groups it is in now, so its roles
    /// follow the groups at every login (CA-019.8). A disabled directory user stays refused.</summary>
    private LoginResult DirectoryLogin(string username, DirectoryLogin answer, bool personToken)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var now = clock.GetUtcNow();
            if (answer.Outcome != DirectoryOutcome.Authenticated || answer.Sid is null || answer.Username is null)
            {
                var code = answer.Outcome == DirectoryOutcome.Unavailable ? "auth.directory_unavailable" : "auth.invalid_credentials";
                audit.Append(new AuditEntry("system", null, "unknown", "auth.login.failed", "user", null, username.Length > 64 ? username[..64] : username, null, "api",
                    answer.Outcome == DirectoryOutcome.Unavailable ? "failed" : "denied", null, JsonSerializer.Serialize(new { code, directory = true })));
                tx.Commit();
                return new(null, null, null, null, code);
            }

            var bySid = Find("directory_sid = @value", answer.Sid);
            var byName = bySid is null ? Find("username = @value COLLATE NOCASE", answer.Username) : null;
            // A local account of the same name is never taken over by the directory.
            if (byName is not null || bySid is { Status: not "active" })
            {
                Record(bySid?.Identity ?? byName?.Identity, "auth.login.failed", "denied", new { code = "auth.invalid_credentials", directory = true });
                tx.Commit();
                return new(null, null, null, null, "auth.invalid_credentials");
            }

            var displayName = string.IsNullOrWhiteSpace(answer.DisplayName) ? answer.Username : answer.DisplayName.Length > 200 ? answer.DisplayName[..200] : answer.DisplayName;
            AuthenticatedUser user;
            if (bySid is null)
            {
                var id = Guid.CreateVersion7(now).ToString();
                Execute("INSERT INTO users (id, username, display_name, kind, directory_sid, created_at) VALUES (@id, @name, @display, 'directory', @sid, @at)",
                    ("@id", id), ("@name", answer.Username), ("@display", displayName), ("@sid", answer.Sid), ("@at", now.ToUnixTimeMilliseconds()));
                user = new AuthenticatedUser(id, answer.Username, displayName);
                Record(user, "user.directory_create", "allowed", new { sid = answer.Sid });
            }
            else
            {
                Execute("UPDATE users SET username = @name, display_name = @display WHERE id = @id",
                    ("@name", answer.Username), ("@display", displayName), ("@id", bySid.Identity.Id));
                user = bySid.Identity with { Username = answer.Username, DisplayName = displayName };
            }

            Execute("UPDATE users SET last_login_at = @at WHERE id = @id", ("@at", now.ToUnixTimeMilliseconds()), ("@id", user.Id));
            Execute("DELETE FROM directory_memberships WHERE user_id = @id", ("@id", user.Id));
            var groups = (answer.Groups ?? []).DistinctBy(g => g.Sid, StringComparer.OrdinalIgnoreCase).Take(1000).ToList();
            foreach (var group in groups)
            {
                Execute("INSERT INTO directory_memberships (user_id, group_sid, group_name, refreshed_at) VALUES (@id, @sid, @name, @at)",
                    ("@id", user.Id), ("@sid", group.Sid), ("@name", group.Name.Length > 256 ? group.Name[..256] : group.Name), ("@at", now.ToUnixTimeMilliseconds()));
            }

            var result = Issue(user, now, personToken, new { directory = true, groups = groups.Count });
            tx.Commit();
            return result;
        }
    }

    /// <summary>Resolves an active browser session. Background requests and event streams must pass false
    /// for <paramref name="foreground"/> so they cannot keep it alive (ADR-009).</summary>
    public AuthenticatedCredential? Session(string cookie, bool foreground)
    {
        if (!EncodedSecret(cookie))
        {
            return null;
        }

        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var now = clock.GetUtcNow();
            string id;
            long expires;
            using (var cmd = Command("SELECT user_id, expires_at FROM sessions WHERE id_hash = @hash AND revoked_at IS NULL", ("@hash", Hash(cookie))))
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read() || row.GetInt64(1) <= now.ToUnixTimeMilliseconds())
                {
                    return null;
                }

                id = row.GetString(0);
                expires = row.GetInt64(1);
            }

            var user = Find("id = @value", id);
            if (user is not { Status: "active" })
            {
                return null;
            }

            if (foreground)
            {
                expires = (now + policy.SessionIdle).ToUnixTimeMilliseconds();
                Execute("UPDATE sessions SET last_activity_at = @at, expires_at = @expires WHERE id_hash = @hash",
                    ("@at", now.ToUnixTimeMilliseconds()), ("@expires", expires), ("@hash", Hash(cookie)));
            }

            tx.Commit();
            return new(user.Identity, DateTimeOffset.FromUnixTimeMilliseconds(expires), Csrf(cookie));
        }
    }

    /// <summary>Resolves an active, unexpired CLI token against its owner's current status.</summary>
    public AuthenticatedCredential? PersonToken(string token)
    {
        var parts = token?.Split('_', 3);
        if (parts is not { Length: 3 } || parts[0] != "arp" || parts[1].Length != 16
            || !parts[1].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') || !EncodedSecret(parts[2]))
        {
            return null;
        }

        lock (PlatformDatabase.Gate(connection))
        {
            string id;
            long expires;
            using (var cmd = Command("SELECT owner_user_id, secret_hash, expires_at FROM api_tokens WHERE prefix = @prefix AND revoked_at IS NULL", ("@prefix", parts[1])))
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read() || row.IsDBNull(0) || row.GetInt64(2) <= clock.GetUtcNow().ToUnixTimeMilliseconds()
                    || !Equal(Hash(parts[2]), row.GetString(1)))
                {
                    return null;
                }

                id = row.GetString(0);
                expires = row.GetInt64(2);
            }

            var user = Find("id = @value", id);
            return user is { Status: "active" } ? new(user.Identity, DateTimeOffset.FromUnixTimeMilliseconds(expires), null) : null;
        }
    }

    /// <summary>The id of an active person token, for its revocation by the owner (DELETE /tokens/{tokenId}, API
    /// specification section 4.1); null when the token is not valid.</summary>
    public string? PersonTokenId(string token)
    {
        var parts = token?.Split('_', 3);
        if (parts is not { Length: 3 } || parts[0] != "arp" || !EncodedSecret(parts[2]))
        {
            return null;
        }

        lock (PlatformDatabase.Gate(connection))
        {
            using var cmd = Command("SELECT id, secret_hash FROM api_tokens WHERE prefix = @prefix AND revoked_at IS NULL", ("@prefix", parts[1]));
            using var row = cmd.ExecuteReader();
            return row.Read() && Equal(Hash(parts[2]), row.GetString(1)) ? row.GetString(0) : null;
        }
    }

    /// <summary>Revokes one person token of <paramref name="ownerUserId"/> at once and audits it in the same
    /// transaction (CA-019.4 for person tokens). False when the token is not the owner's or already revoked.</summary>
    public bool RevokePersonToken(string ownerUserId, string tokenId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUserId);
        ArgumentNullException.ThrowIfNull(tokenId);
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            if (Scalar("SELECT id FROM api_tokens WHERE id = @id AND owner_user_id = @owner AND revoked_at IS NULL", ("@id", tokenId), ("@owner", ownerUserId)) is not string)
            {
                return false;
            }

            Execute("UPDATE api_tokens SET revoked_at = @at WHERE id = @id", ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@id", tokenId));
            var user = Find("id = @value", ownerUserId);
            Record(user?.Identity, "auth.token.revoke", "allowed", new { tokenId });
            tx.Commit();
            return true;
        }
    }

    /// <summary>Checks the session-bound synchronizer with constant-time comparison (RNF-002, DEC-112).</summary>
    public static bool ValidCsrf(string cookie, string supplied) => EncodedSecret(cookie) && EncodedSecret(supplied) && Equal(Csrf(cookie), supplied);

    /// <summary>Revokes the current browser session and audits it in the same transaction.</summary>
    public bool Logout(string cookie)
    {
        if (!EncodedSecret(cookie))
        {
            return false;
        }

        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var id = Scalar("SELECT user_id FROM sessions WHERE id_hash = @hash AND revoked_at IS NULL", ("@hash", Hash(cookie))) as string;
            var user = id is null ? null : Find("id = @value", id);
            if (user is null)
            {
                return false;
            }

            Execute("UPDATE sessions SET revoked_at = @at WHERE id_hash = @hash", ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@hash", Hash(cookie)));
            Record(user.Identity, "auth.logout", "allowed", new { });
            tx.Commit();
            return true;
        }
    }

    /// <summary>Changes a local password and revokes every session and person token atomically (RF-019).
    /// Returns a stable error code, or null on success. The host authenticates the caller before calling.</summary>
    public string? ChangePassword(string userId, ReadOnlySpan<char> currentPassword, ReadOnlySpan<char> newPassword)
    {
        lock (PlatformDatabase.Gate(connection))
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            var user = Find("id = @value", userId);
            if (user is not { Kind: "local", Status: "active" })
            {
                return "auth.local_user_required";
            }

            if (!PasswordHasher.Verify(user.Hash, currentPassword))
            {
                return "auth.invalid_credentials";
            }

            if (PasswordHasher.Problem(newPassword) is not null)
            {
                return "auth.password_policy";
            }

            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            Execute("UPDATE users SET password_hash = @hash, version = version + 1 WHERE id = @id", ("@hash", PasswordHasher.Hash(newPassword)), ("@id", userId));
            Execute("UPDATE sessions SET revoked_at = @at WHERE user_id = @id AND revoked_at IS NULL", ("@at", now), ("@id", userId));
            Execute("UPDATE api_tokens SET revoked_at = @at WHERE owner_user_id = @id AND revoked_at IS NULL", ("@at", now), ("@id", userId));
            Record(user.Identity, "auth.password.change", "allowed", new { });
            tx.Commit();
            return null;
        }
    }

    private UserRow? Find(string predicate, string value)
    {
        using var cmd = Command($"""
            SELECT id, username, display_name, kind, status, password_hash, failed_attempts, locked_until, second_factor_state, second_factor_step
            FROM users WHERE {predicate}
            """, ("@value", value));
        using var row = cmd.ExecuteReader();
        return !row.Read() ? null : new(new(row.GetString(0), row.GetString(1), row.GetString(2)), row.GetString(3), row.GetString(4),
            row.IsDBNull(5) ? null : row.GetString(5), row.GetInt32(6), row.IsDBNull(7) ? null : row.GetInt64(7),
            row.IsDBNull(8) ? null : row.GetString(8), row.IsDBNull(9) ? null : row.GetInt64(9));
    }

    private void Record(AuthenticatedUser? user, string action, string result, object detail) => audit.Append(new AuditEntry(
        user is null ? "system" : "user", user?.Id, user?.Username ?? "unknown", action, "user", user?.Id, user?.Username,
        null, "api", result, null, JsonSerializer.Serialize(detail)));

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private object? Scalar(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        return command.ExecuteScalar();
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        command.ExecuteNonQuery();
    }

    private static bool EncodedSecret(string? text) => text is { Length: 43 } && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool Equal(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    private static string Csrf(string cookie) => Base64Url(HMACSHA256.HashData(Convert.FromBase64String(cookie.Replace('-', '+').Replace('_', '/') + "="), "automatrpa csrf v1"u8));
    private sealed record UserRow(AuthenticatedUser Identity, string Kind, string Status, string? Hash, int Failures, long? LockedUntil,
        string? SecondFactor, long? SecondFactorStep);
}
