using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Identity;

/// <summary>Local users (RF-019): <c>users</c> and <c>role_grants</c>. Every change joins the caller's shared
/// transaction when one is open, and writes its audit record in it (RF-020).</summary>
public sealed partial class LocalUsers(SqliteConnection connection, IAuditTrail audit, TimeProvider clock)
{
    /// <summary>The six roles of RF-019, as <c>role_grants.role</c> stores them.</summary>
    public static IReadOnlyList<string> Roles { get; } = ["administrator", "developer", "approver", "operator", "reader", "auditor"];

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._@-]{1,63}\z")]
    private static partial Regex UsernamePattern();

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
