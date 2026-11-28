using System.Globalization;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Configuration;

/// <summary>The allowed network destinations of each environment (RF-029, Data model <c>network_allowlist</c>;
/// DEC-141). The whole list of an environment is replaced at once, so its digest names one exact list. Entries for
/// one flow (<c>flow_id</c>) are not written: the slot rule of the operating system applies to every attempt of the
/// agent, so a flow-level restriction cannot be enforced there yet (DEC-141, limitation). Reads and writes in the
/// caller's shared transaction when one is open; the caller audits a write in that transaction (CA-029.3).</summary>
public sealed class NetworkAllowlists(SqliteConnection connection, TimeProvider clock) : INetworkAllowlists
{
    /// <summary>The largest list of one environment.</summary>
    public const int MaxEntries = 1000;

    /// <summary>The longest description.</summary>
    public const int MaxDescription = 200;

    /// <inheritdoc />
    public NetworkAllowlistSnapshot Allowed(string environmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = connection.CreateCommand();
            command.Transaction = PlatformDatabase.CurrentTransaction(connection);
            command.CommandText = "SELECT host, port, description FROM network_allowlist WHERE environment_id = @env AND flow_id IS NULL ORDER BY host, port;";
            command.Parameters.AddWithValue("@env", environmentId);
            using var rows = command.ExecuteReader();
            var list = new List<AllowedDestination>();
            while (rows.Read())
            {
                list.Add(new AllowedDestination(rows.GetString(0), rows.GetInt32(1), rows.IsDBNull(2) ? null : rows.GetString(2)));
            }

            return new NetworkAllowlistSnapshot(list, NetworkAllowlistDigest.Of(list));
        }
    }

    /// <summary>Why <paramref name="destinations"/> cannot be stored, or null when it can; the hosts must already be
    /// normalized.</summary>
    public static string? Problem(IReadOnlyList<AllowedDestination> destinations)
    {
        ArgumentNullException.ThrowIfNull(destinations);
        if (destinations.Count > MaxEntries)
        {
            return string.Create(CultureInfo.InvariantCulture, $"a list has at most {MaxEntries} destinations");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var destination in destinations)
        {
            if (NetworkAllowlistDigest.Normalize(destination.Host) != destination.Host)
            {
                return $"'{destination.Host}' is not a DNS name or an IP address";
            }

            if (destination.Port is < 1 or > 65535)
            {
                return "a port is from 1 to 65535";
            }

            if (destination.Description is { Length: > MaxDescription })
            {
                return string.Create(CultureInfo.InvariantCulture, $"a description has at most {MaxDescription} characters");
            }

            if (!seen.Add(string.Create(CultureInfo.InvariantCulture, $"{destination.Host}:{destination.Port}")))
            {
                return string.Create(CultureInfo.InvariantCulture, $"{destination.Host}:{destination.Port} appears twice");
            }
        }

        return null;
    }

    /// <summary>Replaces the list of <paramref name="environmentId"/> in the caller's shared transaction.</summary>
    /// <returns>The list before and the list after.</returns>
    /// <exception cref="ArgumentException">The list cannot be stored (see <see cref="Problem"/>).</exception>
    /// <exception cref="InvalidOperationException">No shared transaction is open.</exception>
    public (NetworkAllowlistSnapshot Before, NetworkAllowlistSnapshot After) Replace(string environmentId, IReadOnlyList<AllowedDestination> destinations, string by)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(by);
        if (Problem(destinations) is { } problem)
        {
            throw new ArgumentException(problem, nameof(destinations));
        }

        var transaction = PlatformDatabase.CurrentTransaction(connection) ?? throw new InvalidOperationException("the allowed list is replaced in the caller's shared transaction");
        var before = Allowed(environmentId);
        Execute(transaction, "DELETE FROM network_allowlist WHERE environment_id = @env AND flow_id IS NULL;", ("@env", environmentId));
        var now = clock.GetUtcNow();
        foreach (var destination in destinations)
        {
            Execute(transaction, """
                INSERT INTO network_allowlist (id, environment_id, flow_id, host, port, description, created_by, created_at)
                VALUES (@id, @env, NULL, @host, @port, @description, @by, @at);
                """, ("@id", Guid.CreateVersion7(now).ToString()), ("@env", environmentId), ("@host", destination.Host), ("@port", destination.Port),
                ("@description", destination.Description), ("@by", by), ("@at", now.ToUnixTimeMilliseconds()));
        }

        return (before, Allowed(environmentId));
    }

    private void Execute(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        command.ExecuteNonQuery();
    }
}
