namespace AutomatRpa.Core.Persistence.Migrations;

/// <summary>One forward-only step of the platform database schema (RNF-010). Versions start at 1 and have no
/// gaps; a migration never changes once released.</summary>
/// <param name="Version">Schema version this migration brings the database to.</param>
/// <param name="Description">Short description, recorded in <c>schema_migrations</c>.</param>
/// <param name="Sql">The script, run in one transaction.</param>
public sealed record Migration(int Version, string Description, string Sql);
