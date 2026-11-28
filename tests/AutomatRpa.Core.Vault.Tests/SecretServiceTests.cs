using System.Security.Cryptography;
using System.Text;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Secrets;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Vault.Tests;

/// <summary>Secrets of the vault module (RF-011) over a migrated platform database and a real vault store: write-only
/// values, delivery only to authorized flows (CA-011.3), only of accepted types, every delivery and refusal
/// audited without the value (CA-011.6), and nothing that returns a value (CA-011.1). Values are obviously fake.</summary>
public sealed class SecretServiceTests : IDisposable
{
    private const string Token = """{"token":"FAKE-TOKEN-0001-xyzzy"}""";
    private static readonly RecoveryKeyFile Recovery = RecoveryKey.Create("fake recovery passphrase 0002");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-secrets-").FullName;
    private readonly RSA protector = RSA.Create(2048);
    private readonly FixedClock clock = new();
    private readonly SqliteConnection connection;
    private readonly VaultStore vault;
    private readonly AuditTrail audit;

    public SecretServiceTests()
    {
        var database = Path.Combine(directory, "platform.db");
        new Migrator(clock).Migrate(database, PlatformMigrations.All);
        connection = PlatformDatabase.Open(database);
        Sql("""
            INSERT INTO environments (id, kind, name) VALUES ('env-prod', 'production', 'prod'), ('env-dev', 'development', 'dev');
            INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder-prod', 'env-prod', 'p', 0), ('folder-dev', 'env-dev', 'd', 0);
            INSERT INTO flows (id, environment_id, folder_id, flow_key, created_by, created_at) VALUES
              ('flow-a', 'env-prod', 'folder-prod', 'flow_a', 'tester', 0), ('flow-b', 'env-prod', 'folder-prod', 'flow_b', 'tester', 0),
              ('flow-dev', 'env-dev', 'folder-dev', 'flow_dev', 'tester', 0);
            """);
        var vaultPath = Path.Combine(directory, VaultStore.FileName);
        VaultStore.Create(vaultPath, new ProtectorKey("test", "p", protector.ExportSubjectPublicKeyInfo()), Recovery.PublicKey, clock);
        vault = VaultStore.Open(vaultPath, new Keys(protector), clock);
        audit = new AuditTrail(connection, clock);
        Service = new SecretService(connection, vault, audit, new EnvironmentKinds(connection), clock);
    }

    private SecretService Service { get; }

    private static AuditActor Admin { get; } = new("os_user", "S-1-5-21-0-0-0-500", "FAKE\\admin", "cli");

    public void Dispose()
    {
        vault.Dispose();
        connection.Dispose();
        protector.Dispose();
        VaultPools.Clear(directory);
        Directory.Delete(directory, recursive: true);
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static SecretDeliveryRequest Request(string flow = "flow-a", string environment = "env-prod", params CredentialRequest[] credentials) =>
        new("run-1", "step-run-1", "call", environment, flow, credentials.Length == 0 ? [new CredentialRequest("auth", "erp-api", ["token"])] : credentials);

    private void Sql(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private List<(string Action, string Result, string? Target, string Detail)> AuditRows()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT action, result, target_label, detail FROM audit_events ORDER BY id;";
        using var rows = command.ExecuteReader();
        var list = new List<(string, string, string?, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetString(2), rows.GetString(3)));
        }

