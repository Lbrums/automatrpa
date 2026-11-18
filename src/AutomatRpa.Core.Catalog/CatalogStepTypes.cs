using AutomatRpa.Abstractions.Attempts;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Catalog;

/// <summary><see cref="IStepTypeFacts"/> over the catalog's own tables (<c>step_types</c>, <c>step_type_versions</c>;
/// RF-004, DEC-79). Other modules learn about step types only through this contract (RNF-020). Versions are
/// immutable, so the answers for a version id never change.</summary>
public sealed class CatalogStepTypes(SqliteConnection connection) : IStepTypeFacts
{
    /// <inheritdoc />
    public bool IsIdempotent(string stepTypeVersionId) =>
        Scalar("SELECT idempotent FROM step_type_versions WHERE id = @id;", ("@id", stepTypeVersionId)) is long and 1;

    /// <inheritdoc />
    public string? Manifest(string stepTypeVersionId) =>
        Scalar("SELECT manifest FROM step_type_versions WHERE id = @id;", ("@id", stepTypeVersionId)) as string;

    /// <inheritdoc />
    public string? VersionId(string environmentId, string name, string version) =>
        Scalar("""
            SELECT v.id FROM step_type_versions v JOIN step_types t ON t.id = v.step_type_id
            WHERE t.environment_id = @environment AND t.name = @name AND v.version = @version;
            """, ("@environment", environmentId), ("@name", name), ("@version", version)) as string;

    /// <inheritdoc />
    public string ContentHash(string stepTypeVersionId) =>
        Scalar("SELECT content_hash FROM step_type_versions WHERE id = @id;", ("@id", stepTypeVersionId)) as string ?? string.Empty;

    /// <summary>The manifests of every step type version of an environment, for the flow validator (ADR-005).</summary>
    public IReadOnlyList<string> Manifests(string environmentId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT v.manifest FROM step_type_versions v JOIN step_types t ON t.id = v.step_type_id
            WHERE t.environment_id = @environment ORDER BY t.name, v.created_at, v.id;
            """;
        command.Parameters.AddWithValue("@environment", environmentId);
        using var rows = command.ExecuteReader();
        var list = new List<string>();
        while (rows.Read())
        {
            list.Add(rows.GetString(0));
        }

        return list;
    }

    private object? Scalar(string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var value1 = command.ExecuteScalar();
        return value1 is DBNull ? null : value1;
    }
}
