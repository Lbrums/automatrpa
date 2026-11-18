using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Identity;

/// <summary>DEC-117 (provisional): every environment has at least one folder, so flows can be created before the
/// folder administration routes of the API arrive (<c>POST /folders</c>, DEC-37). The core gives an environment
/// without any folder one named <see cref="Name"/> when it starts operating; an environment that has folders is
/// left as it is. Folders belong to this module (Data model, identity and access).</summary>
public static class DefaultFolders
{
    /// <summary>The name of the folder created in an environment without any.</summary>
    public const string Name = "default";

    /// <summary>Creates the default folder in each of <paramref name="environmentIds"/> that has none; returns how
    /// many were created.</summary>
    public static int Ensure(SqliteConnection connection, IEnumerable<string> environmentIds, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(environmentIds);
        ArgumentNullException.ThrowIfNull(clock);
        var created = 0;
        lock (PlatformDatabase.Gate(connection))
        {
            foreach (var environment in environmentIds)
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = """
                    INSERT INTO folders (id, environment_id, name, created_at)
                    SELECT @id, @environment, @name, @at
                    WHERE NOT EXISTS (SELECT 1 FROM folders WHERE environment_id = @environment);
                    """;
                insert.Parameters.AddWithValue("@id", Guid.CreateVersion7(clock.GetUtcNow()).ToString());
                insert.Parameters.AddWithValue("@environment", environment);
                insert.Parameters.AddWithValue("@name", Name);
                insert.Parameters.AddWithValue("@at", clock.GetUtcNow().ToUnixTimeMilliseconds());
                created += insert.ExecuteNonQuery();
            }
        }

        return created;
    }
}
