using System.Globalization;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Flows;

/// <summary>A promotion request (<c>promotion_requests</c>; RF-027).</summary>
/// <param name="Id">The request's id.</param>
/// <param name="FlowId">The flow in the target environment, or the source flow until the first promotion creates it.</param>
/// <param name="SourceVersionId">The tested version in the source environment.</param>
/// <param name="TargetVersionId">The copy in the target environment, once approved.</param>
/// <param name="SourceEnvironmentId">The source environment.</param>
/// <param name="TargetEnvironmentId">The target environment.</param>
/// <param name="Status"><c>pending</c>, <c>approved</c>, <c>rejected</c> or <c>withdrawn</c>.</param>
/// <param name="ValidationJson">The RF-027 checks at the request or the decision.</param>
/// <param name="RequestedBy">The requester's user id.</param>
/// <param name="RequestedAt">When, in Unix milliseconds.</param>
/// <param name="DecidedBy">The decider's user id.</param>
/// <param name="DecidedAt">When, in Unix milliseconds.</param>
/// <param name="SelfApproved">Whether the requester approved its own request (DEC-27, DEC-53).</param>
/// <param name="Note">The requester's or the decider's note.</param>
/// <param name="Version">The resource version, also the ETag.</param>
public sealed record PromotionRequestRecord(
    string Id, string FlowId, string? SourceVersionId, string? TargetVersionId, string? SourceEnvironmentId, string TargetEnvironmentId, string Status,
    string? ValidationJson, string RequestedBy, long RequestedAt, string? DecidedBy, long? DecidedAt, bool? SelfApproved, string? Note, long Version);

/// <summary>What a version uses by name (<c>flow_version_refs</c>).</summary>
public sealed record FlowReference(string Kind, string Name, string Version);

/// <summary>The promotion requests of the orchestration module and the copy of a tested version into the target
/// environment (RF-027, Data model 6.11): the copy has the same content and the same hash as the tested version
/// (CA-027.4), its origin is <c>promotion</c>, and it becomes active with a <c>promotion</c> row of
/// <c>flow_activations</c> that names the request. A reversion reactivates the version active before the current
/// one, with a <c>revert</c> row (CA-027.5). Every write joins the caller's shared transaction, which must be open.</summary>
public sealed class Promotions(SqliteConnection connection, TimeProvider clock)
{
    private const string Columns = """
        id, flow_id, source_flow_version_id, target_flow_version_id, source_environment_id, target_environment_id, status, validation,
        requested_by, requested_at, decided_by, decided_at, self_approved, note, version
        """;

