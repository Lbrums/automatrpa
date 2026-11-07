using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Vault.Tests;

/// <summary>The vault store, format arp-vault/1 (ADR-012, RF-011). The PoC-08 cases made permanent (ADR-012,
/// "Validação"): round trip, the file scan (CA-011.2), replacement, the six tamperings, rotation with readers
/// (CA-011.5), a failure inside the rotation, restore with the recovery key (CA-018.4) and protector change. The
/// protector keys are RSA keys held by the test; the CNG key store of Windows has tests of its own.</summary>
public sealed class VaultStoreTests : IDisposable
{
    private const string Passphrase = "fake recovery passphrase 0001";

    // One recovery key for the whole class: PBKDF2 with 600 000 iterations takes a moment.
    private static readonly RecoveryKeyFile Recovery = RecoveryKey.Create(Passphrase);

    private readonly string directory = Directory.CreateTempSubdirectory("arp-vault-").FullName;
    private readonly TestKeys keys = new();
    private readonly Clock clock = new();

    private string Path => System.IO.Path.Combine(directory, VaultStore.FileName);

    public void Dispose()
    {
        keys.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    private VaultStore NewVault(string keyName = "protector-a")
    {
        VaultStore.Create(Path, keys.Add(keyName), Recovery.PublicKey, clock);
        return VaultStore.Open(Path, keys, clock);
    }

    private static SecretRef Secret(string id, string environment = "env-dev", string kind = "token") => new(id, environment, kind);

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string Text(byte[] value)
    {
        try
        {
            return Encoding.UTF8.GetString(value);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(value);
        }
    }

    private void Sql(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={Path};Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={Path};Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Theory]
    [InlineData("username_password")]
    [InlineData("token")]
    [InlineData("certificate")]
    [InlineData("ssh_key")]
    [InlineData("oauth_client")]
    [InlineData("generic")]
    [InlineData("second_factor")]
    public void ADR_012_every_kind_of_secret_comes_back_as_written(string kind)
    {
        using var vault = NewVault();
        var value = Bytes($"fake-{kind}-value-é-✓");

        Assert.Equal(1, vault.Put(Secret("s1", kind: kind), value));

        Assert.Equal($"fake-{kind}-value-é-✓", Text(vault.Read(Secret("s1", kind: kind))));
    }

    [Fact]
    public void CA_011_2_the_vault_files_read_without_the_master_key_reveal_no_value()
    {
        var values = Enumerable.Range(0, 50).Select(i => $"FAKE-SECRET-VALUE-{i:D4}-xyzzy").ToList();
        using (var vault = NewVault())
        {
            for (var i = 0; i < values.Count; i++)
            {
                vault.Put(Secret($"s{i}"), Bytes(values[i]));
            }

            // Scan while the store is open: the write-ahead log and its index are on disk too.
            var files = Directory.GetFiles(directory).Select(ReadShared).ToList();
            Assert.Contains(files, f => f.Length > 0);
            foreach (var value in values)
            {
                foreach (var encoding in new Encoding[] { Encoding.UTF8, Encoding.Unicode })
                {
                    var needle = encoding.GetBytes(value);
                    Assert.All(files, f => Assert.Equal(-1, f.AsSpan().IndexOf(needle)));
                }
            }
        }
    }

    [Fact]
    public void ADR_012_replacing_a_secret_keeps_one_version_and_leaves_no_copy_of_the_old_ciphertext()
    {
        using var vault = NewVault();
        vault.Put(Secret("s1"), Bytes("fake old value"));
        var old = (byte[])Scalar("SELECT value FROM secret_values WHERE secret_id = 's1'")!;

        Assert.Equal(2, vault.Put(Secret("s1"), Bytes("fake new value")));

        Assert.Equal("fake new value", Text(vault.Read(Secret("s1"))));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM secret_values WHERE secret_id = 's1'"));
        Assert.All(Directory.GetFiles(directory), f => Assert.Equal(-1, ReadShared(f).AsSpan().IndexOf(old.AsSpan(28))));
    }

    [Theory]
    [InlineData("bit_flip")]
    [InlineData("swapped_value")]
    [InlineData("swapped_data_key")]
    [InlineData("environment")]
    [InlineData("kind")]
    [InlineData("version")]
    public void ADR_012_a_tampered_value_is_refused(string tampering)
    {
        using var vault = NewVault();
        vault.Put(Secret("s1"), Bytes("fake value one"));
        vault.Put(Secret("s2"), Bytes("fake value two"));
        var read = Secret("s1");
        switch (tampering)
        {
            case "bit_flip":
                var blob = (byte[])Scalar("SELECT value FROM secret_values WHERE secret_id = 's1'")!;
                blob[^1] ^= 1;
                Sql($"UPDATE secret_values SET value = x'{Convert.ToHexString(blob)}' WHERE secret_id = 's1'");
                break;
            case "swapped_value":
                Sql("UPDATE secret_values SET value = (SELECT value FROM secret_values WHERE secret_id = 's2') WHERE secret_id = 's1'");
                break;
            case "swapped_data_key":
                Sql("UPDATE secret_values SET data_key = (SELECT data_key FROM secret_values WHERE secret_id = 's2') WHERE secret_id = 's1'");
                break;
            case "environment":
                read = Secret("s1", environment: "env-prod");
                break;
            case "kind":
                read = Secret("s1", kind: "username_password");
                break;
            case "version":
                Sql("UPDATE secret_values SET version = 7 WHERE secret_id = 's1'");
                break;
        }

        Assert.Throws<VaultException>(() => vault.Read(read));
    }

    [Fact]
    public void ADR_012_a_master_key_wrapped_for_another_vault_is_refused()
    {
        VaultStore.Create(Path, keys.Add("shared"), Recovery.PublicKey, clock);
        var other = System.IO.Path.Combine(directory, "other.db");
        VaultStore.Create(other, keys.Get("shared"), Recovery.PublicKey, clock);
        byte[] foreign;
        using (var connection = new SqliteConnection($"Data Source={other};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT wrapped FROM master_key_wraps";
            foreign = (byte[])command.ExecuteScalar()!;
        }

        Sql($"UPDATE master_key_wraps SET wrapped = x'{Convert.ToHexString(foreign)}'");

        Assert.Throws<VaultException>(() => VaultStore.Open(Path, keys, clock));
    }

    [Fact]
    public async Task CA_011_5_after_rotation_every_secret_stays_usable_and_concurrent_reads_never_fail()
    {
        const int Secrets = 300;
        using var vault = NewVault();
        for (var i = 0; i < Secrets; i++)
        {
            vault.Put(Secret($"s{i}"), Bytes($"fake value {i}"));
        }

        var failures = new ConcurrentBag<Exception>();
        var reads = 0;
        using var stop = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 4).Select(r => Task.Run(() =>
        {
            var random = new Random(r);
            while (!stop.IsCancellationRequested)
            {
                var i = random.Next(Secrets);
                try
                {
                    Assert.Equal($"fake value {i}", Text(vault.Read(Secret($"s{i}"))));
                    Interlocked.Increment(ref reads);
                }
                catch (Exception e)
                {
                    failures.Add(e);
                }
            }
        })).ToList();

        while (Volatile.Read(ref reads) < 200)
        {
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        var oldKey = (string)Scalar("SELECT id FROM master_keys WHERE state = 'active'")!;
        var newKey = vault.RotateMasterKey();
        var after = Volatile.Read(ref reads);
        while (Volatile.Read(ref reads) < after + 200)
        {
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        await stop.CancelAsync();
        await Task.WhenAll(readers);

        Assert.Empty(failures);
        Assert.Equal((long)Secrets, Scalar($"SELECT count(*) FROM secret_values WHERE master_key_id = '{newKey}'"));
        Assert.Equal("retired", Scalar($"SELECT state FROM master_keys WHERE id = '{oldKey}'"));
        Assert.Equal(0L, Scalar($"SELECT count(*) FROM master_key_wraps WHERE master_key_id = '{oldKey}'"));
        Assert.NotNull(Scalar($"SELECT recovery_copy FROM master_keys WHERE id = '{oldKey}'"));
        // After the grace period the retired key leaves memory, and a reopened vault reads everything.
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("fake value 7", Text(vault.Read(Secret("s7"))));
        using var reopened = VaultStore.Open(Path, keys, clock);
        Assert.Equal($"fake value {Secrets - 1}", Text(reopened.Read(Secret($"s{Secrets - 1}"))));
    }

    [Fact]
    public void ADR_012_a_failure_inside_the_rotation_leaves_the_old_master_key_active()
    {
        using var vault = NewVault();
        vault.Put(Secret("s1"), Bytes("fake value"));
        var oldKey = (string)Scalar("SELECT id FROM master_keys WHERE state = 'active'")!;
        vault.BeforeRotationCommit = () => throw new IOException("fake crash before the commit");

        Assert.Throws<IOException>(() => vault.RotateMasterKey());

        Assert.Equal(oldKey, Scalar("SELECT id FROM master_keys WHERE state = 'active'"));
        Assert.Equal("ok", Scalar("PRAGMA integrity_check"));
        Assert.Equal("fake value", Text(vault.Read(Secret("s1"))));
        vault.BeforeRotationCommit = null;
        Assert.NotEqual(oldKey, vault.RotateMasterKey());
        Assert.Equal("fake value", Text(vault.Read(Secret("s1"))));
    }

    [Fact]
    public void CA_018_4_a_backup_restored_on_a_clean_server_with_the_recovery_key_gives_the_same_values()
    {
        var before = System.IO.Path.Combine(directory, "backup-before.db");
        var after = System.IO.Path.Combine(directory, "backup-after.db");
        using (var vault = NewVault("origin"))
        {
            vault.Put(Secret("s1"), Bytes("fake value one"));
            Backup(before);
            vault.RotateMasterKey();
            vault.Put(Secret("s2"), Bytes("fake value two"));
            Backup(after);
        }

        foreach (var backup in new[] { before, after })
        {
            // The clean server has none of the origin's protector keys.
            using var target = new TestKeys();
            Assert.Throws<VaultException>(() => VaultStore.Open(backup, target, clock));
            Assert.Throws<VaultException>(() => RecoveryKey.Open(Recovery.EncryptedPrivateKey, "a wrong passphrase 0000"));

            using (var recovery = RecoveryKey.Open(Recovery.EncryptedPrivateKey, Passphrase))
            {
                var retired = VaultStore.Restore(backup, recovery, target.Add("target"), clock);
                Assert.Equal("origin", Assert.Single(retired).KeyName);
            }

            using var restored = VaultStore.Open(backup, target, clock);
            Assert.Equal("fake value one", Text(restored.Read(Secret("s1"))));
            if (backup == after)
            {
                Assert.Equal("fake value two", Text(restored.Read(Secret("s2"))));
            }

            restored.RotateMasterKey();
            Assert.Equal("fake value one", Text(restored.Read(Secret("s1"))));
        }

        void Backup(string to)
        {
            using var source = new SqliteConnection($"Data Source={Path};Pooling=false");
            using var target = new SqliteConnection($"Data Source={to};Pooling=false");
            source.Open();
            target.Open();
            source.BackupDatabase(target);
        }
    }

    [Fact]
    public void ADR_012_a_pending_protector_is_activated_by_the_core_and_the_old_one_retired()
    {
        using var vault = NewVault("software");
        vault.Put(Secret("s1"), Bytes("fake value"));
        Assert.Empty(vault.ActivatePendingProtectors());

        VaultStore.AddPendingProtector(Path, keys.Add("tpm-key", kind: "test-tpm"), clock);
        var retired = vault.ActivatePendingProtectors();

        Assert.Equal("software", Assert.Single(retired).KeyName);
        keys.Remove("software");
        using var reopened = VaultStore.Open(Path, keys, clock);
        Assert.Equal("fake value", Text(reopened.Read(Secret("s1"))));
        Assert.Equal("retired", Scalar("SELECT state FROM protectors WHERE key_name = 'software'"));
    }

    [Fact]
    public void ADR_012_the_vault_does_not_open_without_a_protector_key_this_process_can_use()
    {
        VaultStore.Create(Path, keys.Add("protector-a"), Recovery.PublicKey, clock);

        using var none = new TestKeys();
        Assert.Throws<VaultException>(() => VaultStore.Open(Path, none, clock));
        Assert.Throws<VaultException>(() => VaultStore.Open(System.IO.Path.Combine(directory, "missing.db"), keys, clock));
        Assert.Throws<InvalidOperationException>(() => VaultStore.Create(Path, keys.Get("protector-a"), Recovery.PublicKey, clock));
        Sql("PRAGMA user_version = 9");
        Assert.Throws<VaultException>(() => VaultStore.Open(Path, keys, clock));
    }

    [Fact]
    public void ADR_012_reading_or_deleting_a_secret_without_a_value()
    {
        using var vault = NewVault();
        vault.Put(Secret("s1"), Bytes("fake value"));

        Assert.True(vault.Delete("s1"));
        Assert.False(vault.Delete("s1"));
        Assert.Throws<VaultException>(() => vault.Read(Secret("s1")));
        vault.Dispose();
        Assert.Throws<ObjectDisposedException>(() => vault.Read(Secret("s1")));
    }

    [Fact]
    public void ADR_012_the_recovery_file_is_encrypted_and_needs_a_long_passphrase()
    {
        using var plain = RSA.Create();
        Assert.ThrowsAny<CryptographicException>(() => plain.ImportPkcs8PrivateKey(Recovery.EncryptedPrivateKey, out _));
        Assert.Throws<ArgumentException>(() => RecoveryKey.Create("too short"));
        Assert.Throws<ArgumentException>(() => RecoveryKey.Open(Recovery.EncryptedPrivateKey, "too short"));
        using var opened = RecoveryKey.Open(Recovery.EncryptedPrivateKey, Passphrase);
        Assert.Equal(Recovery.PublicKey, opened.ExportSubjectPublicKeyInfo());
    }

    /// <summary>Protector keys held in memory, standing in for a key store of the machine.</summary>
    private sealed class TestKeys : IProtectorKeys, IDisposable
    {
        private readonly Dictionary<string, (string Kind, RSA Key)> store = new(StringComparer.Ordinal);

        public ProtectorKey Add(string name, string kind = "test")
        {
            var rsa = RSA.Create(2048);
            store[name] = (kind, rsa);
            return Get(name);
        }

        public ProtectorKey Get(string name) => new(store[name].Kind, name, store[name].Key.ExportSubjectPublicKeyInfo());

        public void Remove(string name)
        {
            store[name].Key.Dispose();
            store.Remove(name);
        }

        public RSA? Open(string kind, string keyName)
        {
            if (!store.TryGetValue(keyName, out var entry) || entry.Kind != kind)
            {
                return null;
            }

            var copy = RSA.Create();
            copy.ImportRSAPrivateKey(entry.Key.ExportRSAPrivateKey(), out _);
            return copy;
        }

        public void Dispose()
        {
            foreach (var (_, key) in store.Values)
            {
                key.Dispose();
            }
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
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
