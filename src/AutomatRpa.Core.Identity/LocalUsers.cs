using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Identity;

/// <summary>A user as the public API shows it (RF-019; Data model, <c>users</c>): never the password hash.</summary>
/// <param name="Id">The user's id.</param>
/// <param name="Username">The login name.</param>
/// <param name="DisplayName">The person's name.</param>
/// <param name="Kind"><c>local</c> or <c>directory</c>.</param>
/// <param name="Status"><c>active</c> or <c>disabled</c>.</param>
/// <param name="CreatedAt">When it was created, in Unix milliseconds.</param>
/// <param name="LastLoginAt">The last successful login, in Unix milliseconds.</param>
/// <param name="Version">The row version (ETag).</param>
/// <param name="Email">The mail address that notifications go to (RF-015, DEC-43), or null.</param>
public sealed record UserRecord(
    string Id, string Username, string DisplayName, string Kind, string Status, long CreatedAt, long? LastLoginAt, long Version, string? Email = null);

/// <summary>The keyset position of a user list: after the user created at <paramref name="CreatedAt"/> with
/// <paramref name="Id"/>.</summary>
public sealed record UserListPosition(long CreatedAt, string Id);

/// <summary>Local users (RF-019): <c>users</c> and <c>role_grants</c>. Every change joins the caller's shared
/// transaction when one is open, and writes its audit record in it (RF-020).</summary>
public sealed partial class LocalUsers(SqliteConnection connection, IAuditTrail audit, TimeProvider clock)
{
    /// <summary>The six roles of RF-019, as <c>role_grants.role</c> stores them.</summary>
    public static IReadOnlyList<string> Roles { get; } = ["administrator", "developer", "approver", "operator", "reader", "auditor"];

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._@-]{1,63}\z")]
    private static partial Regex UsernamePattern();

    // A plain address only (RFC 5321 dot-atom on both sides): no display name, quotes, comments, spaces or line
    // breaks, so an address can never inject a header or a command into a notification mail (RF-015).
    [GeneratedRegex(@"\A[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+(\.[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+)*@[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+\z")]
    private static partial Regex EmailPattern();

    /// <summary>Whether <paramref name="email"/> is a plain mail address of at most 254 characters (RFC 5321), the
    /// only form a user's address takes (RF-015).</summary>
    public static bool ValidEmail(string? email) => email is { Length: <= 254 } && EmailPattern().IsMatch(email);

    /// <summary>How many users exist.</summary>
    public long Count()
    {
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = "SELECT COUNT(*) FROM users;";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Creates the first administrator (RF-019, UC-07): a local user with the Administrator role in
    /// every environment of the installation. Only the initial setup of the local CLI calls it (CA-019.6); it
    /// refuses when any user exists.</summary>
    /// <param name="username">The login name.</param>
    /// <param name="displayName">The person's name.</param>
    /// <param name="password">The password. The caller zeroes it.</param>
    /// <param name="environmentIds">The environments of the installation.</param>
    /// <param name="actor">Who runs the setup: the operating-system user of the local CLI.</param>
    /// <returns>The user's id.</returns>
    /// <exception cref="ArgumentException">A bad user name or password.</exception>
    /// <exception cref="InvalidOperationException">A user already exists.</exception>
    public string CreateFirstAdministrator(string username, string displayName, ReadOnlySpan<char> password, IReadOnlyCollection<string> environmentIds, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(environmentIds);
        ArgumentNullException.ThrowIfNull(actor);
        if (username is null || !UsernamePattern().IsMatch(username))
        {
            throw new ArgumentException("a user name has 2 to 64 letters, digits, '.', '_', '@' and '-', and starts with a letter or a digit", nameof(username));
        }

        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 200)
        {
            throw new ArgumentException("the display name has 1 to 200 characters", nameof(displayName));
        }

        if (environmentIds.Count == 0)
        {
            throw new ArgumentException("the installation has no environment yet", nameof(environmentIds));
        }

        var hash = PasswordHasher.Hash(password);
        var shared = PlatformDatabase.CurrentTransaction(connection);
        var tx = shared ?? PlatformDatabase.BeginShared(connection);
        try
        {
            if (Count() > 0)
            {
                throw new InvalidOperationException("the first administrator already exists");
            }

            var now = clock.GetUtcNow();
            var at = now.ToUnixTimeMilliseconds();
            var id = Guid.CreateVersion7(now).ToString();
            Execute(tx, """
                INSERT INTO users (id, username, display_name, kind, password_hash, created_at) VALUES (@id, @username, @display, 'local', @hash, @at);
                """, ("@id", id), ("@username", username), ("@display", displayName.Trim()), ("@hash", hash), ("@at", at));
            foreach (var environment in environmentIds)
            {
                Execute(tx, """
                    INSERT INTO role_grants (id, user_id, role, environment_id, granted_by, granted_at) VALUES (@id, @user, 'administrator', @environment, @by, @at);
                    """, ("@id", Guid.CreateVersion7(now).ToString()), ("@user", id), ("@environment", environment), ("@by", actor.Id ?? actor.Label), ("@at", at));
            }

            audit.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "user.create_first_administrator", "user", id, username, null, actor.Source, "allowed", null,
                new JsonObject { ["role"] = "administrator", ["environments"] = environmentIds.Count }.ToJsonString()));
            if (shared is null)
            {
                tx.Commit();
            }

            return id;
        }
        finally
        {
            if (shared is null)
            {
                tx.Dispose();
            }
        }
    }

    /// <summary>Whether <paramref name="username"/> is a valid login name.</summary>
    public static bool ValidUsername(string? username) => username is not null && UsernamePattern().IsMatch(username);

    /// <summary>Why <paramref name="displayName"/> is not acceptable, or null: at most 200 characters as given (the
    /// <c>maxLength</c> of the OpenAPI schema), at least one once trimmed (the stored value is trimmed), none of them a
    /// control character or a bidirectional embedding, override or isolate (U+202A to U+202E, U+2066 to U+2069), which
    /// could make a name read differently on screen (T-09).</summary>
    public static string? DisplayNameProblem(string? displayName)
    {
        var trimmed = displayName?.Trim();
        if (string.IsNullOrEmpty(trimmed) || displayName!.Length > 200)
        {
            return "the display name has 1 to 200 characters, and not only spaces";
        }

        return trimmed.Any(c => char.IsControl(c) || c is >= '‪' and <= '‮' or >= '⁦' and <= '⁩')
            ? "the display name has no control or bidirectional formatting characters"
            : null;
    }

    /// <summary>The user <paramref name="id"/>, or null. Reads in the caller's shared transaction when one is open;
    /// the caller holds <c>PlatformDatabase.Gate</c>.</summary>
    public UserRecord? Find(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return Read("WHERE id = @id", ("@id", id)).SingleOrDefault();
    }

    /// <summary>The user named <paramref name="username"/>, in any letter case, or null.</summary>
    public UserRecord? FindByUsername(string username)
    {
        ArgumentNullException.ThrowIfNull(username);
        return Read("WHERE username = @username", ("@username", username)).SingleOrDefault();
    }

    /// <summary>Whether a user named <paramref name="username"/> exists, in any letter case (<c>COLLATE NOCASE</c>).</summary>
    public bool Exists(string username)
    {
        ArgumentNullException.ThrowIfNull(username);
        return Read("WHERE username = @username", ("@username", username)).Count > 0;
    }

    /// <summary>Up to <paramref name="limit"/> users, most recent first (API specification, section 2.9), after
    /// <paramref name="after"/>.</summary>
    public IReadOnlyList<UserRecord> List(UserListPosition? after, int limit)
    {
        var take = limit.ToString(CultureInfo.InvariantCulture);
        return after is null
            ? Read($"ORDER BY created_at DESC, id DESC LIMIT {take}")
            : Read($"WHERE created_at < @at OR (created_at = @at AND id < @id) ORDER BY created_at DESC, id DESC LIMIT {take}", ("@at", after.CreatedAt),
                ("@id", after.Id));
    }

    /// <summary>Creates a local user without any role (RF-019: an Administrator creates users). Runs in the
    /// caller's shared transaction, which also writes the audit record and commits; the caller holds
    /// <c>PlatformDatabase.Gate</c> and has checked that the name is free.</summary>
    /// <param name="username">The login name.</param>
    /// <param name="displayName">The person's name.</param>
    /// <param name="passwordHash">The password's hash, from <see cref="PasswordHasher.Hash"/>, computed by the
    /// caller before it takes the gate: PBKDF2 never runs inside the write transaction.</param>
    /// <param name="email">The address notifications go to (RF-015), or null.</param>
    /// <returns>The new user.</returns>
    /// <exception cref="ArgumentException">A bad user name, display name or hash.</exception>
    /// <exception cref="InvalidOperationException">No shared transaction is open.</exception>
    public UserRecord CreateLocal(string username, string displayName, string passwordHash, string? email = null)
    {
        if (email is not null && !ValidEmail(email))
        {
            throw new ArgumentException("a mail address is a plain address such as name@example.test", nameof(email));
        }

        if (PasswordHasher.NeedsRehash(passwordHash))
        {
            throw new ArgumentException("the password hash is not one of this version", nameof(passwordHash));
        }

        if (!ValidUsername(username))
        {
            throw new ArgumentException("a user name has 2 to 64 letters, digits, '.', '_', '@' and '-', and starts with a letter or a digit", nameof(username));
        }

        if (DisplayNameProblem(displayName) is { } problem)
        {
            throw new ArgumentException(problem, nameof(displayName));
        }

        var tx = PlatformDatabase.CurrentTransaction(connection) ?? throw new InvalidOperationException("a user is created inside a shared transaction");
        var now = clock.GetUtcNow();
        var id = Guid.CreateVersion7(now).ToString();
        Execute(tx, """
            INSERT INTO users (id, username, display_name, email, kind, password_hash, created_at) VALUES (@id, @username, @display, @email, 'local', @hash, @at);
            """, ("@id", id), ("@username", username), ("@display", displayName.Trim()), ("@email", (object?)email ?? DBNull.Value), ("@hash", passwordHash),
            ("@at", now.ToUnixTimeMilliseconds()));
        return Find(id)!;
    }

    /// <summary>The display name an erased person keeps (DEC-156): the row stays, so that the records that point at
    /// it (runs, audit) keep their integrity, but nothing in it identifies the person any more.</summary>
    public const string ErasedDisplayName = "Erased user";

    /// <summary>Changes the display name, the mail address or the status of the person <paramref name="id"/> (RF-019,
    /// RNF-016, DEC-156): <c>disabled</c> refuses every login, session and token of the person from the next request,
    /// and ends the sessions and personal tokens at once; <c>active</c> lets the person in again. Runs in the
    /// caller's shared transaction, which writes the audit record and commits; the caller holds
    /// <c>PlatformDatabase.Gate</c>.</summary>
    /// <returns>The user as changed; null when it does not exist or was erased.</returns>
    /// <exception cref="ArgumentException">A bad display name, mail address or status.</exception>
    /// <exception cref="InvalidOperationException">No shared transaction is open.</exception>
    public UserRecord? Update(string id, string? displayName, bool changeDisplayName, string? email, bool changeEmail, string? status)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (status is not (null or "active" or "disabled"))
        {
            throw new ArgumentException("the status is active or disabled", nameof(status));
        }

        if (changeDisplayName && DisplayNameProblem(displayName) is { } problem)
        {
            throw new ArgumentException(problem, nameof(displayName));
        }

        if (changeEmail && email is not null && !ValidEmail(email))
        {
            throw new ArgumentException("a mail address is a plain address such as name@example.test", nameof(email));
        }

        var tx = PlatformDatabase.CurrentTransaction(connection) ?? throw new InvalidOperationException("a user is changed inside a shared transaction");
        if (Find(id) is not { } before || Erased(before))
        {
            return null;
        }

        Execute(tx, """
            UPDATE users SET display_name = CASE WHEN @changeName THEN @name ELSE display_name END,
              email = CASE WHEN @changeEmail THEN @email ELSE email END,
              status = COALESCE(@status, status), version = version + 1 WHERE id = @id;
            """, ("@changeName", changeDisplayName), ("@name", (object?)displayName?.Trim() ?? DBNull.Value), ("@changeEmail", changeEmail),
            ("@email", (object?)email ?? DBNull.Value), ("@status", (object?)status ?? DBNull.Value), ("@id", id));
        if (status == "disabled")
        {
            Execute(tx, "DELETE FROM sessions WHERE user_id = @id; DELETE FROM api_tokens WHERE owner_user_id = @id;", ("@id", id));
        }

        return Find(id);
    }

    /// <summary>Erases the personal data of <paramref name="id"/> (LGPD, RNF-016, DEC-156): the name, login name,
    /// mail address, password hash, directory SID, second-factor state, login failures, sessions, personal tokens,
    /// role grants, directory groups and notification rules of the person. The row stays, disabled, under a
    /// neutral name, because runs and the append-only audit trail refer to it (RF-020); the audit records already
    /// written keep what they recorded, within their retention. A directory person who logs in again becomes a
    /// new user. Runs in the caller's shared transaction; the caller removes the second-factor secret from the
    /// vault after the commit.</summary>
    /// <returns>The user before the erasure; null when it does not exist or was already erased.</returns>
    /// <exception cref="InvalidOperationException">No shared transaction is open.</exception>
    public UserRecord? Erase(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var tx = PlatformDatabase.CurrentTransaction(connection) ?? throw new InvalidOperationException("a user is erased inside a shared transaction");
        if (Find(id) is not { } before || Erased(before))
        {
            return null;
        }

        Execute(tx, """
            DELETE FROM sessions WHERE user_id = @id;
            DELETE FROM api_tokens WHERE owner_user_id = @id;
            DELETE FROM role_grants WHERE user_id = @id;
            DELETE FROM directory_memberships WHERE user_id = @id;
            DELETE FROM auth_login_failures WHERE user_id = @id;
            DELETE FROM notification_rules WHERE user_id = @id;
            UPDATE users SET username = @username, display_name = @name, email = NULL,
              password_hash = CASE WHEN kind = 'local' THEN '!erased' ELSE NULL END,
              directory_sid = CASE WHEN kind = 'directory' THEN 'erased:' || id ELSE NULL END,
              second_factor_secret = NULL, second_factor_state = NULL, second_factor_step = NULL,
              status = 'disabled', failed_attempts = 0, locked_until = NULL, last_login_at = NULL, version = version + 1
            WHERE id = @id;
            """, ("@id", id), ("@username", ErasedUsername(id)), ("@name", ErasedDisplayName));
        return before;
    }

    /// <summary>Whether <paramref name="user"/> was erased (DEC-156).</summary>
    public static bool Erased(UserRecord user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return user.Username == ErasedUsername(user.Id);
    }

    private static string ErasedUsername(string id) => "erased-" + id.Replace("-", string.Empty, StringComparison.Ordinal);

    /// <summary>The stored password hash of the local user <paramref name="id"/>, or null, so that the caller
    /// verifies a password with <see cref="PasswordHasher.Verify"/> outside the gate. It never leaves the core.</summary>
    public string? LocalPasswordHash(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = "SELECT password_hash FROM users WHERE id = @id AND kind = 'local';";
        command.Parameters.AddWithValue("@id", id);
        return command.ExecuteScalar() as string;
    }

    private List<UserRecord> Read(string tail, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = "SELECT id, username, display_name, kind, status, created_at, last_login_at, version, email FROM users " + tail + ";";
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        using var rows = command.ExecuteReader();
        var list = new List<UserRecord>();
        while (rows.Read())
        {
            list.Add(new UserRecord(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetInt64(5),
                rows.IsDBNull(6) ? null : rows.GetInt64(6), rows.GetInt64(7), rows.IsDBNull(8) ? null : rows.GetString(8)));
        }

        return list;
    }

    private void Execute(SqliteTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }
}
