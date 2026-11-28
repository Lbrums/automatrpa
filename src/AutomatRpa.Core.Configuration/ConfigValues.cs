using System.Globalization;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Configuration;

/// <summary>A configuration value as the routes show it (RF-010).</summary>
/// <param name="EnvironmentId">Its environment.</param>
/// <param name="Name">Its name, an identifier of the flow language.</param>
/// <param name="ValueJson">Its value, JSON in the value encoding.</param>
/// <param name="Description">What it is for; optional.</param>
/// <param name="UpdatedBy">Who wrote it last.</param>
/// <param name="UpdatedAt">When, in Unix milliseconds.</param>
/// <param name="Version">Grows at every write.</param>
public sealed record ConfigValue(string EnvironmentId, string Name, string ValueJson, string? Description, string UpdatedBy, long UpdatedAt, long Version);

/// <summary>The Active Directory people log in with (RF-019, DEC-36, DEC-137): domain controllers reached over
/// LDAPS only, the naming context searched and the domain a bare login name belongs to.</summary>
/// <param name="Hosts">Domain controllers, tried in order: host names or addresses, never URLs.</param>
/// <param name="Port">The LDAPS port, 636 by default.</param>
/// <param name="BaseDn">Where people are searched, for example <c>DC=corp,DC=example</c>.</param>
/// <param name="Domain">The UPN suffix of a bare login name, for example <c>corp.example</c>.</param>
public sealed record DirectorySettings(IReadOnlyList<string> Hosts, int Port, string BaseDn, string Domain)
{
    /// <summary>Why the settings are not valid, or null.</summary>
    public string? Problem()
    {
        if (Hosts is not { Count: > 0 and <= 10 } || Hosts.Any(h => h is not { Length: > 0 and <= 253 } || h.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':'))))
        {
            return "hosts lists 1 to 10 domain controllers by name or address";
        }

        if (Port is < 1 or > 65535)
        {
            return "the port is from 1 to 65535";
        }

        if (BaseDn is not { Length: > 2 and <= 512 } || !BaseDn.Contains('=', StringComparison.Ordinal) || BaseDn.Any(char.IsControl))
        {
            return "the base DN is a distinguished name such as DC=corp,DC=example";
        }

        return Domain is { Length: > 0 and <= 253 } && Domain.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-')
            ? null
            : "the domain is a DNS name such as corp.example";
    }
}

/// <summary><see cref="IConfigValues"/> and its administration over <c>config_values</c> (RF-010, CA-010.6), and
/// <see cref="IRetentionSettings"/> over <c>settings</c> (DEC-79). Reads and writes in the caller's shared
/// transaction when one is open; the caller audits a write in that transaction.</summary>
public sealed class ConfigValues(SqliteConnection connection, TimeProvider clock) : IConfigValues, IRetentionSettings
{
    /// <summary>The settings keys of the three retention levels, in days.</summary>
    public static readonly IReadOnlyList<string> RetentionKeys = ["retention.data_days", "retention.detail_days", "retention.summary_days"];

    /// <summary>The largest configuration value, in UTF-8 bytes of its JSON (values are small and shared).</summary>
    public const int MaxValueBytes = 64 * 1024;

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> Values(string environmentId) =>
        List(environmentId).ToDictionary(v => v.Name, v => v.ValueJson, StringComparer.Ordinal);

