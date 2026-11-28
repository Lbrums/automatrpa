using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Identity;

/// <summary>A role of a person in an environment, and optionally a folder (RF-019, DEC-37).</summary>
/// <param name="Role">One of <see cref="LocalUsers.Roles"/>.</param>
/// <param name="EnvironmentId">The environment's id.</param>
/// <param name="Environment">The environment's name.</param>
/// <param name="FolderId">The folder, or null for the whole environment.</param>
/// <param name="EnvironmentKind"><c>production</c> or <c>development</c>.</param>
/// <param name="FlowId">For a scope of a service account's token (CA-017.4, CA-019.5): the one flow it covers,
/// or null. A grant with a flow covers only a check that names that flow.</param>
public sealed record RoleGrant(string Role, string EnvironmentId, string Environment, string? FolderId, string EnvironmentKind = "production", string? FlowId = null)
{
    /// <summary>The prefix of the role of a token's scope: <c>scope:</c> and the one permission it gives.</summary>
    public const string ScopePrefix = "scope:";

    /// <summary>The scope (<paramref name="permission"/>, environment, flow or folder) of a service account's
    /// token as a grant: it gives that permission only, never a role (Q-AP.6).</summary>
    public static RoleGrant Scope(string permission, string environmentId, string environment, string environmentKind, string? flowId, string? folderId) =>
        new(ScopePrefix + permission, environmentId, environment, folderId, environmentKind, flowId);
}

/// <summary>The role grants of a person (<c>role_grants</c>), read anew on every request so a grant or a
/// revocation takes effect at once (RF-019).</summary>
public sealed class RoleGrants(SqliteConnection connection)
{
    /// <summary>The grants of <paramref name="userId"/>.</summary>
    public IReadOnlyList<RoleGrant> Of(string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = connection.CreateCommand();
            command.Transaction = PlatformDatabase.CurrentTransaction(connection);
            command.CommandText = """
                SELECT g.role, e.id, e.name, g.folder_id, e.kind FROM role_grants g JOIN environments e ON e.id = g.environment_id
                WHERE g.user_id = @user
                   OR g.group_sid IN (SELECT m.group_sid FROM directory_memberships m WHERE m.user_id = @user)
                ORDER BY e.name, g.role, g.folder_id;
                """;
            command.Parameters.AddWithValue("@user", userId);
            using var rows = command.ExecuteReader();
            var list = new List<RoleGrant>();
            while (rows.Read())
            {
                list.Add(new RoleGrant(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3), rows.GetString(4)));
            }