        return list;
    }

    private static string Text(DeliveredCredential credential) => Encoding.UTF8.GetString(credential.Value);

    [Fact]
    public void CA_011_3_only_an_authorized_flow_receives_the_secret()
    {
        Service.Create("env-prod", "erp-api", "token", Bytes(Token), allFlows: false, Admin);
        Service.Authorize("env-prod", "erp-api", "flow-a", Admin);

        var allowed = Service.Deliver(Request("flow-a"));
        var refused = Service.Deliver(Request("flow-b"));

        var credential = Assert.Single(allowed.Credentials);
        Assert.Equal(("auth", "token", Token), (credential.Name, credential.Kind, Text(credential)));
        allowed.Wipe();
        Assert.All(credential.Value, b => Assert.Equal(0, b));
        Assert.Empty(refused.Credentials);
        Assert.Equal(new SecretRefusal("permanent", "secret_not_authorized", "auth"), refused.Refusal);
    }

    [Fact]
    public void CA_013_5_a_reused_browser_session_is_delivered_only_to_a_flow_authorized_in_the_vault()
    {
        // The saved browser state (cookies, storage) is a generic secret like any other (RF-013, DEC-131): the
        // SDK's browser helper opens its context from it, and only an authorized flow's attempt receives it.
        const string session = """{"value":"{\"cookies\":[{\"name\":\"sid\",\"value\":\"FAKE-SESSION-0001\",\"domain\":\"portal.example.test\",\"path\":\"/\"}],\"origins\":[]}"}""";
        Service.Create("env-prod", "portal-session", "generic", Bytes(session), allFlows: false, Admin);
        Service.Authorize("env-prod", "portal-session", "flow-a", Admin);
        var wanted = new CredentialRequest("session", "portal-session", ["generic"]);

        var allowed = Service.Deliver(Request("flow-a", "env-prod", wanted));
        var refused = Service.Deliver(Request("flow-b", "env-prod", wanted));

        var credential = Assert.Single(allowed.Credentials);
        Assert.Equal(("session", "generic", session), (credential.Name, credential.Kind, Text(credential)));
        Assert.Empty(refused.Credentials);
        Assert.Equal(new SecretRefusal("permanent", "secret_not_authorized", "session"), refused.Refusal);
    }

    [Fact]
    public void CA_011_3_a_flow_taken_off_the_list_no_longer_receives_the_secret()
    {
        Service.Create("env-prod", "erp-api", "token", Bytes(Token), allFlows: false, Admin);
        Service.Authorize("env-prod", "erp-api", "flow-a", Admin);
        Service.Authorize("env-prod", "erp-api", "flow-a", Admin);

        Service.Unauthorize("env-prod", "erp-api", "flow-a", Admin);

        Assert.Equal("secret_not_authorized", Service.Deliver(Request()).Refusal?.Code);
    }

    [Fact]
    public void CA_011_6_each_delivery_and_each_refusal_is_audited_without_the_value()
    {
        var id = Service.Create("env-prod", "erp-api", "token", Bytes(Token), allFlows: false, Admin);
        Service.Authorize("env-prod", "erp-api", "flow-a", Admin);

        Service.Deliver(Request("flow-a")).Wipe();
        Service.Deliver(Request("flow-b"));

        var rows = AuditRows();
        Assert.Equal(["secret.create", "secret.authorize_flow", "secret.deliver", "secret.deliver"], rows.Select(r => r.Action));
        Assert.Equal(("allowed", "erp-api"), (rows[2].Result, rows[2].Target));
        Assert.Equal("""{"run_id":"run-1","step_run_id":"step-run-1","step":"call","flow_id":"flow-a","credential":"auth","revision":1}""", rows[2].Detail);
        Assert.Equal(("denied", """{"run_id":"run-1","step_run_id":"step-run-1","step":"call","flow_id":"flow-b","credential":"auth","revision":1,"code":"secret_not_authorized"}"""),
            (rows[3].Result, rows[3].Detail));
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM audit_events WHERE target_id = @id AND correlation_id = 'run-1' AND actor_kind = 'system' AND source = 'system';";
        command.Parameters.AddWithValue("@id", id);
        Assert.Equal(2L, command.ExecuteScalar());
        Assert.Null(audit.FirstBroken());
    }

    [Fact]
    public void CA_011_6_the_smtp_credential_of_the_notifications_is_released_to_the_core_audited_without_the_value()
    {
        const string Login = """{"username":"rpa-mailer","password":"FAKE-SMTP-PASS-0001"}""";
        Service.Create("env-prod", "smtp.notifications", "username_password", Bytes(Login), allFlows: false, Admin);

        // RF-015: the core's own mail sender needs no flow on the list; another type or name is refused.
        var released = Service.Release("env-prod", "smtp.notifications", "username_password", "notification.smtp");
        Assert.Equal(Login, Text(released!));
        Assert.Null(Service.Release("env-prod", "smtp.notifications", "token", "notification.smtp"));
        Assert.Null(Service.Release("env-prod", "smtp.other", "username_password", "notification.smtp"));

        var rows = AuditRows().Where(r => r.Action == "secret.deliver").ToList();
        Assert.Equal(["allowed", "denied", "denied"], rows.Select(r => r.Result));
        Assert.Equal("""{"purpose":"notification.smtp"}""", rows[0].Detail);
        Assert.Equal("""{"purpose":"notification.smtp","code":"secret_kind_not_accepted"}""", rows[1].Detail);
        Assert.All(rows, r => Assert.DoesNotContain("FAKE-SMTP-PASS", r.Detail, StringComparison.Ordinal));
        Assert.Null(audit.FirstBroken());
    }

    [Fact]
    public void CA_011_1_no_table_or_file_of_the_platform_database_holds_the_value()
    {
        Service.Create("env-prod", "erp-api", "token", Bytes(Token), allFlows: false, Admin);
        Service.Authorize("env-prod", "erp-api", "flow-a", Admin);
        Service.Replace("env-prod", "erp-api", Bytes("""{"token":"FAKE-TOKEN-0002-xyzzy"}"""), Admin);
        Service.Deliver(Request()).Wipe();

        var files = Directory.GetFiles(directory).Select(ReadShared).ToList();
        foreach (var value in new[] { "FAKE-TOKEN-0001-xyzzy", "FAKE-TOKEN-0002-xyzzy" })
        {
            Assert.All(files, f => Assert.Equal(-1, f.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value))));
        }

        var metadata = Service.Metadata("env-prod", "erp-api")!;
        Assert.Equal(("erp-api", "token", 2, false), (metadata.Name, metadata.Kind, metadata.Revision, metadata.AllFlowsAllowed));
        Assert.Null(Service.Metadata("env-prod", "missing"));
    }

    [Fact]
    public void RF_011_replacing_a_value_needs_no_change_to_the_flows_and_is_audited()
    {
        Service.Create("env-prod", "erp-api", "token", Bytes(Token), allFlows: false, Admin);
        Service.Authorize("env-prod", "erp-api", "flow-a", Admin);

        Service.Replace("env-prod", "erp-api", Bytes("""{"token":"FAKE-TOKEN-0002-xyzzy"}"""), Admin);

        var delivered = Service.Deliver(Request());
        Assert.Equal("""{"token":"FAKE-TOKEN-0002-xyzzy"}""", Text(Assert.Single(delivered.Credentials)));
        delivered.Wipe();
        Assert.Contains(AuditRows(), r => r is ("secret.replace", "allowed", "erp-api", """{"revision":2}"""));
        Assert.Throws<KeyNotFoundException>(() => Service.Replace("env-prod", "missing", Bytes(Token), Admin));
        Assert.Throws<ArgumentException>(() => Service.Replace("env-prod", "erp-api", Bytes("""{"username":"u","password":"p"}"""), Admin));
    }

    [Fact]
    public void RF_011_secrets_are_separate_per_environment_and_a_missing_one_is_refused()
    {
        Service.Create("env-dev", "erp-api", "token", Bytes(Token), allFlows: true, Admin);

        var refusal = Service.Deliver(Request("flow-a", "env-prod")).Refusal;

        Assert.Equal(new SecretRefusal("permanent", "secret_not_found", "auth"), refusal);
        Assert.Contains(AuditRows(), r => r is ("secret.deliver", "denied", "erp-api", _) && r.Detail.Contains("\"code\":\"secret_not_found\"", StringComparison.Ordinal));
    }

    [Fact]
    public void CA_004_7_a_secret_of_a_type_the_step_does_not_accept_is_refused()
    {
        Service.Create("env-prod", "erp-login", "username_password", Bytes("""{"username":"fake-user","password":"fake-password"}"""), allFlows: false, Admin);
        Service.Authorize("env-prod", "erp-login", "flow-a", Admin);

        var refusal = Service.Deliver(Request(credentials: new CredentialRequest("auth", "erp-login", ["token"]))).Refusal;

        Assert.Equal(new SecretRefusal("permanent", "secret_kind_not_accepted", "auth"), refusal);
    }

    [Fact]
    public void RF_011_a_free_list_works_only_in_a_development_environment()
    {
        Service.Create("env-dev", "dev-api", "token", Bytes(Token), allFlows: true, Admin);
        var delivered = Service.Deliver(Request("flow-dev", "env-dev", new CredentialRequest("auth", "dev-api", ["token"])));
        Assert.Single(delivered.Credentials);
        delivered.Wipe();

        Assert.Throws<ArgumentException>(() => Service.Create("env-prod", "prod-api", "token", Bytes(Token), allFlows: true, Admin));
        Assert.Null(Service.Metadata("env-prod", "prod-api"));

        // A free list that reached a production row anyway (a restored or altered database) is not honored.
        Service.Create("env-prod", "prod-api", "token", Bytes(Token), allFlows: false, Admin);
        Sql("UPDATE secrets SET all_flows_allowed = 1 WHERE name = 'prod-api';");
        Assert.Equal("secret_not_authorized", Service.Deliver(Request("flow-a", "env-prod", new CredentialRequest("auth", "prod-api", ["token"]))).Refusal?.Code);
    }

    [Fact]
    public void RF_011_one_refused_credential_releases_none_of_the_others()
    {
        Service.Create("env-prod", "erp-api", "token", Bytes(Token), allFlows: false, Admin);
        Service.Authorize("env-prod", "erp-api", "flow-a", Admin);

        var result = Service.Deliver(Request("flow-a", "env-prod",
            new CredentialRequest("auth", "erp-api", ["token"]), new CredentialRequest("proxy", "missing", ["token"])));

        Assert.Empty(result.Credentials);
        Assert.Equal(new SecretRefusal("permanent", "secret_not_found", "proxy"), result.Refusal);
    }

    [Fact]
    public void RF_011_a_value_the_vault_cannot_open_fails_the_delivery_as_internal()
    {
        var id = Service.Create("env-prod", "erp-api", "token", Bytes(Token), allFlows: false, Admin);
        Service.Authorize("env-prod", "erp-api", "flow-a", Admin);
        // The metadata says the secret lives in another environment than its stored value.
        Sql($"UPDATE secrets SET environment_id = 'env-dev' WHERE id = '{id}';");

        var result = Service.Deliver(Request("flow-a", "env-dev"));

        Assert.Equal(new SecretRefusal("internal", "secret_unreadable", "auth"), result.Refusal);
        Assert.Contains(AuditRows(), r => r is ("secret.deliver", "failed", "erp-api", _));
    }

    [Fact]
    public void RF_011_without_an_open_vault_nothing_is_written_or_delivered()
    {
        var closed = new SecretService(connection, null, audit, new EnvironmentKinds(connection), clock);

        Assert.Throws<InvalidOperationException>(() => closed.Create("env-prod", "erp-api", "token", Bytes(Token), allFlows: false, Admin));
        Service.Create("env-prod", "erp-api", "token", Bytes(Token), allFlows: false, Admin);
        Service.Authorize("env-prod", "erp-api", "flow-a", Admin);

        Assert.Equal(new SecretRefusal("internal", "vault_unavailable", "auth"), closed.Deliver(Request()).Refusal);
        Assert.Empty(closed.Deliver(Request(credentials: [])).Credentials);
    }

    [Fact]
    public void RF_011_deleting_a_secret_removes_its_metadata_and_its_value()
    {
        Service.Create("env-prod", "erp-api", "token", Bytes(Token), allFlows: false, Admin);
        Service.Authorize("env-prod", "erp-api", "flow-a", Admin);

        Assert.True(Service.Delete("env-prod", "erp-api", Admin));
        Assert.False(Service.Delete("env-prod", "erp-api", Admin));

        Assert.Null(Service.Metadata("env-prod", "erp-api"));
        Assert.Equal("secret_not_found", Service.Deliver(Request()).Refusal?.Code);
        Assert.Contains(AuditRows(), r => r.Action == "secret.delete");
        Assert.Throws<KeyNotFoundException>(() => Service.Authorize("env-prod", "erp-api", "flow-a", Admin));
        Assert.Throws<KeyNotFoundException>(() => Service.Unauthorize("env-prod", "erp-api", "flow-a", Admin));
    }

    [Theory]
    [InlineData("Bad-Name", "token", """{"token":"x"}""")]
    [InlineData("name\n", "token", """{"token":"x"}""")]
    [InlineData("", "token", """{"token":"x"}""")]
    [InlineData("ok", "password", """{"token":"x"}""")]
    [InlineData("ok", "token", """{"token":1}""")]
    [InlineData("ok", "token", """{"token":"x","extra":"y"}""")]
    [InlineData("ok", "token", """{"token":"x","token":"y"}""")]
    [InlineData("ok", "token", """{}""")]
    [InlineData("ok", "token", """["x"]""")]
    [InlineData("ok", "token", """{"token":"x"} {}""")]
    [InlineData("ok", "token", """{"token":"x" """)]
    [InlineData("ok", "username_password", """{"username":"u"}""")]
    public void RF_011_a_bad_name_type_or_value_is_refused_without_quoting_the_value(string name, string kind, string value)
    {
        var error = Assert.Throws<ArgumentException>(() => Service.Create("env-prod", name, kind, Bytes(value), allFlows: false, Admin));

        Assert.DoesNotContain("\"x\"", error.Message, StringComparison.Ordinal);
        Assert.Null(Service.Metadata("env-prod", "ok"));
    }

    [Theory]
    [InlineData("username_password", """{"username":"fake","password":"fake"}""")]
    [InlineData("certificate", """{"certificate_pem":"fake","private_key_pem":"fake","chain_pem":"fake"}""")]
    [InlineData("ssh_key", """{"private_key":"fake","passphrase":"fake","username":"fake"}""")]
    [InlineData("oauth_client", """{"client_id":"fake","client_secret":"fake","token_url":"https://idp.example/token","scope":"read"}""")]
    [InlineData("generic", """{"value":"fake"}""")]
    public void RF_011_every_secret_type_of_the_step_contract_is_accepted(string kind, string value)
    {
        Service.Create("env-prod", "s", kind, Bytes(value), allFlows: false, Admin);

        Assert.Equal(kind, Service.Metadata("env-prod", "s")!.Kind);
        Assert.Throws<InvalidOperationException>(() => Service.Create("env-prod", "s", kind, Bytes(value), allFlows: false, Admin));
    }

    private sealed class Keys(RSA key) : IProtectorKeys
    {
        public RSA? Open(string kind, string keyName)
        {
            var copy = RSA.Create();
            copy.ImportParameters(key.ExportParameters(includePrivateParameters: true));
            return copy;
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    }

    /// <summary>The bytes of <paramref name="path"/>, read while SQLite still holds the file open: Windows refuses a
    /// read that does not share writes and deletes with it. SQLite removes its <c>-wal</c> and <c>-shm</c> files when
    /// the last connection closes, so a file listed a moment ago may be gone: it then holds nothing.</summary>
    private static byte[] ReadShared(string path)
    {
        // The -shm file is the WAL index: page numbers and checksums, never row data. Windows keeps parts of it
        // locked while a connection is open, so it is not read.
        if (path.EndsWith("-shm", StringComparison.Ordinal))
        {
            return [];
        }

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            file.CopyTo(copy);
            return copy.ToArray();
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }
}
