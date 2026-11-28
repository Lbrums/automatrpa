using System.Globalization;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Flow;
using AutomatRpa.Flow.Catalog;
using AutomatRpa.Flow.Diagnostics;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Orchestration.Flows;

/// <summary>Where a flow version comes from (<c>flow_versions.origin</c>).</summary>
public enum FlowOrigin
{
    /// <summary>The IDE (RF-025).</summary>
    Ide,

    /// <summary>The Python SDK, through the CLI (RF-005).</summary>
    Sdk,

    /// <summary>The CLI.</summary>
    Cli,

    /// <summary>The public API (RF-017).</summary>
    Api,
}

/// <summary>A flow file to publish.</summary>
/// <param name="EnvironmentId">The environment.</param>
/// <param name="FolderId">The folder of a new flow; an existing flow keeps its folder.</param>
/// <param name="FileName">The file name, for the diagnostics.</param>
/// <param name="Content">The file as it was sent.</param>
/// <param name="Origin">Where it comes from.</param>
/// <param name="CreatedBy">Label of the principal who publishes.</param>
/// <param name="Message">Optional note of the version.</param>
/// <param name="Target">Which flow the version may go to: any (by the key of the document), only a new flow
/// (<c>POST /flows</c>) or only the flow <see cref="FlowId"/> (<c>POST /flows/{id}/versions</c>).</param>
/// <param name="FlowId">The flow of <see cref="FlowPublishTarget.ExistingFlow"/>.</param>
public sealed record FlowPublishRequest(
    string EnvironmentId, string FolderId, string FileName, ReadOnlyMemory<byte> Content, FlowOrigin Origin, string CreatedBy, string? Message = null,
    FlowPublishTarget Target = FlowPublishTarget.Any, string? FlowId = null);

/// <summary>Which flow a publication may write to.</summary>
public enum FlowPublishTarget
{
    /// <summary>The flow of the document's key, created when it does not exist.</summary>
    Any,

    /// <summary>Only a new flow: a key already used in the environment is refused.</summary>
    NewFlow,

    /// <summary>Only the given flow: a document with another key is refused.</summary>
    ExistingFlow,
}

/// <summary>Why a valid document was not published.</summary>
public enum FlowPublishRefusal
{
    /// <summary>A new flow was asked for and the key is taken in the environment.</summary>
    KeyTaken,

    /// <summary>The document's key is not the key of the target flow.</summary>
    KeyMismatch,
}

/// <summary>What a publication did.</summary>
/// <param name="Diagnostics">The validator's errors; when there is any, nothing was written.</param>
/// <param name="FlowId">The flow, when the file was valid.</param>
/// <param name="VersionId">The immutable id of the version (CA-001.1).</param>
/// <param name="VersionNumber">The <c>n</c> of <c>flow@n</c> (ADR-005).</param>
/// <param name="ContentHash">The identity of the content.</param>
/// <param name="Created">False when the content equals the latest version, which is returned instead (Q-DM.7).</param>
/// <param name="Refusal">Set when a valid document was refused by its target; nothing was written.</param>
/// <param name="FlowKey">The key of the document, when it was valid.</param>
public sealed record FlowPublication(
    IReadOnlyList<FlowDiagnostic> Diagnostics, string? FlowId = null, string? VersionId = null, int? VersionNumber = null, string? ContentHash = null,
    bool Created = false, FlowPublishRefusal? Refusal = null, string? FlowKey = null)
{
    /// <summary>Whether the file was valid and the version exists.</summary>
    public bool IsPublished => VersionId is not null;
}

/// <summary>The outcome of <see cref="FlowPublisher.Activate"/>.</summary>
public enum FlowActivation
{
    /// <summary>The version is now the active one.</summary>
    Activated,

    /// <summary>It was the active version already; nothing changed.</summary>
    Unchanged,

    /// <summary>No such flow.</summary>
    NotFound,

    /// <summary>The version is not one of this flow.</summary>
    NotOfFlow,

    /// <summary>The flow changed since the caller read it.</summary>
    Stale,

    /// <summary>The flow is not in a development environment: activation there comes from promotion.</summary>
    NotDevelopment,
}

