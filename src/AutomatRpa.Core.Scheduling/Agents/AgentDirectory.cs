using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Scheduling.Agents;

/// <summary>An agent as the public API names it: its environment and its name.</summary>
public sealed record AgentEntry(string Id, string EnvironmentId, string Name);

/// <summary>Reads of the <c>agents</c> table, which this module owns (Data model, section 5), for the API's
/// attempt details and the authorization of agent notices (ADR-009, RNF-020). The caller holds the gate of the
/// connection.</summary>
public static class AgentDirectory
{
    /// <summary>The agents among <paramref name="ids"/> that exist, by id.</summary>
    public static IReadOnlyDictionary<string, AgentEntry> Of(SqliteConnection connection, IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(ids);
        var found = new Dictionary<string, AgentEntry>(StringComparer.Ordinal);
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT environment_id, name FROM agents WHERE id = @id;";
            command.Parameters.AddWithValue("@id", id);
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                found[id] = new AgentEntry(id, reader.GetString(0), reader.GetString(1));
            }
        }

        return found;
    }
}
