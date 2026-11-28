using System.Globalization;
using System.Text;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Audit;

/// <summary>A record of the trail as the Auditor reads it (RF-020): every field the trail keeps, with the hash
/// of the chain, so an export can be checked away from the core.</summary>
/// <param name="Id">Its position in the trail.</param>
/// <param name="At">When, in Unix milliseconds (UTC).</param>
/// <param name="ActorKind">The kind of identity.</param>
/// <param name="ActorId">The identity's id, when it has one.</param>
/// <param name="ActorLabel">The identity's name at the time.</param>
/// <param name="Action">The action's code.</param>
/// <param name="TargetKind">The kind of the target.</param>
/// <param name="TargetId">The target's id.</param>
/// <param name="TargetLabel">The target's name at the time.</param>
/// <param name="EnvironmentId">The environment, or null for an action of the installation.</param>
/// <param name="Source">The interface, the API, the CLI, an agent or the core itself.</param>
/// <param name="SourceAddress">The client's network address, when known.</param>
/// <param name="Result"><c>allowed</c>, <c>denied</c> or <c>failed</c>.</param>
/// <param name="CorrelationId">The correlation id.</param>
/// <param name="DetailJson">The details, a JSON object.</param>
/// <param name="PreviousHash">The hash of the record before it.</param>
/// <param name="Hash">Its hash.</param>
public sealed record AuditRecord(
    long Id, long At, string ActorKind, string? ActorId, string ActorLabel, string Action, string? TargetKind, string? TargetId, string? TargetLabel,
    string? EnvironmentId, string Source, string? SourceAddress, string Result, string? CorrelationId, string DetailJson, string? PreviousHash, string Hash);

/// <summary>Which records to read. Every condition given must hold.</summary>
/// <param name="Environments">The environments whose records may be read.</param>
/// <param name="Installation">Whether the records without an environment may be read.</param>
/// <param name="Environment">Only this environment's records, when given.</param>
/// <param name="Action">The action, exact; ending with a dot, every action of that family.</param>
/// <param name="Actor">The identity's name at the time, exact.</param>
/// <param name="Result">The result.</param>
/// <param name="TargetKind">The kind of the target.</param>
/// <param name="TargetId">The target's id.</param>
/// <param name="From">From this moment, in Unix milliseconds, included.</param>
/// <param name="To">Until this moment, excluded.</param>
public sealed record AuditFilter(
    IReadOnlyCollection<string> Environments, bool Installation, string? Environment = null, string? Action = null, string? Actor = null, string? Result = null,
    string? TargetKind = null, string? TargetId = null, long? From = null, long? To = null);

/// <summary>Reads the audit trail for the Auditor (RF-020): newest first, page by page, or every matching record
/// oldest first for an export. Nothing here writes: the trail has no operation that changes or removes a record
/// (CA-020.2); only the retention purge removes, and it records itself.</summary>
public sealed class AuditQueries(SqliteConnection connection)
{
    private const string Columns = """
        id, at, actor_kind, actor_id, actor_label, action, target_kind, target_id, target_label, environment_id, source, source_address, result,
        correlation_id, detail, prev_hash, hash
        """;

    /// <summary>Up to <paramref name="limit"/> records, newest first, before the record <paramref name="before"/>.</summary>
    public IReadOnlyList<AuditRecord> List(AuditFilter filter, long? before, int limit)
    {
        ArgumentNullException.ThrowIfNull(filter);
        lock (PlatformDatabase.Gate(connection))
        {
            using var command = Command(filter, before, newestFirst: true);
            command.CommandText += $" LIMIT {limit.ToString(CultureInfo.InvariantCulture)}";
            return [.. Read(command)];
        }
    }

    /// <summary>Every matching record, oldest first, in pages read under the database gate one at a time, so
    /// a long export never holds it.</summary>
    public IEnumerable<AuditRecord> Export(AuditFilter filter, int page = 500)
    {
        ArgumentNullException.ThrowIfNull(filter);
        long after = 0;
        while (true)
        {
            List<AuditRecord> rows;
            lock (PlatformDatabase.Gate(connection))
            {
                using var command = Command(filter, null, newestFirst: false, after);
                command.CommandText += $" LIMIT {page.ToString(CultureInfo.InvariantCulture)}";
                rows = [.. Read(command)];
            }

            foreach (var row in rows)
            {
                yield return row;
            }

            if (rows.Count < page)
            {
                yield break;
            }

            after = rows[^1].Id;
        }
    }

    private SqliteCommand Command(AuditFilter filter, long? before, bool newestFirst, long after = 0)
    {
        var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        var where = new StringBuilder("WHERE (");
        var environments = filter.Environments.ToList();
        for (var i = 0; i < environments.Count; i++)
        {
            where.Append(i == 0 ? string.Empty : " OR ").Append(CultureInfo.InvariantCulture, $"environment_id = @env{i}");
            command.Parameters.AddWithValue($"@env{i}", environments[i]);
        }

        if (filter.Installation)
        {
            where.Append(environments.Count == 0 ? string.Empty : " OR ").Append("environment_id IS NULL");
        }

        if (environments.Count == 0 && !filter.Installation)
        {
            where.Append('0');
        }

        where.Append(')');
        void Condition(string sql, string name, object? value)
        {
            if (value is not null)
            {
                where.Append(" AND ").Append(sql);
                command.Parameters.AddWithValue(name, value);
            }
        }

        Condition("environment_id = @environment", "@environment", filter.Environment);
        if (filter.Action is { } action && action.EndsWith('.'))
        {
            Condition("substr(action, 1, length(@action)) = @action", "@action", action);
        }
        else
        {
            Condition("action = @action", "@action", filter.Action);
        }

        Condition("actor_label = @actor", "@actor", filter.Actor);
        Condition("result = @result", "@result", filter.Result);
        Condition("target_kind = @targetKind", "@targetKind", filter.TargetKind);
        Condition("target_id = @targetId", "@targetId", filter.TargetId);
        Condition("at >= @from", "@from", filter.From);
        Condition("at < @to", "@to", filter.To);
        Condition("id < @before", "@before", before);
        if (after > 0)
        {
            Condition("id > @after", "@after", after);
        }

        command.CommandText = $"SELECT {Columns} FROM audit_events {where} ORDER BY id {(newestFirst ? "DESC" : "ASC")}";
        return command;
    }

    private static IEnumerable<AuditRecord> Read(SqliteCommand command)
    {
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            string? Text(int i) => rows.IsDBNull(i) ? null : rows.GetString(i);
            yield return new AuditRecord(rows.GetInt64(0), rows.GetInt64(1), rows.GetString(2), Text(3), rows.GetString(4), rows.GetString(5), Text(6), Text(7),
                Text(8), Text(9), rows.GetString(10), Text(11), rows.GetString(12), Text(13), rows.GetString(14), Text(15), rows.GetString(16));
        }
    }
}
