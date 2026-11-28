using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Flows;

/// <summary>A flow as the API shows it (Data model, <c>flows</c>, <c>flow_settings</c>).</summary>
/// <param name="Id">The flow's id.</param>
/// <param name="EnvironmentId">Its environment.</param>
/// <param name="FolderId">Its current folder, which authorizes everything of the flow (CA-019.7).</param>
/// <param name="Key">The key, the <c>id</c> of the document.</param>
/// <param name="Description">The description.</param>
/// <param name="ActiveVersion">The version that schedules and triggers run, when one is active.</param>
/// <param name="Settings">The runtime settings of the flow, when they were set.</param>
/// <param name="CreatedAt">Creation, in Unix milliseconds.</param>
/// <param name="ArchivedAt">Archival, in Unix milliseconds.</param>
/// <param name="Version">The resource version, also the ETag.</param>
public sealed record FlowRecord(
    string Id, string EnvironmentId, string FolderId, string Key, string? Description, FlowVersionRecord? ActiveVersion, FlowSettingsRecord? Settings,
    long CreatedAt, long? ArchivedAt, long Version);

/// <summary>The runtime settings of a flow (<c>flow_settings</c>; RF-008).</summary>
/// <param name="MaxConcurrentRuns">Most runs of the flow running at once under the policy <c>allow</c>; null for
/// no limit of the flow (the global limit only).</param>
/// <param name="OverlapPolicy"><c>allow</c>, <c>queue</c> or <c>drop</c> (CA-008.5).</param>
/// <param name="MaxQueueWaitMs">Longest wait in the queue before the run expires (CA-008.6); null for no limit.</param>
/// <param name="DefaultPriority">The priority of a trigger that gives none: <c>high</c>, <c>normal</c> or <c>low</c>.</param>
public sealed record FlowSettingsRecord(long? MaxConcurrentRuns, string OverlapPolicy, long? MaxQueueWaitMs, string DefaultPriority)
{
    /// <summary>The settings of a flow that has no <c>flow_settings</c> row: the column defaults of the data model
    /// (no limit of the flow, policy <c>queue</c>, no maximum wait, priority <c>normal</c>).</summary>
    public static FlowSettingsRecord Defaults { get; } = new(null, "queue", null, "normal");
}

/// <summary>A flow version (<c>flow_versions</c>); the content only when it was asked for.</summary>
public sealed record FlowVersionRecord(
    string Id, string FlowId, int Number, string ContentHash, string Origin, string? Message, string CreatedBy, long CreatedAt, string? Content);

/// <summary>Where a page of flows continues: after the flow created at <paramref name="CreatedAt"/> with
/// <paramref name="Id"/>, in the order newest first.</summary>
public sealed record FlowListPosition(long CreatedAt, string Id);

/// <summary>Reads flows and their versions for the API (RF-016, RF-025), from the orchestration module's own
/// tables (RNF-020). Reads join the caller's shared transaction when one is open.</summary>
public sealed class FlowQueries(SqliteConnection connection)
{
    private const string FlowColumns = """
        f.id, f.environment_id, f.folder_id, f.flow_key, f.description, f.created_at, f.archived_at, f.version,
        v.id, v.version_number, v.content_hash, v.origin, v.message, v.created_by, v.created_at,
        s.max_concurrent_runs, s.overlap_policy, s.max_queue_wait_ms, s.default_priority
        FROM flows f
        LEFT JOIN flow_versions v ON v.id = f.active_version_id
        LEFT JOIN flow_settings s ON s.flow_id = f.id
        """;

    /// <summary>The flow <paramref name="flowId"/>, or null.</summary>
    public FlowRecord? Flow(string flowId)
    {
        ArgumentNullException.ThrowIfNull(flowId);
        using var command = Command("SELECT " + FlowColumns + " WHERE f.id = @id;", ("@id", flowId));
        using var rows = command.ExecuteReader();
        return rows.Read() ? ReadFlow(rows) : null;
    }

