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
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.ActorLabel);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Action);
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
                    @source, NULL, @result, @correlation, @detail, @prev, @hash)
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
        Add(command, "@result", entry.Result);
        Add(command, "@correlation", entry.CorrelationId);
        Add(command, "@detail", entry.DetailJson);
        Add(command, "@prev", previous);
        Add(command, "@hash", hash);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Checks the chain of every record still in the trail.</summary>
    /// <returns>The id of the first record whose hash does not match, or null when the chain holds.</returns>
    public long? FirstBroken()
    {
        using var command = connection.CreateCommand();
        command.Transaction = PlatformDatabase.CurrentTransaction(connection);
        command.CommandText = """
            SELECT id, at, actor_kind, actor_id, actor_label, action, target_kind, target_id, target_label, environment_id,
                   source, result, correlation_id, detail, prev_hash, hash
            FROM audit_events ORDER BY id;
            """;
        using var rows = command.ExecuteReader();
        string? expectedPrevious = null;
        var first = true;
        while (rows.Read())
        {
            string? Text(int i) => rows.IsDBNull(i) ? null : rows.GetString(i);
            var entry = new AuditEntry(rows.GetString(2), Text(3), rows.GetString(4), rows.GetString(5), Text(6), Text(7), Text(8), Text(9),
                rows.GetString(10), rows.GetString(11), Text(12), rows.GetString(13));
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
        foreach (var field in new[]
        {
            previous, at.ToString(CultureInfo.InvariantCulture), entry.ActorKind, entry.ActorId, entry.ActorLabel, entry.Action, entry.TargetKind,
            entry.TargetId, entry.TargetLabel, entry.EnvironmentId, entry.Source, entry.Result, entry.CorrelationId, entry.DetailJson,
        })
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