    /// <summary>The values of an environment, by name.</summary>
    public IReadOnlyList<ConfigValue> List(string environmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        using var command = Command("""
            SELECT environment_id, name, value, description, updated_by, updated_at, version FROM config_values
            WHERE environment_id = @env ORDER BY name;
            """, ("@env", environmentId));
        var found = new List<ConfigValue>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            found.Add(new ConfigValue(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4), reader.GetInt64(5), reader.GetInt64(6)));
        }

        return found;
    }

    /// <summary>One value, or null.</summary>
    public ConfigValue? Get(string environmentId, string name) => List(environmentId).FirstOrDefault(v => v.Name == name);

    /// <summary>Creates or replaces a value; returns it, or null when <paramref name="expected"/> is given and is not
    /// the current version (0 for a value that does not exist yet).</summary>
    public ConfigValue? Put(string environmentId, string name, JsonNode? value, string? description, string by, long? expected = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (expected is { } version && (Get(environmentId, name)?.Version ?? 0) != version)
        {
            return null;
        }

        using (var command = Command("""
            INSERT INTO config_values (environment_id, name, value, description, updated_by, updated_at)
            VALUES (@env, @name, @value, @description, @by, @at)
            ON CONFLICT (environment_id, name) DO UPDATE SET value = excluded.value, description = excluded.description,
              updated_by = excluded.updated_by, updated_at = excluded.updated_at, version = version + 1;
            """, ("@env", environmentId), ("@name", name), ("@value", value?.ToJsonString() ?? "null"), ("@description", description), ("@by", by),
            ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds())))
        {
            command.ExecuteNonQuery();
        }

        return Get(environmentId, name)!;
    }

    /// <summary>Removes a value; false when there was none.</summary>
    public bool Delete(string environmentId, string name)
    {
        using var command = Command("DELETE FROM config_values WHERE environment_id = @env AND name = @name;", ("@env", environmentId), ("@name", name));
        return command.ExecuteNonQuery() > 0;
    }

    /// <inheritdoc />
    public RunRetention Retention(string environmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        TimeSpan Days(string key, TimeSpan fallback)
        {
            using var command = Command("SELECT value FROM settings WHERE scope_id = @env AND key = @key;", ("@env", environmentId), ("@key", key));
            return command.ExecuteScalar() is string text && JsonNode.Parse(text) is JsonValue v && v.TryGetValue<double>(out var days) && days >= 1
                ? TimeSpan.FromDays(days) : fallback;
        }

        var defaults = RunRetention.Default;
        return new RunRetention(Days(RetentionKeys[0], defaults.Data), Days(RetentionKeys[1], defaults.Detail), Days(RetentionKeys[2], defaults.Summary));
    }

    /// <summary>Sets a retention key of an environment, in whole days (at least 1).</summary>
    public void SetRetention(string environmentId, string key, int days, string by)
    {
        if (!RetentionKeys.Contains(key) || days < 1)
        {
            throw new ArgumentException("unknown retention key or days below 1", nameof(key));
        }

        using var command = Command("""
            INSERT INTO settings (scope_id, key, value, updated_by, updated_at) VALUES (@env, @key, @value, @by, @at)
            ON CONFLICT (scope_id, key) DO UPDATE SET value = excluded.value, updated_by = excluded.updated_by, updated_at = excluded.updated_at,
              version = version + 1;
            """, ("@env", environmentId), ("@key", key), ("@value", days.ToString(CultureInfo.InvariantCulture)), ("@by", by),
            ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()));
        command.ExecuteNonQuery();
    }

    /// <summary>The setting that keeps the audit trail's retention, for the installation (RF-020, DEC-135).</summary>
    public const string AuditRetentionKey = "audit.retention_days";

    /// <summary>How many days the audit trail keeps a record, or null to keep every record (the default, DEC-135).</summary>
    public int? AuditRetentionDays(string installationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        using var command = Command("SELECT value FROM settings WHERE scope_id = @scope AND key = @key;", ("@scope", installationId), ("@key", AuditRetentionKey));
        return command.ExecuteScalar() is string text && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days >= 1 ? days : null;
    }

    /// <summary>Sets the audit trail's retention in whole days, at least 30, or keeps every record with null, in the
    /// caller's transaction.</summary>
    /// <exception cref="ArgumentException">Fewer than 30 days.</exception>
    public void SetAuditRetention(string installationId, int? days, string by)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        if (days is < 30)
        {
            throw new ArgumentException("the audit trail keeps its records for at least 30 days", nameof(days));
        }

        using var command = days is null
            ? Command("DELETE FROM settings WHERE scope_id = @scope AND key = @key;", ("@scope", installationId), ("@key", AuditRetentionKey))
            : Command("""
                INSERT INTO settings (scope_id, key, value, updated_by, updated_at) VALUES (@scope, @key, @value, @by, @at)
                ON CONFLICT (scope_id, key) DO UPDATE SET value = excluded.value, updated_by = excluded.updated_by, updated_at = excluded.updated_at,
                  version = version + 1;
                """, ("@scope", installationId), ("@key", AuditRetentionKey), ("@value", days.Value.ToString(CultureInfo.InvariantCulture)), ("@by", by),
                ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()));
        command.ExecuteNonQuery();
    }

    /// <summary>The setting that turns self-approval of a promotion off, for the installation (RF-027, DEC-27).</summary>
    public const string SelfApprovalKey = "promotion.self_approval";

    /// <summary>Whether the requester of a promotion may approve it (DEC-27): yes unless the local CLI turned it off
    /// (the provisional default of RF-027).</summary>
    public bool SelfApprovalAllowed(string installationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        using var command = Command("SELECT value FROM settings WHERE scope_id = @scope AND key = @key;", ("@scope", installationId), ("@key", SelfApprovalKey));
        return command.ExecuteScalar() as string != "false";
    }

    /// <summary>Allows or refuses self-approval of a promotion, in the caller's transaction (RF-027, DEC-27).</summary>
    public void SetSelfApproval(string installationId, bool allowed, string by)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        using var command = Command("""
            INSERT INTO settings (scope_id, key, value, updated_by, updated_at) VALUES (@scope, @key, @value, @by, @at)
            ON CONFLICT (scope_id, key) DO UPDATE SET value = excluded.value, updated_by = excluded.updated_by, updated_at = excluded.updated_at,
              version = version + 1;
            """, ("@scope", installationId), ("@key", SelfApprovalKey), ("@value", allowed ? "true" : "false"), ("@by", by),
            ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()));
        command.ExecuteNonQuery();
    }

    /// <summary>The key of the directory settings in <c>settings</c>, scoped to the installation.</summary>
    public const string DirectoryKey = "identity.directory";

    /// <summary>The Active Directory settings, or null when people log in only with local accounts.</summary>
    public DirectorySettings? Directory(string installationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        using var command = Command("SELECT value FROM settings WHERE scope_id = @scope AND key = @key;", ("@scope", installationId), ("@key", DirectoryKey));
        if (command.ExecuteScalar() is not string text || JsonNode.Parse(text) is not JsonObject json)
        {
            return null;
        }

        return new DirectorySettings([.. (json["hosts"] as JsonArray ?? []).Select(h => (string)h!)], (int)json["port"]!, (string)json["baseDn"]!, (string)json["domain"]!);
    }

    /// <summary>Sets the directory, or removes it with null, in the caller's transaction.</summary>
    /// <exception cref="ArgumentException">The settings are not valid.</exception>
    public void SetDirectory(string installationId, DirectorySettings? settings, string by)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        if (settings?.Problem() is { } problem)
        {
            throw new ArgumentException(problem, nameof(settings));
        }

        using var command = settings is null
            ? Command("DELETE FROM settings WHERE scope_id = @scope AND key = @key;", ("@scope", installationId), ("@key", DirectoryKey))
            : Command("""
                INSERT INTO settings (scope_id, key, value, updated_by, updated_at) VALUES (@scope, @key, @value, @by, @at)
                ON CONFLICT (scope_id, key) DO UPDATE SET value = excluded.value, updated_by = excluded.updated_by, updated_at = excluded.updated_at,
                  version = version + 1;
                """, ("@scope", installationId), ("@key", DirectoryKey), ("@value", new JsonObject
            {
                ["hosts"] = new JsonArray([.. settings.Hosts.Select(h => (JsonNode)h)]),
                ["port"] = settings.Port,
                ["baseDn"] = settings.BaseDn,
                ["domain"] = settings.Domain,
            }.ToJsonString()), ("@by", by), ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()));
        command.ExecuteNonQuery();
    }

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
}