    /// <summary>A page of the flows of <paramref name="environmentId"/>, newest first (API specification, section
    /// 2.9: keyset pagination, stable under inserts).</summary>
    /// <param name="environmentId">The environment.</param>
    /// <param name="folders">Only these folders; null for every folder of the environment.</param>
    /// <param name="folder">The folder filter of the query, if any.</param>
    /// <param name="keyContains">A substring of the key, if any.</param>
    /// <param name="after">Where the previous page ended.</param>
    /// <param name="limit">The size of the page.</param>
    public IReadOnlyList<FlowRecord> Flows(
        string environmentId, IReadOnlyCollection<string>? folders, string? folder, string? keyContains, FlowListPosition? after, int limit)
    {
        ArgumentNullException.ThrowIfNull(environmentId);
        if (folders is { Count: 0 })
        {
            return [];
        }

        var parameters = new List<(string, object?)> { ("@env", environmentId), ("@limit", limit) };
        var sql = "SELECT " + FlowColumns + " WHERE f.environment_id = @env";
        if (folders is not null)
        {
            var names = folders.Select((f, i) => "@folder" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            sql += " AND f.folder_id IN (" + string.Join(", ", names) + ")";
            parameters.AddRange(folders.Select((f, i) => (names[i], (object?)f)));
        }

        if (folder is not null)
        {
            sql += " AND f.folder_id = @onlyFolder";
            parameters.Add(("@onlyFolder", folder));
        }

        if (!string.IsNullOrEmpty(keyContains))
        {
            sql += " AND instr(f.flow_key, @q) > 0";
            parameters.Add(("@q", keyContains));
        }

        if (after is not null)
        {
            sql += " AND (f.created_at < @afterAt OR (f.created_at = @afterAt AND f.id < @afterId))";
            parameters.Add(("@afterAt", after.CreatedAt));
            parameters.Add(("@afterId", after.Id));
        }

        sql += " ORDER BY f.created_at DESC, f.id DESC LIMIT @limit;";
        using var command = Command(sql, [.. parameters]);
        using var rows = command.ExecuteReader();
        var list = new List<FlowRecord>();
        while (rows.Read())
        {
            list.Add(ReadFlow(rows));
        }

        return list;
    }

    /// <summary>The version <paramref name="versionId"/> with its content, or null.</summary>
    public FlowVersionRecord? Version(string versionId)
    {
        ArgumentNullException.ThrowIfNull(versionId);
        using var command = Command("""
            SELECT id, flow_id, version_number, content_hash, origin, message, created_by, created_at, content
            FROM flow_versions WHERE id = @id;
            """, ("@id", versionId));
        using var rows = command.ExecuteReader();
        return rows.Read() ? ReadVersion(rows, 0, rows.GetString(8)) : null;
    }

    /// <summary>The flow schema the version <paramref name="versionId"/> was validated against, or null.</summary>
    public string? SchemaVersion(string versionId)
    {
        ArgumentNullException.ThrowIfNull(versionId);
        using var command = Command("SELECT schema_version FROM flow_versions WHERE id = @id;", ("@id", versionId));
        return command.ExecuteScalar() as string;
    }

    /// <summary>A page of the versions of <paramref name="flowId"/>, newest first, without the content.</summary>
    /// <param name="flowId">The flow.</param>
    /// <param name="beforeNumber">Only the versions with a lower number: where the previous page ended.</param>
    /// <param name="limit">The size of the page.</param>
    public IReadOnlyList<FlowVersionRecord> Versions(string flowId, int? beforeNumber, int limit)
    {
        ArgumentNullException.ThrowIfNull(flowId);
        using var command = Command("""
            SELECT id, flow_id, version_number, content_hash, origin, message, created_by, created_at
            FROM flow_versions WHERE flow_id = @flow AND (@before IS NULL OR version_number < @before)
            ORDER BY version_number DESC LIMIT @limit;
            """, ("@flow", flowId), ("@before", beforeNumber), ("@limit", limit));
        using var rows = command.ExecuteReader();
        var list = new List<FlowVersionRecord>();
        while (rows.Read())
        {
            list.Add(ReadVersion(rows, 0, null));
        }

        return list;
    }

    private static FlowRecord ReadFlow(SqliteDataReader rows)
    {
        string? Text(int i) => rows.IsDBNull(i) ? null : rows.GetString(i);
        long? Number(int i) => rows.IsDBNull(i) ? null : rows.GetInt64(i);
        var active = rows.IsDBNull(8) ? null : new FlowVersionRecord(
            rows.GetString(8), rows.GetString(0), rows.GetInt32(9), rows.GetString(10), rows.GetString(11), Text(12), rows.GetString(13), rows.GetInt64(14), null);
        var settings = rows.IsDBNull(16) ? null : new FlowSettingsRecord(Number(15), rows.GetString(16), Number(17), rows.GetString(18));
        return new FlowRecord(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), Text(4), active, settings,
            rows.GetInt64(5), Number(6), rows.GetInt64(7));
    }

    private static FlowVersionRecord ReadVersion(SqliteDataReader rows, int at, string? content) => new(
        rows.GetString(at), rows.GetString(at + 1), rows.GetInt32(at + 2), rows.GetString(at + 3), rows.GetString(at + 4),
        rows.IsDBNull(at + 5) ? null : rows.GetString(at + 5), rows.GetString(at + 6), rows.GetInt64(at + 7), content);

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }
}