    /// <summary>The references of a version: step types, subflows, credentials and the rest.</summary>
    public IReadOnlyList<FlowReference> References(string versionId)
    {
        using var command = Command("SELECT kind, name, version FROM flow_version_refs WHERE flow_version_id = @version ORDER BY kind, name, version;", ("@version", versionId));
        using var rows = command.ExecuteReader();
        var list = new List<FlowReference>();
        while (rows.Read())
        {
            list.Add(new FlowReference(rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        }

        return list;
    }

    /// <summary>The flow of <paramref name="key"/> in <paramref name="environmentId"/>, or null.</summary>
    public string? FlowOf(string environmentId, string key) =>
        Scalar<string>("SELECT id FROM flows WHERE environment_id = @environment AND flow_key = @key;", ("@environment", environmentId), ("@key", key));

    /// <summary>The content hash of <paramref name="key"/>@<paramref name="number"/> in <paramref name="environmentId"/>, or null.</summary>
    public string? VersionHash(string environmentId, string key, int number) => Scalar<string>("""
        SELECT v.content_hash FROM flow_versions v JOIN flows f ON f.id = v.flow_id
        WHERE f.environment_id = @environment AND f.flow_key = @key AND v.version_number = @number;
        """, ("@environment", environmentId), ("@key", key), ("@number", number));

    /// <summary>Records a pending request.</summary>
    public PromotionRequestRecord Request(string flowId, string sourceVersionId, string sourceEnvironmentId, string targetEnvironmentId, string validationJson,
        string requestedBy, string? note)
    {
        var transaction = Shared();
        var id = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
        Execute(transaction, """
            INSERT INTO promotion_requests (id, flow_id, source_flow_version_id, source_environment_id, target_environment_id, status, validation,
                requested_by, requested_at, note)
            VALUES (@id, @flow, @source, @sourceEnvironment, @target, 'pending', @validation, @by, @at, @note);
            """, ("@id", id), ("@flow", flowId), ("@source", sourceVersionId), ("@sourceEnvironment", sourceEnvironmentId), ("@target", targetEnvironmentId),
            ("@validation", validationJson), ("@by", requestedBy), ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@note", note));
        return Get(id)!;
    }

    /// <summary>Stores a version that arrived in a verified package (ADR-010, decision 6): in the flow of
    /// <paramref name="key"/> of <paramref name="environmentId"/>, created in <paramref name="folderId"/> when
    /// absent, with the package's number, content and hash, origin <c>promotion</c> and the package row, not
    /// active. The same number with the same content answers the version there.</summary>
    /// <returns>The flow and the version, and whether the version is new.</returns>
    /// <exception cref="InvalidOperationException">The number holds another content in that flow.</exception>
    public (string FlowId, string VersionId, bool Created) ImportVersion(string environmentId, string folderId, string key, int number, string content, string hash,
        string schema, string packageRowId, IReadOnlyList<FlowReference> references, string by)
    {
        ArgumentNullException.ThrowIfNull(references);
        var transaction = Shared();
        var now = clock.GetUtcNow();
        var flowId = FlowOf(environmentId, key);
        if (flowId is null)
        {
            flowId = Guid.CreateVersion7(now).ToString();
            Execute(transaction, """
                INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES (@id, @environment, @folder, @key, @by, @at);
                """, ("@id", flowId), ("@environment", environmentId), ("@folder", folderId), ("@key", key), ("@by", by), ("@at", now.ToUnixTimeMilliseconds()));
        }

        using (var existing = Command("SELECT id, content_hash FROM flow_versions WHERE flow_id = @flow AND version_number = @number;", ("@flow", flowId), ("@number", number)))
        using (var rows = existing.ExecuteReader())
        {
            if (rows.Read())
            {
                return rows.GetString(1) == hash
                    ? (flowId, rows.GetString(0), false)
                    : throw new InvalidOperationException($"{key}@{number.ToString(CultureInfo.InvariantCulture)} exists with another content");
            }
        }

        var versionId = Guid.CreateVersion7(now).ToString();
        Execute(transaction, """
            INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, promotion_package_id, message, created_by, created_at)
            VALUES (@id, @flow, @number, @content, @hash, @schema, 'promotion', @package, @message, @by, @at);
            """, ("@id", versionId), ("@flow", flowId), ("@number", number), ("@content", content), ("@hash", hash), ("@schema", schema), ("@package", packageRowId),
            ("@message", $"package {packageRowId}"), ("@by", by), ("@at", now.ToUnixTimeMilliseconds()));
        foreach (var reference in references)
        {
            Execute(transaction, "INSERT OR IGNORE INTO flow_version_refs (flow_version_id, kind, name, version) VALUES (@id, @kind, @name, @version);",
                ("@id", versionId), ("@kind", reference.Kind), ("@name", reference.Name), ("@version", reference.Version));
        }

        return (flowId, versionId, true);
    }

    /// <summary>Records a pending request to activate a version that arrived in a package: no source version, the
    /// target version known (Data model, <c>promotion_requests</c>).</summary>
    public PromotionRequestRecord RequestImported(string flowId, string targetVersionId, string targetEnvironmentId, string validationJson, string requestedBy, string? note)
    {
        var transaction = Shared();
        var id = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
        Execute(transaction, """
            INSERT INTO promotion_requests (id, flow_id, target_flow_version_id, target_environment_id, status, validation, requested_by, requested_at, note)
            VALUES (@id, @flow, @target, @environment, 'pending', @validation, @by, @at, @note);
            """, ("@id", id), ("@flow", flowId), ("@target", targetVersionId), ("@environment", targetEnvironmentId), ("@validation", validationJson),
            ("@by", requestedBy), ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@note", note));
        return Get(id)!;
    }

    /// <summary>A pending request of an imported version, or null.</summary>
    public PromotionRequestRecord? PendingForImported(string targetVersionId) =>
        Query("target_flow_version_id = @key AND source_flow_version_id IS NULL AND status = 'pending'", ("@key", targetVersionId), 1).FirstOrDefault();

    /// <summary>The request <paramref name="id"/>, or null.</summary>
    public PromotionRequestRecord? Get(string id) => Query("id = @key", ("@key", id), int.MaxValue).FirstOrDefault();

    /// <summary>The requests of <paramref name="targetEnvironmentId"/>, newest first, optionally of one status.</summary>
    public IReadOnlyList<PromotionRequestRecord> List(string targetEnvironmentId, string? status, int limit) => status is null
        ? Query("target_environment_id = @key ORDER BY requested_at DESC, id DESC", ("@key", targetEnvironmentId), limit)
        : Query("target_environment_id = @key AND status = @status ORDER BY requested_at DESC, id DESC", ("@key", targetEnvironmentId), limit, ("@status", status));

    /// <summary>A pending request of the same source version, or null: a second request answers the first.</summary>
    public PromotionRequestRecord? PendingFor(string sourceVersionId, string targetEnvironmentId) =>
        Query("source_flow_version_id = @key AND target_environment_id = @target AND status = 'pending'", ("@key", sourceVersionId), 1, ("@target", targetEnvironmentId))
            .FirstOrDefault();

    /// <summary>Ends a pending request as <paramref name="status"/> (<c>rejected</c> or <c>withdrawn</c>); false when
    /// it is not pending any more or changed since <paramref name="expected"/>.</summary>
    public bool Close(string id, string status, string by, string? note, long? expected)
    {
        if (status is not ("rejected" or "withdrawn"))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "a request closes as rejected or withdrawn");
        }

        using var command = Command("""
            UPDATE promotion_requests SET status = @status, decided_by = @by, decided_at = @at, note = coalesce(@note, note), version = version + 1
            WHERE id = @id AND status = 'pending' AND (@expected IS NULL OR version = @expected);
            """, ("@status", status), ("@by", by), ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@note", note), ("@id", id), ("@expected", expected));
        command.Transaction = Shared();
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>Approves a pending request: copies its tested version into <paramref name="targetFolderId"/> of the
    /// target environment (the flow of the same key, created when absent), with the same content and hash, makes the
    /// copy active and records the decision with the validation of the moment. Null when the request is not pending
    /// any more or changed since <paramref name="expected"/>.</summary>
    /// <returns>The approved request, with the target flow and version.</returns>
    /// <exception cref="InvalidOperationException">The number of the tested version holds another content in the
    /// target flow.</exception>
    public PromotionRequestRecord? Approve(string id, string targetFolderId, string by, bool selfApproved, string validationJson, string? note, long? expected)
    {
        var transaction = Shared();
        if (Get(id) is not { Status: "pending" } request || (expected is { } wanted && request.Version != wanted))
        {
            return null;
        }

        if (request.SourceVersionId is null)
        {
            // A version that arrived in a package is in the target flow already: the approval activates it.
            return request.TargetVersionId is { } imported ? Activate(transaction, request, request.FlowId, imported, by, selfApproved, validationJson, note) : null;
        }

        var now = clock.GetUtcNow();
        string key, content, hash, schema;
        long number;
        using (var source = Command("""
            SELECT f.flow_key, v.content, v.content_hash, v.schema_version, v.version_number FROM flow_versions v JOIN flows f ON f.id = v.flow_id WHERE v.id = @id;
            """, ("@id", request.SourceVersionId)))
        using (var rows = source.ExecuteReader())
        {
            if (!rows.Read())
            {
                return null;
            }

            (key, content, hash, schema, number) = (rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetInt64(4));
        }

        var flowId = FlowOf(request.TargetEnvironmentId, key);
        if (flowId is null)
        {
            flowId = Guid.CreateVersion7(now).ToString();
            Execute(transaction, """
                INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES (@id, @environment, @folder, @key, @by, @at);
                """, ("@id", flowId), ("@environment", request.TargetEnvironmentId), ("@folder", targetFolderId), ("@key", key), ("@by", by),
                ("@at", now.ToUnixTimeMilliseconds()));
        }

        // The copy keeps the number of the tested version, so key@n names the same content in both environments and
        // the subflow references of the content resolve alike (DEC-139, provisional). A number taken by another
        // content is refused: the copy would not be what was tested.
        string? versionId = null;
        using (var existing = Command("SELECT id, content_hash FROM flow_versions WHERE flow_id = @flow AND version_number = @number;", ("@flow", flowId), ("@number", number)))
        using (var rows = existing.ExecuteReader())
        {
            if (rows.Read())
            {
                versionId = rows.GetString(1) == hash
                    ? rows.GetString(0)
                    : throw new InvalidOperationException($"{key}@{number.ToString(CultureInfo.InvariantCulture)} exists in the target environment with another content");
            }
        }

        if (versionId is null)
        {
            versionId = Guid.CreateVersion7(now).ToString();
            Execute(transaction, """
                INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, message, created_by, created_at)
                VALUES (@id, @flow, @number, @content, @hash, @schema, 'promotion', @message, @by, @at);
                INSERT INTO flow_version_refs (flow_version_id, kind, name, version)
                SELECT @id, kind, name, version FROM flow_version_refs WHERE flow_version_id = @source;
                """, ("@id", versionId), ("@flow", flowId), ("@number", number), ("@content", content), ("@hash", hash), ("@schema", schema),
                ("@message", $"promotion {id}"), ("@by", by), ("@at", now.ToUnixTimeMilliseconds()), ("@source", request.SourceVersionId));
        }

        return Activate(transaction, request, flowId, versionId, by, selfApproved, validationJson, note);
    }

    private PromotionRequestRecord? Activate(SqliteTransaction transaction, PromotionRequestRecord request, string flowId, string versionId, string by, bool selfApproved,
        string validationJson, string? note)
    {
        var now = clock.GetUtcNow();
        Execute(transaction, "UPDATE flows SET active_version_id = @version, version = version + 1 WHERE id = @flow;", ("@version", versionId), ("@flow", flowId));
        Execute(transaction, """
            INSERT INTO flow_activations (id, flow_id, flow_version_id, reason, promotion_request_id, activated_by, activated_at)
            VALUES (@id, @flow, @version, 'promotion', @request, @by, @at);
            """, ("@id", Guid.CreateVersion7(now).ToString()), ("@flow", flowId), ("@version", versionId), ("@request", request.Id), ("@by", by),
            ("@at", now.ToUnixTimeMilliseconds()));
        Execute(transaction, """
            UPDATE promotion_requests SET status = 'approved', flow_id = @flow, target_flow_version_id = @version, validation = @validation, decided_by = @by,
                decided_at = @at, self_approved = @self, note = coalesce(@note, note), version = version + 1
            WHERE id = @id;
            """, ("@flow", flowId), ("@version", versionId), ("@validation", validationJson), ("@by", by), ("@at", now.ToUnixTimeMilliseconds()),
            ("@self", selfApproved ? 1 : 0), ("@note", note), ("@id", request.Id));
        return Get(request.Id);
    }

    /// <summary>Reactivates the version that was active before the current one of <paramref name="flowId"/>
    /// (CA-027.5), with a <c>revert</c> row of <c>flow_activations</c>. Null when the flow has no earlier version
    /// active, or changed since <paramref name="expected"/>.</summary>
    /// <returns>The version now active and the one it replaced.</returns>
    public (string Reactivated, string Replaced)? Revert(string flowId, string by, long? expected)
    {
        var transaction = Shared();
        string? active;
        long version;
        using (var flow = Command("SELECT active_version_id, version FROM flows WHERE id = @flow;", ("@flow", flowId)))
        using (var rows = flow.ExecuteReader())
        {
            if (!rows.Read() || rows.IsDBNull(0))
            {
                return null;
            }

            (active, version) = (rows.GetString(0), rows.GetInt64(1));
        }

        if (expected is { } wanted && version != wanted)
        {
            return null;
        }

        // The newest activation of another version than the current one.
        var previous = Scalar<string>("""
            SELECT flow_version_id FROM flow_activations WHERE flow_id = @flow AND flow_version_id <> @active ORDER BY activated_at DESC, rowid DESC LIMIT 1;
            """, ("@flow", flowId), ("@active", active));
        if (previous is null)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        Execute(transaction, "UPDATE flows SET active_version_id = @version, version = version + 1 WHERE id = @flow;", ("@version", previous), ("@flow", flowId));
        Execute(transaction, """
            INSERT INTO flow_activations (id, flow_id, flow_version_id, reason, promotion_request_id, activated_by, activated_at)
            VALUES (@id, @flow, @version, 'revert', NULL, @by, @at);
            """, ("@id", Guid.CreateVersion7(now).ToString()), ("@flow", flowId), ("@version", previous), ("@by", by), ("@at", now.ToUnixTimeMilliseconds()));
        return (previous, active);
    }

    private SqliteTransaction Shared() =>
        PlatformDatabase.CurrentTransaction(connection) ?? throw new InvalidOperationException("a promotion writes in the caller's shared transaction");

    private List<PromotionRequestRecord> Query(string where, (string Name, object? Value) key, int limit, params (string Name, object? Value)[] more)
    {
        using var command = Command($"SELECT {Columns} FROM promotion_requests WHERE {where} LIMIT @limit;", [key, ("@limit", limit), .. more]);
        using var rows = command.ExecuteReader();
        var list = new List<PromotionRequestRecord>();
        while (rows.Read())
        {
            list.Add(new PromotionRequestRecord(rows.GetString(0), rows.GetString(1), Text(rows, 2), Text(rows, 3), Text(rows, 4), rows.GetString(5),
                rows.GetString(6), Text(rows, 7), rows.GetString(8), rows.GetInt64(9), Text(rows, 10), rows.IsDBNull(11) ? null : rows.GetInt64(11),
                rows.IsDBNull(12) ? null : rows.GetInt64(12) == 1, Text(rows, 13), rows.GetInt64(14)));
        }

        return list;
    }

    private static string? Text(SqliteDataReader rows, int column) => rows.IsDBNull(column) ? null : rows.GetString(column);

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

    private void Execute(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    private T? Scalar<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? default : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
    }
}
