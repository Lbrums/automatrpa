using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Configuration;

/// <summary>The installation as the initial setup left it (RF-026).</summary>
/// <param name="Id">The installation id, also the origin id of promotion manifests (ADR-010).</param>
/// <param name="Name">The installation's name.</param>
/// <param name="Mode"><c>production</c>, <c>development</c> or <c>mixed</c>.</param>
/// <param name="Environments">Its environments: one in Production and in Development, two in Mixed.</param>
public sealed record Installation(string Id, string Name, string Mode, IReadOnlyList<InstallationEnvironment> Environments);

/// <summary>An environment of the installation.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Kind"><c>production</c> or <c>development</c>.</param>
/// <param name="Name">Its name, the one the commands take.</param>
public sealed record InstallationEnvironment(string Id, string Kind, string Name);

/// <summary>The initial setup of the installation (RF-026, DEC-26): <c>installation</c> and <c>environments</c>.
/// The mode is chosen once here, by the local CLI; changing it later is another local command with its own
/// rules (CA-026.4, M7). Changes join the caller's shared transaction when one is open.</summary>
public sealed class InstallationSetup(SqliteConnection connection, IAuditTrail audit, TimeProvider clock)
{
    /// <summary>The three installation modes.</summary>
    public static IReadOnlyList<string> Modes { get; } = ["production", "development", "mixed"];

    /// <summary>The installation, or null before the initial setup.</summary>
    public Installation? Current()
    {
        var tx = PlatformDatabase.CurrentTransaction(connection);
        string id;
        string name;
        string mode;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "SELECT installation_id, name, mode FROM installation WHERE singleton = 1;";
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            (id, name, mode) = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
        }

        var environments = new List<InstallationEnvironment>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "SELECT id, kind, name FROM environments ORDER BY kind DESC, name;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                environments.Add(new InstallationEnvironment(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        return new Installation(id, name, mode, environments);
    }

    /// <summary>Records the installation with its mode and creates its environments: <c>production</c> in
    /// Production, <c>development</c> in Development, both in Mixed.</summary>
    /// <param name="name">The installation's name.</param>
    /// <param name="mode">One of <see cref="Modes"/>.</param>
    /// <param name="actor">Who runs the setup.</param>
    /// <exception cref="ArgumentException">A bad name or mode.</exception>
    /// <exception cref="InvalidOperationException">The installation is already set up.</exception>
    public Installation Initialize(string name, string mode, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100)
        {
            throw new ArgumentException("the installation name has 1 to 100 characters", nameof(name));
        }

        if (!Modes.Contains(mode, StringComparer.Ordinal))
        {
            throw new ArgumentException("the mode is production, development or mixed", nameof(mode));
        }

        var shared = PlatformDatabase.CurrentTransaction(connection);
        var tx = shared ?? PlatformDatabase.BeginShared(connection);
        try
        {
            if (Current() is not null)
            {
                throw new InvalidOperationException("the installation is already set up");
            }

            var now = clock.GetUtcNow();
            var at = now.ToUnixTimeMilliseconds();
            var id = Guid.CreateVersion7(now).ToString();
            Execute(tx, "INSERT INTO installation (singleton, installation_id, name, mode, created_at) VALUES (1, @id, @name, @mode, @at);",
                ("@id", id), ("@name", name.Trim()), ("@mode", mode), ("@at", at));
            string[] kinds = mode == "mixed" ? ["production", "development"] : [mode];
            foreach (var kind in kinds)
            {
                Execute(tx, "INSERT INTO environments (id, kind, name) VALUES (@id, @kind, @name);",
                    ("@id", Guid.CreateVersion7(now).ToString()), ("@kind", kind), ("@name", kind));
            }

            audit.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "installation.setup", "installation", id, name.Trim(), null, actor.Source, "allowed", null,
                new JsonObject { ["mode"] = mode }.ToJsonString()));
            var installation = Current()!;
            if (shared is null)
            {
                tx.Commit();
            }

            return installation;
        }
        finally
        {
            if (shared is null)
            {
                tx.Dispose();
            }
        }
    }

    private void Execute(SqliteTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }
}
