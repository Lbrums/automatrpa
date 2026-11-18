using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Identity;

/// <summary>A role of a person in an environment, and optionally a folder (RF-019, DEC-37).</summary>
/// <param name="Role">One of <see cref="LocalUsers.Roles"/>.</param>
/// <param name="EnvironmentId">The environment's id.</param>
/// <param name="Environment">The environment's name.</param>
/// <param name="FolderId">The folder, or null for the whole environment.</param>
/// <param name="EnvironmentKind"><c>production</c> or <c>development</c>.</param>
public sealed record RoleGrant(string Role, string EnvironmentId, string Environment, string? FolderId, string EnvironmentKind = "production");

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
                WHERE g.user_id = @user ORDER BY e.name, g.role, g.folder_id;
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
}
