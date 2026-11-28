using System.Text.RegularExpressions;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Vault.Tests;

/// <summary>The catalog of the audit trail (RF-020, CA-020.1): each event type of RF-020 has actions the core
/// records and a test that checks their records; the trail refuses a record outside the catalog or without one of
/// its fields, so every record the tests make is checked whole.</summary>
public sealed partial class AuditEventsTests : IDisposable
{
    // The words of the list of RF-020 for each of its event types (Requirements specification).
    private static readonly Dictionary<string, string> Specified = new(StringComparer.Ordinal)
    {
        ["authentication"] = "autenticação (sucesso e falha)",
        ["identity"] = "mudanças em usuários, papéis e contas de serviço",
        ["configuration"] = "configurações e retenção",
        ["secrets"] = "criação, substituição, exclusão e uso de segredos",
        ["vault_keys"] = "rotação da chave mestra",
        ["slot_passwords"] = "rotação das senhas das contas de vaga",
        ["library_catalog"] = "alterações no catálogo de bibliotecas",
        ["mode"] = "mudança de modo",
        ["promotion_key"] = "criação, rotação e exclusão da chave de promoção",
        ["promotion_origins"] = "cadastro e remoção de origens de promoção",
        ["promotion_imports"] = "importação de pacotes de promoção",
        ["versions"] = "salvamento, promoção, aprovação e reversão de versões",
        ["schedules"] = "agendas",
        ["runs"] = "disparo, cancelamento e retomada de execuções",
        ["artifact_downloads"] = "download de artefatos",
        ["denied_permissions"] = "toda permissão recusada",
    };

    private readonly string directory = Directory.CreateTempSubdirectory("arp-audit-events-").FullName;
    private readonly SqliteConnection connection;
    private readonly AuditTrail audit;

    public AuditEventsTests()
    {
        var database = Path.Combine(directory, "platform.db");
        new Migrator(TimeProvider.System).Migrate(database, PlatformMigrations.All);
        connection = PlatformDatabase.Open(database);
        audit = new AuditTrail(connection, TimeProvider.System);
    }

