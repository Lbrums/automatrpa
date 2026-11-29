using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Environments;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Vault;

/// <summary>A secret as anyone may see it: metadata, never the value (RF-011, CA-011.1).</summary>
/// <param name="Id">The secret's id.</param>
/// <param name="EnvironmentId">Its environment.</param>
/// <param name="Name">Its vault name, the one flows bind.</param>
/// <param name="Kind">Its type (<c>secrets.type</c>).</param>
/// <param name="Revision">The version of the value in the vault store.</param>
/// <param name="AllFlowsAllowed">Every flow may use it (development environments only).</param>
public sealed record SecretMetadata(string Id, string EnvironmentId, string Name, string Kind, int Revision, bool AllFlowsAllowed);

/// <summary>A secret as the administration routes list it: its metadata with its description and dates, never the
/// value (RF-011, CA-011.1).</summary>
/// <param name="Metadata">What a flow binds.</param>
/// <param name="Description">The administrator's note, or null.</param>
/// <param name="CreatedAt">When it was created, in Unix milliseconds.</param>
/// <param name="ReplacedAt">When its value was last replaced, in Unix milliseconds, or null.</param>
public sealed record SecretDetails(SecretMetadata Metadata, string? Description, long CreatedAt, long? ReplacedAt);

/// <summary>The secrets of the vault module (RF-011): their metadata in the platform database (<c>secrets</c>,
/// <c>secret_flows</c>), their values in the vault store (ADR-012), and their delivery to the step runs that may
/// receive them. Every change and every delivery is audited without the value (RF-020, CA-011.6), in the same
/// transaction as the metadata it changes.
/// <para>Values are write-only: they come in and go out to a dispatch, and no method returns them to anyone
/// else (CA-011.1). The administration routes and commands that call this class come with the API (M3) and the
/// local CLI (RF-018).</para></summary>
/// <remarks>A value is written to <c>vault.db</c> before the metadata commits. When that commit fails, the vault
/// keeps a value no secret points to; replacing or deleting a secret of the same id is never possible again, so
/// the value is unreachable, and a later cleanup of the vault store removes it.</remarks>
public sealed partial class SecretService(
    SqliteConnection connection, VaultStore? vault, IAuditTrail audit, IEnvironmentKinds environments, TimeProvider clock) : ISecretDelivery, IPlatformCredentials
{
    /// <summary>Creates a secret with its first value.</summary>
    /// <param name="environmentId">The environment it belongs to.</param>
    /// <param name="name">Its vault name: lowercase letters, digits, <c>_</c>, <c>.</c> and <c>-</c>, as flows bind it (ADR-005).</param>
    /// <param name="kind">Its type.</param>
    /// <param name="value">The value, a JSON object with the fields of <paramref name="kind"/>. The caller zeroes it.</param>
    /// <param name="allFlows">Every flow may use it; refused outside a development environment.</param>
    /// <param name="actor">Who creates it.</param>
    /// <param name="description">The administrator's note: at most 500 characters, or null.</param>
    /// <returns>The new secret's id.</returns>
    /// <exception cref="ArgumentException">A bad name, type, value or description, or a free list outside development.</exception>
    /// <exception cref="InvalidOperationException">The vault is not open, or the name is taken.</exception>
    public string Create(string environmentId, string name, string kind, ReadOnlySpan<byte> value, bool allFlows, AuditActor actor, string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrEmpty(name) || !NamePattern().IsMatch(name))
        {
            throw new ArgumentException("a secret name has lowercase letters, digits, '_', '.' and '-', and starts with a letter or a digit", nameof(name));
        }

        if (description is { Length: > MaxDescription } || (description is not null && description.Any(char.IsControl)))
        {
            throw new ArgumentException($"a description has at most {MaxDescription} characters and no control characters", nameof(description));
        }

        CheckValue(kind, value);
        var store = Vault();
        using var tx = PlatformDatabase.BeginShared(connection);
        if (allFlows && !environments.IsDevelopment(environmentId))
        {
            throw new ArgumentException("only a development environment may let every flow use a secret (RF-011)", nameof(allFlows));
        }

        if (Find(tx, environmentId, name) is not null)
        {
            throw new InvalidOperationException($"the environment already has a secret named '{name}'");
        }

        var id = Guid.CreateVersion7(clock.GetUtcNow()).ToString();
        Execute(tx, """
            INSERT INTO secrets (id, environment_id, name, type, description, all_flows_allowed, revision, created_by, created_at)
            VALUES (@id, @environment, @name, @type, @description, @all, 1, @by, @at);
            """, ("@id", id), ("@environment", environmentId), ("@name", name), ("@type", kind), ("@description", description), ("@all", allFlows ? 1 : 0),
            ("@by", actor.Id ?? actor.Label), ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()));
        var revision = store.Put(new SecretRef(id, environmentId, kind), value);
        Execute(tx, "UPDATE secrets SET revision = @revision WHERE id = @id;", ("@revision", revision), ("@id", id));
        Audit(actor, "secret.create", id, name, environmentId, "allowed", null, new JsonObject { ["type"] = kind, ["all_flows_allowed"] = allFlows });
        tx.Commit();
        return id;
    }

    /// <summary>Replaces the value of a secret. Flows keep working without change, and the old value is gone
    /// from the vault store when this returns (Q-12.6).</summary>
    /// <exception cref="ArgumentException">The value does not fit the secret's type.</exception>
    /// <exception cref="InvalidOperationException">The vault is not open.</exception>
    /// <exception cref="KeyNotFoundException">No such secret.</exception>
    public void Replace(string environmentId, string name, ReadOnlySpan<byte> value, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var store = Vault();
        using var tx = PlatformDatabase.BeginShared(connection);
        var secret = Find(tx, environmentId, name) ?? throw new KeyNotFoundException($"no secret named '{name}' in the environment");
        CheckValue(secret.Kind, value);
        var revision = store.Put(new SecretRef(secret.Id, secret.EnvironmentId, secret.Kind), value);
        Execute(tx, "UPDATE secrets SET revision = @revision, replaced_at = @at WHERE id = @id;",
            ("@revision", revision), ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@id", secret.Id));
        Audit(actor, "secret.replace", secret.Id, name, environmentId, "allowed", null, new JsonObject { ["revision"] = revision });
        tx.Commit();
    }

    /// <summary>Lets <paramref name="flowId"/> receive the secret (CA-011.3). Granting it again changes nothing.</summary>
    /// <exception cref="KeyNotFoundException">No such secret.</exception>
    public void Authorize(string environmentId, string name, string flowId, AuditActor actor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        ArgumentNullException.ThrowIfNull(actor);
        using var tx = PlatformDatabase.BeginShared(connection);
        var secret = Find(tx, environmentId, name) ?? throw new KeyNotFoundException($"no secret named '{name}' in the environment");
        Execute(tx, "INSERT OR IGNORE INTO secret_flows (secret_id, flow_id) VALUES (@secret, @flow);", ("@secret", secret.Id), ("@flow", flowId));
        Audit(actor, "secret.authorize_flow", secret.Id, name, environmentId, "allowed", null, new JsonObject { ["flow_id"] = flowId });
        tx.Commit();
    }

    /// <summary>Takes <paramref name="flowId"/> off the secret's list. Its next dispatch no longer receives it.</summary>
    /// <exception cref="KeyNotFoundException">No such secret.</exception>
    public void Unauthorize(string environmentId, string name, string flowId, AuditActor actor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        ArgumentNullException.ThrowIfNull(actor);
        using var tx = PlatformDatabase.BeginShared(connection);
        var secret = Find(tx, environmentId, name) ?? throw new KeyNotFoundException($"no secret named '{name}' in the environment");
        Execute(tx, "DELETE FROM secret_flows WHERE secret_id = @secret AND flow_id = @flow;", ("@secret", secret.Id), ("@flow", flowId));
        Audit(actor, "secret.unauthorize_flow", secret.Id, name, environmentId, "allowed", null, new JsonObject { ["flow_id"] = flowId });
        tx.Commit();
    }

    /// <summary>The flows that may receive the secret (CA-011.3), ordered by id.</summary>
    public IReadOnlyList<string> Flows(string secretId)
    {
        using var command = Command(PlatformDatabase.CurrentTransaction(connection), "SELECT flow_id FROM secret_flows WHERE secret_id = @secret ORDER BY flow_id;",
            ("@secret", secretId));
        using var reader = command.ExecuteReader();
        var flows = new List<string>();
        while (reader.Read())
        {
            flows.Add(reader.GetString(0));
        }

        return flows;
    }

    /// <summary>Replaces the flows that may receive the secret (CA-011.3) in one transaction, each flow added or
    /// taken off audited with it as <c>secret.authorize_flow</c> or <c>secret.unauthorize_flow</c>. The caller checks
    /// that each flow is one of the secret's environment.</summary>
    /// <exception cref="KeyNotFoundException">No such secret.</exception>
    public IReadOnlyList<string> SetFlows(string environmentId, string name, IReadOnlyCollection<string> flowIds, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(flowIds);
        ArgumentNullException.ThrowIfNull(actor);
        using var tx = PlatformDatabase.BeginShared(connection);
        var secret = Find(tx, environmentId, name) ?? throw new KeyNotFoundException($"no secret named '{name}' in the environment");
        var current = Flows(secret.Id);
        foreach (var flowId in current.Except(flowIds, StringComparer.Ordinal))
        {
            Execute(tx, "DELETE FROM secret_flows WHERE secret_id = @secret AND flow_id = @flow;", ("@secret", secret.Id), ("@flow", flowId));
            Audit(actor, "secret.unauthorize_flow", secret.Id, name, environmentId, "allowed", null, new JsonObject { ["flow_id"] = flowId });
        }

        foreach (var flowId in flowIds.Except(current, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            Execute(tx, "INSERT INTO secret_flows (secret_id, flow_id) VALUES (@secret, @flow);", ("@secret", secret.Id), ("@flow", flowId));
            Audit(actor, "secret.authorize_flow", secret.Id, name, environmentId, "allowed", null, new JsonObject { ["flow_id"] = flowId });
        }

        var flows = Flows(secret.Id);
        tx.Commit();
        return flows;
    }

    /// <summary>Deletes a secret: its metadata, its list of flows and every version of its value
    /// (crypto-shredding, RNF-016). A connection that still points to it keeps the delete from happening.</summary>
    /// <returns>False when there was no such secret.</returns>
    public bool Delete(string environmentId, string name, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var store = Vault();
        using var tx = PlatformDatabase.BeginShared(connection);
        if (Find(tx, environmentId, name) is not { } secret)
        {
            return false;
        }

        Execute(tx, "DELETE FROM secrets WHERE id = @id;", ("@id", secret.Id));
        Audit(actor, "secret.delete", secret.Id, name, environmentId, "allowed", null, new JsonObject());
        tx.Commit();
        store.Delete(secret.Id);
        return true;
    }

    /// <summary>The longest description of a secret.</summary>
    public const int MaxDescription = 500;

    /// <summary>The secrets of an environment by name, with their details. Never a value (CA-011.1).</summary>
    public IReadOnlyList<SecretDetails> List(string environmentId) =>
        Details(PlatformDatabase.CurrentTransaction(connection), "environment_id = @key ORDER BY name", environmentId);

    /// <summary>A secret by its id, with its details, or null. Never the value (CA-011.1).</summary>
    public SecretDetails? Get(string id) => Details(PlatformDatabase.CurrentTransaction(connection), "id = @key", id).FirstOrDefault();

    /// <summary>The metadata of a secret, or null. Never the value (CA-011.1).</summary>
    public SecretMetadata? Metadata(string environmentId, string name) => Find(PlatformDatabase.CurrentTransaction(connection), environmentId, name);

    /// <inheritdoc />
    /// <remarks>Checks, in order and for each credential: the secret exists in the run's environment, its type is
    /// one the step accepts, and the run's flow may use it (its list, or a free list in a development environment).
    /// The first credential that fails refuses the whole request: nothing is released, and the refusal is
    /// audited as denied. Otherwise each value is read and each release audited as allowed, in one
    /// transaction; the values are returned only after it commits.</remarks>
    public SecretDeliveryResult Deliver(SecretDeliveryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Credentials.Count == 0)
        {
            return new SecretDeliveryResult([], null);
        }

        var released = new List<DeliveredCredential>();
        try
        {
            using var tx = PlatformDatabase.BeginShared(connection);
            foreach (var credential in request.Credentials)
            {
                var secret = Find(tx, request.EnvironmentId, credential.SecretName);
                var refusal = secret is null ? Refuse("permanent", "secret_not_found")
                    : !credential.Kinds.Contains(secret.Kind, StringComparer.Ordinal) ? Refuse("permanent", "secret_kind_not_accepted")
                    : !Authorized(tx, secret, request.FlowId) ? Refuse("permanent", "secret_not_authorized")
                    : vault is null ? Refuse("internal", "vault_unavailable")
                    : null;
                byte[]? value = null;
                if (refusal is null)
                {
                    try
                    {
                        value = vault!.Read(new SecretRef(secret!.Id, secret.EnvironmentId, secret.Kind));
                    }
                    catch (VaultException)
                    {
                        refusal = Refuse("internal", "secret_unreadable");
                    }
                }

                if (refusal is not null)
                {
                    Audit(AuditActor.Core, "secret.deliver", secret?.Id, credential.SecretName, request.EnvironmentId,
                        refusal.Category == "internal" ? "failed" : "denied", request.RunId, Detail(request, credential, secret, refusal.Code));
                    tx.Commit();
                    Wipe(released);
                    return new SecretDeliveryResult([], refusal);
                }

                released.Add(new DeliveredCredential(credential.Name, secret!.Kind, value!));
                Audit(AuditActor.Core, "secret.deliver", secret.Id, credential.SecretName, request.EnvironmentId, "allowed", request.RunId,
                    Detail(request, credential, secret, null));

                SecretRefusal Refuse(string category, string code) => new(category, code, credential.Name);
            }

            tx.Commit();
            return new SecretDeliveryResult(released, null);
        }
        catch
        {
            Wipe(released);
            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>A secret the core uses itself belongs to no flow: its list of authorized flows is not consulted. The
    /// release, or its refusal, is audited as <c>secret.deliver</c> with the purpose and without the value
    /// (CA-011.6), and the value is returned only after the record commits.</remarks>
    public DeliveredCredential? Release(string environmentId, string secretName, string kind, string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(secretName);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        byte[]? value = null;
        try
        {
            lock (PlatformDatabase.Gate(connection))
            {
                using var tx = PlatformDatabase.BeginShared(connection);
                var secret = Find(tx, environmentId, secretName);
                string? code = secret is null ? "secret_not_found" : secret.Kind != kind ? "secret_kind_not_accepted" : vault is null ? "vault_unavailable" : null;
                if (code is null)
                {
                    try
                    {
                        value = vault!.Read(new SecretRef(secret!.Id, secret.EnvironmentId, secret.Kind));
                    }
                    catch (VaultException)
                    {
                        code = "secret_unreadable";
                    }
                }

                var detail = new JsonObject { ["purpose"] = purpose };
                if (code is not null)
                {
                    detail["code"] = code;
                }

                Audit(AuditActor.Core, "secret.deliver", secret?.Id, secretName, environmentId,
                    code is null ? "allowed" : code is "secret_not_found" or "secret_kind_not_accepted" ? "denied" : "failed", null, detail);
                tx.Commit();
                return value is null ? null : new DeliveredCredential(secretName, kind, value);
            }
        }
        catch
        {
            if (value is not null)
            {
                CryptographicOperations.ZeroMemory(value);
            }

            throw;
        }
    }

    private static JsonObject Detail(SecretDeliveryRequest request, CredentialRequest credential, SecretMetadata? secret, string? code)
    {
        var detail = new JsonObject
        {
            ["run_id"] = request.RunId,
            ["step_run_id"] = request.StepRunId,
            ["step"] = request.StepId,
            ["flow_id"] = request.FlowId,
            ["credential"] = credential.Name,
        };
        if (secret is not null)
        {
            detail["revision"] = secret.Revision;
        }

        if (code is not null)
        {
            detail["code"] = code;
        }

        return detail;
    }

    private bool Authorized(SqliteTransaction tx, SecretMetadata secret, string flowId)
    {
        if (secret.AllFlowsAllowed && environments.IsDevelopment(secret.EnvironmentId))
        {
            return true;
        }

        using var command = Command(tx, "SELECT 1 FROM secret_flows WHERE secret_id = @secret AND flow_id = @flow;", ("@secret", secret.Id), ("@flow", flowId));
        return command.ExecuteScalar() is not null;
    }

    private static void Wipe(List<DeliveredCredential> released)
    {
        foreach (var credential in released)
        {
            CryptographicOperations.ZeroMemory(credential.Value);
        }
    }

    private VaultStore Vault() => vault ?? throw new InvalidOperationException("the vault is not open");

    private static void CheckValue(string kind, ReadOnlySpan<byte> value)
    {
        if (CredentialShape.Problem(kind, value) is { } problem)
        {
            throw new ArgumentException(problem, nameof(value));
        }
    }

    private SecretMetadata? Find(SqliteTransaction? tx, string environmentId, string name)
    {
        using var command = Command(tx, """
            SELECT id, environment_id, name, type, revision, all_flows_allowed FROM secrets WHERE environment_id = @environment AND name = @name;
            """, ("@environment", environmentId), ("@name", name));
        using var rows = command.ExecuteReader();
        return rows.Read()
            ? new SecretMetadata(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetInt32(4), rows.GetInt64(5) == 1)
            : null;
    }

    private List<SecretDetails> Details(SqliteTransaction? tx, string where, string key)
    {
        using var command = Command(tx, $"""
            SELECT id, environment_id, name, type, revision, all_flows_allowed, description, created_at, replaced_at FROM secrets WHERE {where};
            """, ("@key", key));
        using var rows = command.ExecuteReader();
        var list = new List<SecretDetails>();
        while (rows.Read())
        {
            list.Add(new SecretDetails(
                new SecretMetadata(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetInt32(4), rows.GetInt64(5) == 1),
                rows.IsDBNull(6) ? null : rows.GetString(6), rows.GetInt64(7), rows.IsDBNull(8) ? null : rows.GetInt64(8)));
        }

        return list;
    }

    private void Audit(AuditActor actor, string action, string? secretId, string name, string environmentId, string result, string? correlation, JsonObject detail) =>
        audit.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, action, "secret", secretId, name, environmentId, actor.Source, result, correlation,
            detail.ToJsonString()));

    private void Execute(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(tx, sql, parameters);
        command.ExecuteNonQuery();
    }

    private SqliteCommand Command(SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_.-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