            return list;
        }
    }

    /// <summary>The grant <paramref name="id"/>, to a person or to a directory group, or null. The caller holds
    /// <c>PlatformDatabase.Gate</c>.</summary>
    public RoleGrantRecord? Find(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return Read("WHERE id = @id", ("@id", id)).SingleOrDefault();
    }

    /// <summary>Up to <paramref name="limit"/> grants to people and directory groups in <paramref name="environmentIds"/>, most recent first,
    /// after <paramref name="after"/>, of <paramref name="userId"/> when it is given.</summary>
    public IReadOnlyList<RoleGrantRecord> List(IReadOnlyCollection<string> environmentIds, string? userId, RoleGrantListPosition? after, int limit)
    {
        ArgumentNullException.ThrowIfNull(environmentIds);
        if (environmentIds.Count == 0)
        {
            return [];
        }

        var parameters = new List<(string, object)>();
        var names = new List<string>();
        foreach (var environment in environmentIds)
        {
            var name = "@e" + names.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            names.Add(name);
            parameters.Add((name, environment));
        }

        var where = $"WHERE environment_id IN ({string.Join(", ", names)})";
        if (userId is not null)
        {
            where += " AND user_id = @user";
            parameters.Add(("@user", userId));
        }

        if (after is not null)
        {
            where += " AND (granted_at < @at OR (granted_at = @at AND id < @id))";
            parameters.Add(("@at", after.GrantedAt));
            parameters.Add(("@id", after.Id));
        }

        return Read($"{where} ORDER BY granted_at DESC, id DESC LIMIT {limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}", [.. parameters]);
    }

    /// <summary>Whether <paramref name="userId"/> already holds <paramref name="role"/> in that environment and folder.</summary>
    public bool Exists(string userId, string role, string environmentId, string? folderId) =>
        Read("WHERE user_id = @user AND role = @role AND environment_id = @environment AND COALESCE(folder_id, '') = @folder",
            ("@user", userId), ("@role", role), ("@environment", environmentId), ("@folder", folderId ?? string.Empty)).Count > 0;

    /// <summary>Grants <paramref name="role"/> to a person, in the caller's shared transaction, which writes the
    /// audit record and commits (RF-019, RF-020). The caller has checked the role, the environment, the folder,
    /// the user and that the grant is new.</summary>
    /// <exception cref="InvalidOperationException">No shared transaction is open.</exception>
    public RoleGrantRecord Create(string userId, string role, string environmentId, string? folderId, string grantedBy, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(grantedBy);
        var tx = PlatformDatabase.CurrentTransaction(connection) ?? throw new InvalidOperationException("a grant is created inside a shared transaction");
        var id = Guid.CreateVersion7(at).ToString();
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO role_grants (id, user_id, role, environment_id, folder_id, granted_by, granted_at) VALUES (@id, @user, @role, @environment, @folder, @by, @at);
            """;
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@user", userId);
        command.Parameters.AddWithValue("@role", role);
        command.Parameters.AddWithValue("@environment", environmentId);
        command.Parameters.AddWithValue("@folder", (object?)folderId ?? DBNull.Value);
        command.Parameters.AddWithValue("@by", grantedBy);
        command.Parameters.AddWithValue("@at", at.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
        return Find(id)!;
    }

    /// <summary>Whether the directory group <paramref name="groupSid"/> already holds <paramref name="role"/> there.</summary>
    public bool GroupExists(string groupSid, string role, string environmentId, string? folderId) =>
        Read("WHERE group_sid = @group AND role = @role AND environment_id = @environment AND COALESCE(folder_id, '') = @folder",
            ("@group", groupSid), ("@role", role), ("@environment", environmentId), ("@folder", folderId ?? string.Empty)).Count > 0;

    /// <summary>Grants <paramref name="role"/> to the directory group <paramref name="groupSid"/> (DEC-36): its
    /// members hold it from their next login (CA-019.8). In the caller's shared transaction.</summary>
    /// <exception cref="InvalidOperationException">No shared transaction is open.</exception>
    public RoleGrantRecord CreateForGroup(string groupSid, string role, string environmentId, string? folderId, string grantedBy, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupSid);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(grantedBy);
        var tx = PlatformDatabase.CurrentTransaction(connection) ?? throw new InvalidOperationException("a grant is created inside a shared transaction");
        var id = Guid.CreateVersion7(at).ToString();
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO role_grants (id, group_sid, role, environment_id, folder_id, granted_by, granted_at) VALUES (@id, @group, @role, @environment, @folder, @by, @at);
            """;
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@group", groupSid);
        command.Parameters.AddWithValue("@role", role);
        command.Parameters.AddWithValue("@environment", environmentId);
        command.Parameters.AddWithValue("@folder", (object?)folderId ?? DBNull.Value);
        command.Parameters.AddWithValue("@by", grantedBy);
        command.Parameters.AddWithValue("@at", at.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
        return Find(id)!;
    }

    /// <summary>Removes the grant <paramref name="id"/>, in the caller's shared transaction.</summary>
    /// <exception cref="InvalidOperationException">No shared transaction is open.</exception>
    public bool Delete(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection) ?? throw new InvalidOperationException("a grant is removed inside a shared transaction");
        command.CommandText = "DELETE FROM role_grants WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id);
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>How many grants of the Administrator role on the whole of <paramref name="environmentId"/> (no
    /// folder) active people hold: the grants that keep the environment administrable.</summary>
    public long EnvironmentAdministrators(string environmentId)
    {
        ArgumentNullException.ThrowIfNull(environmentId);
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = """
            SELECT COUNT(*) FROM role_grants g JOIN users u ON u.id = g.user_id
            WHERE g.role = 'administrator' AND g.environment_id = @environment AND g.folder_id IS NULL AND u.status = 'active';
            """;
        command.Parameters.AddWithValue("@environment", environmentId);
        return (long)command.ExecuteScalar()!;
    }

    private List<RoleGrantRecord> Read(string tail, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = "SELECT id, user_id, role, environment_id, folder_id, granted_by, granted_at, group_sid FROM role_grants " + tail + ";";
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        using var rows = command.ExecuteReader();
        var list = new List<RoleGrantRecord>();
        while (rows.Read())
        {
            list.Add(new RoleGrantRecord(rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetString(1), rows.GetString(2), rows.GetString(3),
                rows.IsDBNull(4) ? null : rows.GetString(4), rows.GetString(5), rows.GetInt64(6), rows.IsDBNull(7) ? null : rows.GetString(7)));
        }

        return list;
    }
}

/// <summary>A role grant to a person as the public API shows it (RF-019, DEC-37; Data model, <c>role_grants</c>).</summary>
/// <param name="Id">The grant's id.</param>
/// <param name="UserId">The person.</param>
/// <param name="Role">One of <see cref="LocalUsers.Roles"/>.</param>
/// <param name="EnvironmentId">The environment's id.</param>
/// <param name="FolderId">The folder, or null for the whole environment.</param>
/// <param name="GrantedBy">Who granted it: the granting user's id, or the operating-system user of the setup.</param>
/// <param name="GrantedAt">When, in Unix milliseconds.</param>
/// <param name="GroupSid">For a grant to a directory group (DEC-36, CA-019.8): the group's SID, with
/// <paramref name="UserId"/> null.</param>
public sealed record RoleGrantRecord(string Id, string? UserId, string Role, string EnvironmentId, string? FolderId, string GrantedBy, long GrantedAt, string? GroupSid = null);

/// <summary>The keyset position of a grant list.</summary>
public sealed record RoleGrantListPosition(long GrantedAt, string Id);
