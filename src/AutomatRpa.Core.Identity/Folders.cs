using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Identity;

/// <summary>A folder of an environment (DEC-37; Data model, <c>folders</c>): flat in v1 (Q-DM.4).</summary>
public sealed record Folder(string Id, string EnvironmentId, string Name);

/// <summary>Reads the folders that scope role grants and hold flows (DEC-37, CA-019.7). Reads join the caller's
/// shared transaction when one is open.</summary>
public sealed class Folders(SqliteConnection connection)
{
    /// <summary>The folder <paramref name="folderId"/>, or null.</summary>
    public Folder? Find(string folderId)
    {
        ArgumentNullException.ThrowIfNull(folderId);
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = "SELECT id, environment_id, name FROM folders WHERE id = @id;";
        command.Parameters.AddWithValue("@id", folderId);
        using var rows = command.ExecuteReader();
        return rows.Read() ? new Folder(rows.GetString(0), rows.GetString(1), rows.GetString(2)) : null;
    }

    /// <summary>The folders of <paramref name="environmentId"/>, by name.</summary>
    public IReadOnlyList<Folder> List(string environmentId)
    {
        ArgumentNullException.ThrowIfNull(environmentId);
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = "SELECT id, environment_id, name FROM folders WHERE environment_id = @environment ORDER BY name, id;";
        command.Parameters.AddWithValue("@environment", environmentId);
        using var rows = command.ExecuteReader();
        var folders = new List<Folder>();
        while (rows.Read())
        {
            folders.Add(new Folder(rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        }

        return folders;
    }
}