    public void Dispose()
    {
        connection.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void CA_020_1_each_event_type_of_rf_020_has_actions_the_core_records_and_a_test_of_their_records()
    {
        var specification = File.ReadAllText(Path.Combine(Root, "docs", "requirements", "specification.md"));
        var list = specification[specification.IndexOf("## RF-020", StringComparison.Ordinal)..];
        list = list[list.IndexOf("**Eventos registrados:**", StringComparison.Ordinal)..list.IndexOf("**Campos de cada registro:**", StringComparison.Ordinal)];
        foreach (var (type, words) in Specified)
        {
            Assert.Contains(words, list, StringComparison.Ordinal);
            Assert.Contains(type, AuditEvents.Types);
        }

        var source = Text("src", "AuditEvents.cs");
        var tests = Text("tests", "AuditEventsTests.cs");
        var byType = AuditEvents.Actions.Select(a => (Action: a.Key, a.Value.Type)).Concat(AuditEvents.AdministrationTypes.Select(a => (Action: a.Key, Type: a.Value))).ToList();
        foreach (var type in AuditEvents.Types.Where(t => t != "local_administration"))
        {
            var actions = byType.Where(a => a.Type == type).Select(a => a.Action).ToList();
            Assert.True(actions.Count > 0, $"the event type {type} has no action");
            // A test checks a record of the type, by its action (in C# or in the SQL of a query).
            Assert.True(actions.Any(a => tests.Contains($"\"{a}\"", StringComparison.Ordinal) || tests.Contains($"'{a}'", StringComparison.Ordinal)),
                $"no test checks a record of the event type {type}");
        }

        // Every action of the catalog is one the core records.
        Assert.All(AuditEvents.Actions.Keys, a => Assert.True(source.Contains($"\"{a}\"", StringComparison.Ordinal), $"the core does not record {a}"));
    }

    [Fact]
    public void CA_020_5_every_call_of_the_administration_channels_is_an_action_of_the_catalog()
    {
        var proto = File.ReadAllText(Path.Combine(Root, "src", "AutomatRpa.Protocol", "Protos", "automatrpa", "admin", "v1", "admin.proto"));
        var agent = proto.IndexOf("service AgentAdmin", StringComparison.Ordinal);
        var calls = Rpc().Matches(proto).Select(m => (m.Index > agent ? AuditEvents.AgentAdministration : AuditEvents.LocalAdministration) + Snake(m.Groups[1].Value)).ToList();
        Assert.True(calls.Count > 20);
        Assert.All(calls, c => Assert.NotNull(AuditEvents.Find(c)));
        Assert.All(AuditEvents.AdministrationTypes, a => Assert.Contains(a.Key, calls));
        Assert.All(AuditEvents.AdministrationTypes.Values, t => Assert.Contains(t, AuditEvents.Types));
        Assert.Equal("local_administration", AuditEvents.Find("admin.get_status")!.Type);
        Assert.Equal("slot_passwords", AuditEvents.Find("agent_admin.stage_slot_password")!.Type);
        Assert.Null(AuditEvents.Find("admin."));
        Assert.Null(AuditEvents.Find("admin.Get-Status"));
        Assert.Null(AuditEvents.Find(null));
    }

    [Fact]
    public void CA_020_1_the_trail_refuses_a_record_outside_the_catalog_or_without_one_of_its_fields()
    {
        var complete = new AuditEntry("user", "u1", "ana", "secret.replace", "secret", "s1", "erp.login", "env-prod", "api", "allowed", "c1");
        Assert.Null(AuditEvents.Problem(complete));
        Assert.NotNull(AuditEvents.Problem(complete with { Action = "secret.peek" }));
        Assert.NotNull(AuditEvents.Problem(complete with { TargetKind = "flow" }));
        Assert.NotNull(AuditEvents.Problem(complete with { TargetKind = null, TargetId = null, TargetLabel = null }));
        Assert.NotNull(AuditEvents.Problem(complete with { TargetId = null, TargetLabel = null }));
        Assert.NotNull(AuditEvents.Problem(complete with { EnvironmentId = null }));
        Assert.NotNull(AuditEvents.Problem(complete with { CorrelationId = null }));
        Assert.NotNull(AuditEvents.Problem(complete with { Source = "web" }));
        Assert.NotNull(AuditEvents.Problem(complete with { ActorLabel = " " }));
        // A refusal may lack what it was refused before knowing; the CLI and the core have no request to correlate.
        Assert.Null(AuditEvents.Problem(complete with { Result = "denied", TargetId = null, TargetLabel = null, EnvironmentId = null }));
        Assert.Null(AuditEvents.Problem(complete with { Source = "cli", CorrelationId = null }));
        Assert.Null(AuditEvents.Problem(new AuditEntry("system", null, "core", "audit.purge", "audit_trail", null, null, null, "system", "allowed", null)));
        Assert.Null(AuditEvents.Problem(new AuditEntry("user", "u1", "ana", AuditEvents.Denied, null, null, null, null, "ui", "denied", "c1")));
        Assert.Null(AuditEvents.Problem(new AuditEntry("os_user", "S-1-5-18", "SYSTEM", "admin.get_status", null, null, null, null, "cli", "allowed", null)));

        using (var tx = PlatformDatabase.BeginShared(connection))
        {
            Assert.Throws<ArgumentException>(() => audit.Append(complete with { Action = "secret.peek" }));
            Assert.Throws<ArgumentException>(() => audit.Append(complete with { EnvironmentId = null }));
            Assert.True(audit.Append(complete) > 0);
            tx.Commit();
        }

        // A record of a request takes the request's correlation id when it has none of its own.
        using (AuditOrigin.Enter(new AuditOrigin("ui", "10.0.0.7", CorrelationId: "req-1")))
        using (var tx = PlatformDatabase.BeginShared(connection))
        {
            var origin = AuditOrigin.Current!;
            audit.Append(complete with { CorrelationId = null });
            Assert.False(origin.DeniedRecorded);
            audit.Append(new AuditEntry("user", "u1", "ana", AuditEvents.Denied, null, null, null, null, "api", "denied", null));
            Assert.True(origin.DeniedRecorded);
            Assert.True((origin with { ServiceAccountId = "sa-1" }).DeniedRecorded);
            tx.Commit();
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT source, source_address, correlation_id FROM audit_events ORDER BY id DESC LIMIT 2;";
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            Assert.Equal(("ui", "10.0.0.7", "req-1"), (rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        }
    }

    private static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AutomatRpa.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("repository root (AutomatRpa.slnx) not found");
    }

    // The C# files under a folder of the repository, but one, built output aside.
    private static string Text(string folder, string except) => string.Concat(Directory.EnumerateFiles(Path.Combine(Root, folder), "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && Path.GetFileName(f) != except)
        .Select(File.ReadAllText));

    private static string Snake(string name) => string.Concat(name.Select((c, i) => char.IsUpper(c) ? (i == 0 ? string.Empty : "_") + char.ToLowerInvariant(c) : c.ToString()));

    [GeneratedRegex(@"^\s*rpc (\w+)\(", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Rpc();
}
