using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Configuration;

/// <summary><see cref="IEnvironmentKinds"/> from <c>environments</c> (RF-026). Reads in the caller's shared
/// transaction when one is open.</summary>
public sealed class EnvironmentKinds(SqliteConnection connection) : IEnvironmentKinds
{
    /// <inheritdoc />
    public bool IsDevelopment(string environmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = "SELECT kind FROM environments WHERE id = @id;";
        command.Parameters.AddWithValue("@id", environmentId);
        return command.ExecuteScalar() as string == "development";
    }
}