/// <summary>Publishes flow versions (RF-001, CA-001.1). The file goes through the single flow validator of ADR-005
/// (CA-001.3); a valid file becomes a new immutable version of its flow, whose id is a UUIDv7 and whose content is
/// the normalized text with its hash (ADR-005, Data model D4). The version, its references and, for a first
/// version, the flow itself are written in one transaction. Publishing the content of the latest version again
/// creates nothing and returns that version, so a repeated save (network, SDK, IDE) is idempotent (Q-DM.7).</summary>
/// <remarks>The step-type catalog belongs to the catalog module; the host passes its <see cref="IStepTypeCatalog"/>.
/// When the host also passes the environment kinds, a version created in a development environment becomes the
/// active version of its flow, with a <c>publish</c> row in <c>flow_activations</c> (API specification,
/// <c>publishFlowVersion</c>). The publication joins the caller's shared transaction when one is open
/// (<c>PlatformDatabase.BeginShared</c>), so the API writes its idempotency key and audit record with it.</remarks>
public sealed class FlowPublisher(SqliteConnection connection, IStepTypeCatalog catalog, TimeProvider clock, IEnvironmentKinds? environments = null)
{
    /// <summary>Validates and publishes <paramref name="request"/>.</summary>
    public FlowPublication Publish(FlowPublishRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.EnvironmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FolderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CreatedBy);
        // The same validation as the CLI (CA-001.3): a called subflow is looked up when the run calls it (DEC-120).
        var result = new FlowValidator(catalog).Validate(request.FileName, request.Content.Span);
        if (!result.IsValid)
        {
            return new FlowPublication(result.Diagnostics);
        }

        var document = result.Document!;
        var key = (string)document["id"]!;
        var now = clock.GetUtcNow();

