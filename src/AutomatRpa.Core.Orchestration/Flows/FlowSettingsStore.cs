using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Flows;

/// <summary>The runtime settings of a flow as stored, with their resource version (the ETag of
/// <c>GET /flows/{id}/settings</c>).</summary>
/// <param name="Settings">The settings; the defaults when none were set.</param>
/// <param name="Version">The version of the <c>flow_settings</c> row; 0 when the flow has none yet.</param>
/// <param name="UpdatedBy">Who set them last, when they were set.</param>
/// <param name="UpdatedAt">When, in Unix milliseconds.</param>
public sealed record FlowSettingsState(FlowSettingsRecord Settings, long Version, string? UpdatedBy, long? UpdatedAt);

/// <summary>Reads and writes <c>flow_settings</c> (RF-008; ADR-005: the settings live outside the flow file, so the
/// operation changes them without a new version). The orchestration module owns the table (RNF-020). Every call
/// joins the caller's shared transaction (<c>PlatformDatabase.BeginShared</c>) when one is open, so a change and
/// its audit record commit together (RF-020); the caller holds the connection's gate.</summary>
public sealed class FlowSettingsStore(SqliteConnection connection, TimeProvider clock)
{
    /// <summary>The overlap policies (CA-008.5).</summary>
    public static IReadOnlyList<string> OverlapPolicies { get; } = ["allow", "queue", "drop"];

    /// <summary>The priorities (DEC-24).</summary>
    public static IReadOnlyList<string> Priorities { get; } = ["high", "normal", "low"];

    /// <summary>The settings of <paramref name="flowId"/>: the stored row, or the defaults with version 0.</summary>
    public FlowSettingsState Read(string flowId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        using var command = Command("""
            SELECT max_concurrent_runs, overlap_policy, max_queue_wait_ms, default_priority, version, updated_by, updated_at
            FROM flow_settings WHERE flow_id = @flow;
            """);
        command.Parameters.AddWithValue("@flow", flowId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return new FlowSettingsState(FlowSettingsRecord.Defaults, 0, null, null);
        }

        long? Number(int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);
        return new FlowSettingsState(new FlowSettingsRecord(Number(0), reader.GetString(1), Number(2), reader.GetString(3)), reader.GetInt64(4),
            reader.GetString(5), reader.GetInt64(6));
    }

    /// <summary>Replaces the settings of <paramref name="flowId"/>. Call it inside a shared transaction when the
    /// version check must hold until the commit.</summary>
    /// <param name="flowId">The flow, which must exist.</param>
    /// <param name="settings">The new settings.</param>
    /// <param name="expectedVersion">The version the change is based on (<c>If-Match</c>), 0 for a flow without
    /// settings yet; null to replace whatever is stored.</param>
    /// <param name="updatedBy">Label of the principal.</param>
    /// <returns>The stored settings, or null when <paramref name="expectedVersion"/> is stale.</returns>
    /// <exception cref="ArgumentException">A value is outside its range.</exception>
    public FlowSettingsState? Write(string flowId, FlowSettingsRecord settings, long? expectedVersion, string updatedBy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(updatedBy);
        if (settings.MaxConcurrentRuns is < 1)
        {
            throw new ArgumentException("the limit of concurrent runs is at least 1, or null", nameof(settings));
        }

        if (settings.MaxQueueWaitMs is < 1)
        {
            throw new ArgumentException("the maximum queue wait is at least 1 ms, or null", nameof(settings));
        }

        if (!OverlapPolicies.Contains(settings.OverlapPolicy) || !Priorities.Contains(settings.DefaultPriority))
        {
            throw new ArgumentException("the overlap policy is allow, queue or drop and the priority high, normal or low", nameof(settings));
        }

        if (expectedVersion is { } expected && Read(flowId).Version != expected)
        {
            return null;
        }

        using (var command = Command("""
            INSERT INTO flow_settings (flow_id, max_concurrent_runs, overlap_policy, max_queue_wait_ms, default_priority, updated_by, updated_at)
            VALUES (@flow, @limit, @policy, @wait, @priority, @by, @at)
            ON CONFLICT (flow_id) DO UPDATE SET
              max_concurrent_runs = excluded.max_concurrent_runs, overlap_policy = excluded.overlap_policy,
              max_queue_wait_ms = excluded.max_queue_wait_ms, default_priority = excluded.default_priority,
              updated_by = excluded.updated_by, updated_at = excluded.updated_at, version = flow_settings.version + 1;
            """))
        {
            command.Parameters.AddWithValue("@flow", flowId);
            command.Parameters.AddWithValue("@limit", (object?)settings.MaxConcurrentRuns ?? DBNull.Value);
            command.Parameters.AddWithValue("@policy", settings.OverlapPolicy);
            command.Parameters.AddWithValue("@wait", (object?)settings.MaxQueueWaitMs ?? DBNull.Value);
            command.Parameters.AddWithValue("@priority", settings.DefaultPriority);
            command.Parameters.AddWithValue("@by", updatedBy);
            command.Parameters.AddWithValue("@at", clock.GetUtcNow().ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        }

        return Read(flowId);
    }

    private SqliteCommand Command(string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        return command;
    }
}
