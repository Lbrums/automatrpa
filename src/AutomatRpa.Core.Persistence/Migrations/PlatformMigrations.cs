using System.Reflection;

namespace AutomatRpa.Core.Persistence.Migrations;

/// <summary>The migrations of the platform database, in order. Migration 1 is the accepted schema of the data
/// model (DEC-79), embedded from <c>docs/architecture/schema/platform.sql</c>.</summary>
public static class PlatformMigrations
{
    private static readonly Lazy<IReadOnlyList<Migration>> Loaded = new(Load);

    /// <summary>All migrations, ordered by version.</summary>
    public static IReadOnlyList<Migration> All => Loaded.Value;

    private static List<Migration> Load() =>
    [
        new(1, "initial schema", Resource("0001_initial_schema.sql")),
        new(2, "durable local login failure windows", Resource("0002-login-windows.sql")),
        new(3, "artifact locations", Resource("0003-artifact-locations.sql")),
        new(4, "isolated step runs", Resource("0004-isolated-step.sql")),
        new(5, "second factor", Resource("0005-second-factor.sql")),
    ];

    private static string Resource(string name)
    {
        var assembly = typeof(PlatformMigrations).Assembly;
        using var stream = assembly.GetManifestResourceStream($"AutomatRpa.Core.Persistence.Migrations.{name}")
            ?? throw new InvalidOperationException($"embedded migration {name} not found");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