        // BeginTransaction takes the write lock at once: two publications of the same flow are serialized.
        var shared = PlatformDatabase.CurrentTransaction(connection);
        var own = shared is null ? connection.BeginTransaction() : null;
        try
        {
            return Publish(shared ?? own!, own, request, result, document, key, now);
        }
        finally
        {
            own?.Dispose();
        }
    }

    private FlowPublication Publish(
        SqliteTransaction transaction, SqliteTransaction? own, FlowPublishRequest request, FlowValidationResult result, JsonObject document, string key, DateTimeOffset now)
    {
        var flowId = Scalar<string>(transaction, "SELECT id FROM flows WHERE environment_id = @env AND flow_key = @key;",
            ("@env", request.EnvironmentId), ("@key", key));
        if (request.Target == FlowPublishTarget.NewFlow && flowId is not null)
        {
            return new FlowPublication([], flowId, Refusal: FlowPublishRefusal.KeyTaken, FlowKey: key);
        }

        if (request.Target == FlowPublishTarget.ExistingFlow && (flowId is null || flowId != request.FlowId))
        {
            return new FlowPublication([], request.FlowId, Refusal: FlowPublishRefusal.KeyMismatch, FlowKey: key);
        }

        if (flowId is null)
        {
            flowId = Guid.CreateVersion7(now).ToString();
            Execute(transaction, """
                INSERT INTO flows (id, environment_id, folder_id, flow_key, description, created_by, created_at)
                VALUES (@id, @env, @folder, @key, @description, @by, @at);
                """,
                ("@id", flowId), ("@env", request.EnvironmentId), ("@folder", request.FolderId), ("@key", key),
                ("@description", (string?)document["description"]), ("@by", request.CreatedBy), ("@at", now.ToUnixTimeMilliseconds()));
        }

        using (var latest = Command(transaction,
            "SELECT id, version_number, content_hash FROM flow_versions WHERE flow_id = @flow ORDER BY version_number DESC LIMIT 1;",
            ("@flow", flowId)))
        using (var reader = latest.ExecuteReader())
        {
            if (reader.Read() && reader.GetString(2) == result.ContentHash)
            {
                return new FlowPublication([], flowId, reader.GetString(0), reader.GetInt32(1), result.ContentHash, Created: false, FlowKey: key);
            }
        }

        var number = (int)(Scalar<long?>(transaction, "SELECT max(version_number) FROM flow_versions WHERE flow_id = @flow;", ("@flow", flowId)) ?? 0) + 1;
        var versionId = Guid.CreateVersion7(now).ToString();
        Execute(transaction, """
            INSERT INTO flow_versions (id, flow_id, version_number, content, content_hash, schema_version, origin, message, created_by, created_at)
            VALUES (@id, @flow, @number, @content, @hash, @schema, @origin, @message, @by, @at);
            """,
            ("@id", versionId), ("@flow", flowId), ("@number", number), ("@content", result.NormalizedText), ("@hash", result.ContentHash),
            ("@schema", (string)document["schema"]!), ("@origin", request.Origin.ToString().ToLowerInvariant()), ("@message", request.Message),
            ("@by", request.CreatedBy), ("@at", now.ToUnixTimeMilliseconds()));
        foreach (var (kind, name, version) in References(document))
        {
            Execute(transaction, "INSERT OR IGNORE INTO flow_version_refs (flow_version_id, kind, name, version) VALUES (@id, @kind, @name, @version);",
                ("@id", versionId), ("@kind", kind), ("@name", name), ("@version", version));
        }

        if (environments?.IsDevelopment(request.EnvironmentId) == true)
        {
            Execute(transaction, "UPDATE flows SET active_version_id = @version, version = version + 1 WHERE id = @flow;", ("@version", versionId), ("@flow", flowId));
            Execute(transaction, """
                INSERT INTO flow_activations (id, flow_id, flow_version_id, reason, promotion_request_id, activated_by, activated_at)
                VALUES (@id, @flow, @version, 'publish', NULL, @by, @at);
                """,
                ("@id", Guid.CreateVersion7(now).ToString()), ("@flow", flowId), ("@version", versionId), ("@by", request.CreatedBy), ("@at", now.ToUnixTimeMilliseconds()));
        }

        own?.Commit();
        return new FlowPublication([], flowId, versionId, number, result.ContentHash, Created: true, FlowKey: key);
    }

    /// <summary>Makes an existing version of <paramref name="flowId"/> its active version, in a development
    /// environment only (RF-027: production activates through promotion), in the shared transaction of the caller,
    /// with its <c>flow_activations</c> row (reason <c>revert</c>: a version saved before). Runs already queued keep their pinned version; no content changes.</summary>
    /// <param name="flowId">The flow.</param>
    /// <param name="versionId">One of its versions.</param>
    /// <param name="expected">The flow's resource version the caller read (<c>If-Match</c>).</param>
    /// <param name="by">Who activates it.</param>
    /// <returns>What happened; <see cref="FlowActivation.Unchanged"/> when the version was active already.</returns>
    public FlowActivation Activate(string flowId, string versionId, long expected, string by)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(versionId);
        var transaction = PlatformDatabase.CurrentTransaction(connection)
            ?? throw new InvalidOperationException("activation runs in the caller's shared transaction");
        string environmentId;
        string? active;
        long version;
        using (var flow = Command(transaction, "SELECT environment_id, active_version_id, version FROM flows WHERE id = @flow;", ("@flow", flowId)))
        using (var reader = flow.ExecuteReader())
        {
            if (!reader.Read())
            {
                return FlowActivation.NotFound;
            }

            (environmentId, active, version) = (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt64(2));
        }

        if (environments?.IsDevelopment(environmentId) != true)
        {
            return FlowActivation.NotDevelopment;
        }

        if (Scalar<string>(transaction, "SELECT id FROM flow_versions WHERE id = @version AND flow_id = @flow;", ("@version", versionId), ("@flow", flowId)) is null)
        {
            return FlowActivation.NotOfFlow;
        }

        if (version != expected)
        {
            return FlowActivation.Stale;
        }

        if (active == versionId)
        {
            return FlowActivation.Unchanged;
        }

        var now = clock.GetUtcNow();
        Execute(transaction, "UPDATE flows SET active_version_id = @version, version = version + 1 WHERE id = @flow;", ("@version", versionId), ("@flow", flowId));
        Execute(transaction, """
            INSERT INTO flow_activations (id, flow_id, flow_version_id, reason, promotion_request_id, activated_by, activated_at)
            VALUES (@id, @flow, @version, 'revert', NULL, @by, @at);
            """,
            ("@id", Guid.CreateVersion7(now).ToString()), ("@flow", flowId), ("@version", versionId), ("@by", by), ("@at", now.ToUnixTimeMilliseconds()));
        return FlowActivation.Activated;
    }

    /// <summary>What the version uses, by name, in every block and the final action: step types and subflows
    /// with their exact version, the vault names of its credentials and the global variables it reads (Data
    /// model, <c>flow_version_refs</c>).</summary>
    private static IEnumerable<(string Kind, string Name, string Version)> References(JsonObject document)
    {
        foreach (var node in FlowTree.Nodes(document))
        {
            if ((string?)node["uses"] is { } uses)
            {
                var at = uses.LastIndexOf('@');
                yield return ("step_type", uses[..at], uses[(at + 1)..]);
            }
            else if ((string?)node["flow"] is { } flow)
            {
                var at = flow.LastIndexOf('@');
                yield return ("subflow", flow[..at], flow[(at + 1)..]);
            }

            foreach (var (_, secret) in node["credentials"] as JsonObject ?? [])
            {
                yield return ("credential", (string)secret!, string.Empty);
            }
        }

        foreach (var (name, _) in document["state"]?["globals"] as JsonObject ?? [])
        {
            yield return ("state_variable", name, string.Empty);
        }
    }

    private SqliteCommand Command(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private void Execute(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(transaction, sql, parameters);
        command.ExecuteNonQuery();
    }

    private T? Scalar<T>(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(transaction, sql, parameters);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? default : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
    }
}
