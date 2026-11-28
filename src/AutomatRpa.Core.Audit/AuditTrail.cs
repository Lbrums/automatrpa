using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Audit;

/// <summary><see cref="IAuditTrail"/>: <c>audit_events</c>, written in the caller's shared transaction (Data model,
/// section 6). Each record carries the hash of the one before it and its own (P1, provisional default of the Data
/// model): the hash is SHA-256 over the previous hash and every field, each length-prefixed, so changing,
/// removing or reordering a record breaks the chain from there on. After a purge the chain continues from the
/// hash kept in <c>audit_anchors</c>.</summary>
public sealed class AuditTrail(SqliteConnection connection, TimeProvider clock) : IAuditTrail
{
    private static readonly string[] ActorKinds = ["user", "service_account", "system", "os_user", "agent"];
    private static readonly string[] Sources = ["ui", "api", "cli", "agent", "system"];
    private static readonly string[] Results = ["allowed", "denied", "failed"];

    /// <inheritdoc />
    public long Append(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // A record of a request takes the request's origin: the interface or the API, with the client's address (RF-020).
        if (AuditOrigin.Current is { } origin && entry.Source is "api" or "ui")
        {
            entry = entry with { Source = origin.Source, SourceAddress = entry.SourceAddress ?? origin.Address, CorrelationId = entry.CorrelationId ?? origin.CorrelationId };
            if (entry.Action == AuditEvents.Denied)
            {
                origin.DeniedRecorded = true;
            }
        }

        if (AuditOrigin.Current is { ServiceAccountId: { } account } && entry.ActorKind == "user" && entry.ActorId == account)
        {
            entry = entry with { ActorKind = "service_account" };
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(entry.ActorLabel);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Action);
        // Every record is complete and of an action of the catalog (CA-020.1).
        if (AuditEvents.Problem(entry) is { } problem)
        {
            throw new ArgumentException(problem, nameof(entry));
        }

        Check(entry.ActorKind, ActorKinds, nameof(entry.ActorKind));
        Check(entry.Source, Sources, nameof(entry.Source));
        Check(entry.Result, Results, nameof(entry.Result));
        if (JsonNode.Parse(entry.DetailJson) is not JsonObject)
        {
            throw new ArgumentException("the detail of an audit record is a JSON object", nameof(entry));
        }

        var transaction = PlatformDatabase.CurrentTransaction(connection)
            ?? throw new InvalidOperationException("an audit record is written in the shared transaction of the change it records");
        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var previous = PreviousHash(transaction);
        var hash = Hash(previous, at, entry);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO audit_events (at, actor_kind, actor_id, actor_label, action, target_kind, target_id, target_label, environment_id,
                                      source, source_address, result, correlation_id, detail, prev_hash, hash)
            VALUES (@at, @actorKind, @actorId, @actorLabel, @action, @targetKind, @targetId, @targetLabel, @environment,
                    @source, @address, @result, @correlation, @detail, @prev, @hash)
            RETURNING id;
            """;
        Add(command, "@at", at);
        Add(command, "@actorKind", entry.ActorKind);
        Add(command, "@actorId", entry.ActorId);
        Add(command, "@actorLabel", entry.ActorLabel);
        Add(command, "@action", entry.Action);
        Add(command, "@targetKind", entry.TargetKind);
        Add(command, "@targetId", entry.TargetId);
        Add(command, "@targetLabel", entry.TargetLabel);
        Add(command, "@environment", entry.EnvironmentId);
        Add(command, "@source", entry.Source);
        Add(command, "@address", entry.SourceAddress);
        Add(command, "@result", entry.Result);
        Add(command, "@correlation", entry.CorrelationId);
        Add(command, "@detail", entry.DetailJson);
        Add(command, "@prev", previous);
        Add(command, "@hash", hash);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>The retention purge (RF-020, DEC-135), in the caller's shared transaction: removes every record
    /// written before <paramref name="before"/>, keeps the last removed hash in <c>audit_anchors</c> so the chain
    /// goes on, and records the purge itself. The trail's trigger lets a delete through only while the
    /// <c>audit_purge</c> mark is up, and the mark comes down in the same transaction.</summary>
    /// <param name="before">Unix milliseconds: records strictly older go.</param>
    /// <param name="actor">Who purges: the core itself.</param>
    /// <returns>How many records were removed.</returns>
    public long Purge(long before, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var transaction = PlatformDatabase.CurrentTransaction(connection)
            ?? throw new InvalidOperationException("the audit trail is purged inside a shared transaction");
        long? last;
        string? lastHash;
        using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = "SELECT id, hash FROM audit_events WHERE at < @before ORDER BY id DESC LIMIT 1;";
            find.Parameters.AddWithValue("@before", before);
            using var row = find.ExecuteReader();
            (last, lastHash) = row.Read() ? (row.GetInt64(0), row.GetString(1)) : ((long?)null, (string?)null);
        }

        if (last is null)
        {
            return 0;
        }

        long removed;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO maintenance_flags (name, on_) VALUES ('audit_purge', 1) ON CONFLICT (name) DO UPDATE SET on_ = 1;
                DELETE FROM audit_events WHERE id <= @last;
                """;
            command.Parameters.AddWithValue("@last", last.Value);
            removed = command.ExecuteNonQuery() - 1;
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE maintenance_flags SET on_ = 0 WHERE name = 'audit_purge';
                INSERT INTO audit_anchors (last_purged_id, last_purged_hash, purged_at, purged_by) VALUES (@last, @hash, @at, @by);
                """;
            command.Parameters.AddWithValue("@last", last.Value);
            command.Parameters.AddWithValue("@hash", lastHash);
            command.Parameters.AddWithValue("@at", clock.GetUtcNow().ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@by", actor.Label);
            command.ExecuteNonQuery();
        }

        Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "audit.purge", "audit_trail", null, null, null, actor.Source, "allowed", null,
            new JsonObject { ["removed"] = removed, ["last_purged_id"] = last.Value, ["before"] = before }.ToJsonString()));
        return removed;
    }

    /// <summary>Checks the chain of every record still in the trail.</summary>
    /// <returns>The id of the first record whose hash does not match, or null when the chain holds.</returns>
    public long? FirstBroken()
    {
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = """
            SELECT id, at, actor_kind, actor_id, actor_label, action, target_kind, target_id, target_label, environment_id,
                   source, result, correlation_id, detail, prev_hash, hash, source_address
            FROM audit_events ORDER BY id;
            """;
        using var rows = command.ExecuteReader();
        string? expectedPrevious = null;
        var first = true;
        while (rows.Read())
        {
            string? Text(int i) => rows.IsDBNull(i) ? null : rows.GetString(i);
            var entry = new AuditEntry(rows.GetString(2), Text(3), rows.GetString(4), rows.GetString(5), Text(6), Text(7), Text(8), Text(9),
                rows.GetString(10), rows.GetString(11), Text(12), rows.GetString(13), Text(16));
            var previous = Text(14);
            // The first record left after a purge links to the anchor, which this check takes as given.
            if ((!first && previous != expectedPrevious) || Hash(previous, rows.GetInt64(1), entry) != Text(15))
            {
                return rows.GetInt64(0);
            }

            expectedPrevious = Text(15);
            first = false;
        }

        return null;
    }

    private string? PreviousHash(SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT coalesce(
              (SELECT hash FROM audit_events ORDER BY id DESC LIMIT 1),
              (SELECT last_purged_hash FROM audit_anchors ORDER BY id DESC LIMIT 1));
            """;
        return command.ExecuteScalar() as string;
    }

    private static string Hash(string? previous, long at, AuditEntry entry)
    {
        using var buffer = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        string?[] fields =
        [
            previous, at.ToString(CultureInfo.InvariantCulture), entry.ActorKind, entry.ActorId, entry.ActorLabel, entry.Action, entry.TargetKind,
            entry.TargetId, entry.TargetLabel, entry.EnvironmentId, entry.Source, entry.Result, entry.CorrelationId, entry.DetailJson,
        ];
        // The address joins the hash only when there is one, so the records written before it was kept still check.
        foreach (var field in entry.SourceAddress is null ? fields : [.. fields, entry.SourceAddress])
        {
            // -1 marks a null field, so null and the empty text differ.
            var bytes = field is null ? [] : Encoding.UTF8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, field is null ? -1 : bytes.Length);
            buffer.Write(length);
            buffer.Write(bytes);
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    private static void Check(string value, string[] allowed, string name)
    {
        if (!allowed.Contains(value, StringComparer.Ordinal))
        {
            throw new ArgumentException($"'{value}' is not one of {string.Join(", ", allowed)}", name);
        }
    }

    private static void Add(SqliteCommand command, string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
}
