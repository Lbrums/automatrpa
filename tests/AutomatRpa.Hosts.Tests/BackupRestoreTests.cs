extern alias CliHost;
extern alias CoreHost;

using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Abstractions.Runs;
using AutomatRpa.Core.Orchestration.Flows;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Vault;
using CoreHost::AutomatRpa.Core.Host;
using CoreHost::AutomatRpa.Core.Host.Admin;
using CoreHost::AutomatRpa.Core.Host.Setup;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>Backup and restore of an installation through the local CLI (RF-018, RNF-015, CA-018.4; ADR-012, decision
/// 6; ADR-013, rule 7; provisional DEC-145), over the Linux development transport of the administration channel. A
/// second data folder stands for the clean server: its own protector key, its own TLS certificate.</summary>
public sealed class BackupRestoreTests : IAsyncDisposable
{
    private const string Passphrase = "fake recovery passphrase 0001";
    private static readonly string Catalog = Path.Combine(AppContext.BaseDirectory, "Catalog");
    private static readonly AuditActor Tester = new("system", null, "tester", "system");
    private static readonly byte[] SecretValue = Encoding.UTF8.GetBytes("""{"token":"fake-token-0001"}""");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-backup-").FullName;
    private CoreRuntime? core;

    private string DataA => Path.Combine(directory, "a");

    private string DataB => Path.Combine(directory, "b");

    private string Socket => Path.Combine(directory, "admin", "admin.sock");

    private string RecoveryFile => Path.Combine(directory, "recovery.key");

    private string BackupFile => Path.Combine(directory, "backup.zip");

    public async ValueTask DisposeAsync()
    {
        await Stop();
        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    private async Task Stop()
    {
        if (core is not null)
        {
            await core.DisposeAsync();
            core = null;
        }

        SqliteConnection.ClearAllPools();
    }

    private async Task Start(string data, bool maintenance = false)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport; the named pipe has its own tests on Windows Server");
        await Stop();
        core = await CoreRuntime.StartAsync(new CoreOptions(data, "1.2.3-test")
        {
            Maintenance = maintenance,
            AgentEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApiEndpoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdminSocket = Socket,
            AdminCallers = new FixedCallers(new AdminCaller("FAKE\\admin", "S-1-5-21-1-2-3-500", "interactive", 77, 1, true, true, false, false)),
        }, cancellation: TestContext.Current.CancellationToken);
    }

    private (int Code, string Out, string Err) Run(string? input, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var reader = new StringReader(input ?? string.Empty);
        var code = Cli.Run([.. args, "--admin-socket", Socket], reader, output, error);
        return (code, output.ToString(), error.ToString());
    }

    private (int Code, string Out, string Err) Restore(string passphrase = Passphrase, string? file = null, params string[] more) =>
        Run(passphrase + "\n", ["backup", "restore", "--from", file ?? BackupFile, "--recovery-key", RecoveryFile, .. more]);

    private static List<string> Query(string data, string sql)
    {
        using var connection = PlatformDatabase.Open(Path.Combine(data, "platform.db"));
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var rows = command.ExecuteReader();
        var list = new List<string>();
        while (rows.Read())
        {
            list.Add(Convert.ToString(rows.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        }

        return list;
    }

    private static string Flow(string key, string url) => $"""
        schema: automatrpa/flow/v1
        id: {key}
        steps:
          - id: call
            uses: http.request@1.0.0
            with: {"{"} url: {url} {"}"}
        """.ReplaceLineEndings("\n");

    /// <summary>A set-up installation in <see cref="DataA"/> with a flow of two versions, a queued run with its store,
    /// step types whose files are blobs, and a secret in the vault.</summary>
    private async Task<(string Environment, string RunId)> Installation()
    {
        await Start(DataA);
        var setup = Run($"fake-Admin-pass-0001\n{Passphrase}\n", "setup", "--name", "Fake Corp", "--mode", "development", "--admin", "root.admin",
            "--tls-self-signed", "localhost,127.0.0.1", "--recovery-key-out", RecoveryFile);
        Assert.True(setup.Code == Cli.Ok, setup.Err);
        var environment = core!.Setup.Current()!.Environments.Single().Id;
        foreach (var manifest in Directory.GetFiles(Catalog, "*.json").Order(StringComparer.Ordinal).Select(File.ReadAllText))
        {
            var entry = (string)JsonNode.Parse(manifest)!["entry_point"]!["path"]!;
            core.StepTypes!.Publish(environment, manifest, new Dictionary<string, byte[]> { [entry] = Encoding.UTF8.GetBytes("# fake step\n") }, "custom", Tester);
        }

        using (var connection = PlatformDatabase.Open(core.DatabasePath))
        using (var folder = connection.CreateCommand())
        {
            folder.CommandText = "INSERT INTO folders (id, environment_id, name, created_at) VALUES ('folder', @environment, 'f', 0);";
            folder.Parameters.AddWithValue("@environment", environment);
            folder.ExecuteNonQuery();
        }

        FlowPublication published = null!;
        foreach (var url in new[] { "https://v1.example", "https://v2.example" })
        {
            published = core.PublishFlow(new FlowPublishRequest(environment, "folder", "greet.flow.yaml", Encoding.UTF8.GetBytes(Flow("greet", url)), FlowOrigin.Cli, "tester"));
            Assert.True(published.IsPublished, string.Join("; ", published.Diagnostics.Select(d => d.Code)));
        }

        var runId = core.Queue!.Enqueue(new RunRequest(environment, published.FlowId!, published.VersionId!, RunPriority.Normal, TriggerKind.Api, "tester", "sha256:00", []));
        using (var vault = VaultStore.Open(Path.Combine(DataA, VaultStore.FileName), new HostProtectorKeys(DataA), TimeProvider.System))
        {
            vault.Put(new SecretRef("secret-1", environment, "token"), SecretValue);
        }

        return (environment, runId);
    }

    private static string Snapshot(string data) => string.Join("\n",
        Query(data, "SELECT id || ':' || flow_key FROM flows ORDER BY id;")
            .Concat(Query(data, "SELECT id || ':' || flow_id || ':' || version_number || ':' || content_hash FROM flow_versions ORDER BY id;"))
            .Concat(Query(data, "SELECT id || ':' || state || ':' || store_path FROM runs ORDER BY id;"))
            .Concat(Query(data, "SELECT id || ':' || action FROM audit_events WHERE action NOT LIKE 'admin.%' ORDER BY id;")));

    [Fact]
    public async Task CA_018_4_a_backup_restored_on_a_clean_server_with_the_recovery_key_reproduces_flows_versions_history_and_secrets()
    {
        var (environment, runId) = await Installation();
        var installationId = core!.Setup.Current()!.Id;
        // In maintenance mode nothing is dispatched, so the state compared below is the state the backup holds.
        await Start(DataA, maintenance: true);
        var created = Run(null, "backup", "create", "--out", BackupFile);
        Assert.True(created.Code == Cli.Ok, created.Err);
        Assert.Contains("installation: Fake Corp", created.Out, StringComparison.Ordinal);
        var expected = Snapshot(DataA);
        await Stop();

        // The clean server: a core in maintenance mode on an empty data folder.
        await Start(DataB, maintenance: true);
        var restored = Restore();
        Assert.True(restored.Code == Cli.Ok, restored.Err);
        Assert.Contains("staged", restored.Out, StringComparison.Ordinal);
        Assert.Null(core!.Setup.Current());

        // The next start applies it; the TLS certificate belongs to the server, so it is set again in maintenance.
        await Start(DataB, maintenance: true);
        Assert.Equal(installationId, core!.Setup.Current()!.Id);
        Assert.False(Directory.Exists(Path.Combine(DataB, "restore")));
        // Before the restored core operates, which dispatches the queued run.
        Assert.Equal(expected, Snapshot(DataB));
        var tls = Run(null, "tls", "set-certificate", "--tls-self-signed", "localhost");
        Assert.True(tls.Code == Cli.Ok, tls.Err);
        await Start(DataB);
        Assert.True(core!.Operating);
        var storePath = Query(DataB, $"SELECT store_path FROM runs WHERE id = '{runId}';").Single();
        using (RunStore.Open(Path.Combine(DataB, storePath)))
        {
        }

        Assert.NotEmpty(Directory.GetFiles(Path.Combine(DataB, "blobs"), "*", SearchOption.AllDirectories));
        Assert.Equal(["os_user|FAKE\\admin|allowed|applied"],
            Query(DataB, "SELECT actor_kind || '|' || actor_label || '|' || result || '|' || json_extract(detail, '$.stage') FROM audit_events WHERE action = 'admin.restore_backup';"));

        // The secret opens with the new server's protector; the old server's protector is retired (ADR-012, decision 6).
        var secret = new SecretRef("secret-1", environment, "token");
        using (var vault = VaultStore.Open(Path.Combine(DataB, VaultStore.FileName), new HostProtectorKeys(DataB), TimeProvider.System))
        {
            Assert.Equal(SecretValue, vault.Read(secret));
        }

        Assert.Throws<VaultException>(() => VaultStore.Open(Path.Combine(DataB, VaultStore.FileName), new HostProtectorKeys(DataA), TimeProvider.System).Dispose());

        // A rotation works after the restore, and the secret survives it (ADR-012, CA-018.4 prototype criteria).
        var rotated = Run(null, "vault", "rotate-master-key");
        Assert.True(rotated.Code == Cli.Ok, rotated.Err);
        using (var vault = VaultStore.Open(Path.Combine(DataB, VaultStore.FileName), new HostProtectorKeys(DataB), TimeProvider.System))
        {
            Assert.Equal(SecretValue, vault.Read(secret));
        }
    }

    [Fact]
    public async Task CA_018_4_a_restore_applied_by_a_normal_start_on_another_server_waits_for_its_tls_certificate()
    {
        await Installation();
        var installationId = core!.Setup.Current()!.Id;
        Assert.Equal(Cli.Ok, Run(null, "backup", "create", "--out", BackupFile).Code);
        await Start(DataB, maintenance: true);
        var restored = Restore();
        Assert.True(restored.Code == Cli.Ok, restored.Err);

        // 'automatrpa maintenance off' starts the core normally: it applies the restore and, with no certificate of
        // this server yet, keeps the local administration channel open instead of stopping (finding V-6).
        await Start(DataB);
        Assert.Equal(installationId, core!.Setup.Current()!.Id);
        Assert.False(core!.Operating);
        var tls = Run(null, "tls", "set-certificate", "--tls-self-signed", "localhost");
        Assert.True(tls.Code == Cli.Ok, tls.Err);
        await Start(DataB);
        Assert.True(core!.Operating);
    }

    [Fact]
    public async Task CA_018_4_a_wrong_passphrase_or_another_recovery_key_restores_nothing()
    {
        await Installation();
        Assert.Equal(Cli.Ok, Run(null, "backup", "create", "--out", BackupFile).Code);
        await Start(DataB, maintenance: true);

        var wrong = Restore("not the fake passphrase 0001");

        Assert.Equal(1, wrong.Code);
        Assert.Contains("passphrase is wrong", wrong.Err, StringComparison.Ordinal);
        File.Move(RecoveryFile, RecoveryFile + ".a");
        File.WriteAllBytes(RecoveryFile, RecoveryKey.Create(Passphrase).EncryptedPrivateKey);
        var other = Restore();
        Assert.Equal(1, other.Code);
        Assert.Contains("not the one of the installation", other.Err, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(DataB, "restore")));
        await Start(DataB, maintenance: true);
        Assert.Null(core!.Setup.Current());
    }

    [Fact]
    public async Task CA_018_4_a_backup_changed_after_it_was_made_is_refused_before_anything_is_staged()
    {
        await Installation();
        Assert.Equal(Cli.Ok, Run(null, "backup", "create", "--out", BackupFile).Code);
        await Start(DataB, maintenance: true);

        // A file of the data folder changed: its hash no longer matches the manifest.
        var damaged = Path.Combine(directory, "damaged.zip");
        Rewrite(BackupFile, damaged, (name, bytes) => name.StartsWith("blobs/", StringComparison.Ordinal) ? [.. bytes, (byte)'x'] : bytes);
        var refused = Restore(file: damaged);
        Assert.Equal(1, refused.Code);
        Assert.Contains("is damaged", refused.Err, StringComparison.Ordinal);

        // The manifest changed: its seal no longer matches.
        var changed = Path.Combine(directory, "changed.zip");
        Rewrite(BackupFile, changed, (name, bytes) => name == "manifest.json" ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("Fake Corp", "Fake Evil", StringComparison.Ordinal)) : bytes);
        refused = Restore(file: changed);
        Assert.Equal(1, refused.Code);
        Assert.Contains("was changed after the core made it", refused.Err, StringComparison.Ordinal);

        // A file the manifest does not list.
        var added = Path.Combine(directory, "added.zip");
        Rewrite(BackupFile, added, (_, bytes) => bytes, ("runs/extra.txt", "fake"u8.ToArray()));
        refused = Restore(file: added);
        Assert.Equal(1, refused.Code);
        Assert.Contains("does not list", refused.Err, StringComparison.Ordinal);

        Assert.False(Directory.Exists(Path.Combine(DataB, "restore")));
        await Start(DataB, maintenance: true);
        Assert.Null(core!.Setup.Current());
    }

    [Fact]
    public async Task ADR_013_rule_7_the_cli_reports_why_the_core_refused_a_restore_before_the_upload_ended()
    {
        await Installation();
        Assert.Equal(Cli.Ok, Run(null, "backup", "create", "--out", BackupFile).Code);

        // A large backup: the operating core refuses on the first message, while the CLI is still sending.
        var large = Path.Combine(directory, "large.zip");
        Rewrite(BackupFile, large, (_, bytes) => bytes, ("runs/large.bin", RandomNumberGenerator.GetBytes(64 * 1024 * 1024)));
        var refused = Restore(file: large);
        Assert.Equal(1, refused.Code);
        Assert.Contains("maintenance mode only", refused.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADR_013_rule_7_a_restore_runs_in_maintenance_mode_only_and_never_replaces_an_installation_unasked()
    {
        var (_, runId) = await Installation();
        Assert.Equal(Cli.Ok, Run(null, "backup", "create", "--out", BackupFile).Code);

        var operating = Restore();
        Assert.Equal(1, operating.Code);
        Assert.Contains("maintenance mode only", operating.Err, StringComparison.Ordinal);

        // After the backup a second run; restoring the backup on the same server takes the installation back to it.
        var later = core!.Queue!.Enqueue(new RunRequest(core.Setup.Current()!.Environments.Single().Id, Query(DataA, "SELECT id FROM flows;").Single(),
            Query(DataA, "SELECT id FROM flow_versions ORDER BY version_number DESC LIMIT 1;").Single(), RunPriority.Normal, TriggerKind.Api, "tester", "sha256:01", []));
        await Start(DataA, maintenance: true);
        var unasked = Restore();
        Assert.Equal(1, unasked.Code);
        Assert.Contains("--replace", unasked.Err, StringComparison.Ordinal);

        var replaced = Restore(more: "--replace");
        Assert.True(replaced.Code == Cli.Ok, replaced.Err);
        await Start(DataA);
        Assert.True(core!.Operating);
        Assert.Equal([runId], Query(DataA, "SELECT id FROM runs;"));
        Assert.DoesNotContain(later, Query(DataA, "SELECT id FROM runs;"));
        // The same server keeps its protector key: the vault opens as before.
        using var vault = VaultStore.Open(Path.Combine(DataA, VaultStore.FileName), new HostProtectorKeys(DataA), TimeProvider.System);
        Assert.Equal(SecretValue, vault.Read(new SecretRef("secret-1", core.Setup.Current()!.Environments.Single().Id, "token")));
    }

    [Fact]
    public async Task RF_018_a_backup_needs_a_set_up_installation_and_goes_to_a_new_file()
    {
        await Start(DataA);
        var empty = Run(null, "backup", "create", "--out", BackupFile);
        Assert.Equal(1, empty.Code);
        Assert.Contains("not set up", empty.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(BackupFile));

        File.WriteAllText(BackupFile, "kept");
        Assert.Equal(Cli.NoInput, Run(null, "backup", "create", "--out", BackupFile).Code);
        Assert.Equal("kept", File.ReadAllText(BackupFile));
        Assert.Equal(Cli.Usage, Run(null, "backup", "restore", "--from", BackupFile).Code);
        Assert.Equal(Cli.NoInput, Restore().Code);
    }

    [Fact]
    public void CA_018_4_a_restore_staged_half_way_is_dropped_and_one_staged_whole_is_applied_again_after_a_stop()
    {
        // Fake files named as the stores, outside the folder whose audit trails the disposal scans.
        var data = Directory.CreateTempSubdirectory("arp-restore-apply-").FullName;
        try
        {
            ApplyPending(data);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    private static void ApplyPending(string data)
    {
        Directory.CreateDirectory(Path.Combine(data, "restore", "staged"));
        File.WriteAllText(Path.Combine(data, "platform.db"), "live");
        File.WriteAllText(Path.Combine(data, "restore", "staged", "platform.db"), "staged");
        var keys = new HostProtectorKeys(data);

        // No ready file: the upload stopped before the restore was staged whole.
        Assert.Null(InstallationBackups.ApplyPending(data, keys));
        Assert.Equal("live", File.ReadAllText(Path.Combine(data, "platform.db")));
        Assert.False(Directory.Exists(Path.Combine(data, "restore")));

        // Staged whole, then a start that stopped after moving the platform database: the next start finishes.
        Directory.CreateDirectory(Path.Combine(data, "restore", "staged", "runs", "2026"));
        File.WriteAllText(Path.Combine(data, "restore", "staged", "runs", "2026", "x"), "run");
        File.WriteAllText(Path.Combine(data, "restore", "ready.json"),
            """{"backupId":"b-1","installationId":"i-1","actorId":"S-1","actorLabel":"FAKE\\admin","retiredProtectors":[]}""");
        File.WriteAllText(Path.Combine(data, "platform.db"), "staged");
        Directory.CreateDirectory(Path.Combine(data, "runs", "old"));
        var applied = InstallationBackups.ApplyPending(data, keys);
        Assert.Equal(new AppliedRestore("b-1", "i-1", "S-1", "FAKE\\admin"), applied);
        Assert.Equal("staged", File.ReadAllText(Path.Combine(data, "platform.db")));
        Assert.Equal("run", File.ReadAllText(Path.Combine(data, "runs", "2026", "x")));
        Assert.False(Directory.Exists(Path.Combine(data, "runs", "old")));
        Assert.False(Directory.Exists(Path.Combine(data, "restore")));
    }

    /// <summary>Copies a backup, changing entries and adding others.</summary>
    private static void Rewrite(string from, string to, Func<string, byte[], byte[]> change, params (string Name, byte[] Content)[] extra)
    {
        using var source = ZipFile.OpenRead(from);
        using var target = ZipFile.Open(to, ZipArchiveMode.Create);
        foreach (var entry in source.Entries)
        {
            using var input = entry.Open();
            using var copy = new MemoryStream();
            input.CopyTo(copy);
            using var output = target.CreateEntry(entry.FullName).Open();
            output.Write(change(entry.FullName, copy.ToArray()));
        }

        foreach (var (name, content) in extra)
        {
            using var output = target.CreateEntry(name).Open();
            output.Write(content);
        }
    }

    private sealed class FixedCallers(AdminCaller? caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }
}
