using System.Collections.Concurrent;
using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Vault.Tests;

/// <summary>The vault store, format arp-vault/1 (ADR-012, RF-011). The PoC-08 cases made permanent (ADR-012,
/// "Validação"): round trip, the file scan (CA-011.2), replacement and its control without secure_delete, the six
/// tamperings and their undoing, rotation with readers (CA-011.5), a failure inside the rotation, restore with the
/// recovery key (CA-018.4), the recovery file's encryption parameters and protector change. The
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
        VaultPools.Clear(directory);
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

    [Fact]
    public void ADR_012_the_leftover_scan_finds_an_old_ciphertext_when_secure_delete_is_off()
    {
        // Negative control of the test above (PoC-08 V3c): the same scan does find the old ciphertext when the
        // replacement of the product (insert the new version, delete the old ones) runs without secure_delete, so
        // the positive test can detect leftovers.
        using var vault = NewVault();
        vault.Put(Secret("s1"), Bytes("fake old value"));
        var old = (byte[])Scalar("SELECT value FROM secret_values WHERE secret_id = 's1'")!;

        using (var connection = new SqliteConnection($"Data Source={Path};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA secure_delete = OFF;
                BEGIN;
                INSERT INTO secret_values (secret_id, version, environment_id, kind, master_key_id, data_key, value, created_at)
                    SELECT secret_id, version + 1, environment_id, kind, master_key_id, data_key, randomblob(length(value)), created_at
                    FROM secret_values WHERE secret_id = 's1';
                DELETE FROM secret_values WHERE secret_id = 's1' AND version = 1;
                COMMIT;
                PRAGMA wal_checkpoint(TRUNCATE);
                """;
            command.ExecuteNonQuery();
        }

        Assert.NotEqual(old, (byte[])Scalar("SELECT value FROM secret_values WHERE secret_id = 's1'")!);
        Assert.Contains(Directory.GetFiles(directory), f => ReadShared(f).AsSpan().IndexOf(old.AsSpan(28)) >= 0);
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
        var original = (byte[])Scalar("SELECT value FROM secret_values WHERE secret_id = 's1'")!;
        var originalDataKey = (byte[])Scalar("SELECT data_key FROM secret_values WHERE secret_id = 's1'")!;
        var originalVersion = (long)Scalar("SELECT version FROM secret_values WHERE secret_id = 's1'")!;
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

        // Once the tampering is undone the value reads again: a refusal leaves no poisoned state (PoC-08 V4b).
        Sql($"UPDATE secret_values SET value = x'{Convert.ToHexString(original)}', data_key = x'{Convert.ToHexString(originalDataKey)}', version = {originalVersion} WHERE secret_id = 's1'");
        Assert.Equal("fake value one", Text(vault.Read(Secret("s1"))));
        Assert.Equal("fake value two", Text(vault.Read(Secret("s2"))));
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
        for (var i = 0; i < Secrets; i++)
        {
            // Every secret, not a sample (PoC-08 V5d).
            Assert.Equal($"fake value {i}", Text(reopened.Read(Secret($"s{i}"))));
        }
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

    /// <summary>What the CLI recovers from a backup's recovery copy with the recovery key (ADR-012, decision 6).</summary>
    private static byte[] Recovered(VaultRecoveryInfo info)
    {
        using var recovery = RecoveryKey.Open(Recovery.EncryptedPrivateKey, Passphrase);
        return recovery.Decrypt(info.RecoveryCopy, RSAEncryptionPadding.OaepSHA256);
    }

    [Fact]
    public void CA_018_4_the_master_key_the_cli_recovers_restores_a_snapshot_on_a_clean_server_and_checks_the_backup_seal()
    {
        var snapshot = System.IO.Path.Combine(directory, "snapshot.db");
        var manifest = Bytes("""{"format":"fake-manifest"}""");
        byte[] seal;
        using (var vault = NewVault("origin"))
        {
            vault.Put(Secret("s1"), Bytes("fake value one"));
            vault.RotateMasterKey();
            VaultStore.Snapshot(Path, snapshot);
            Assert.Throws<IOException>(() => VaultStore.Snapshot(Path, snapshot));
            var info = VaultStore.RecoveryInfo(snapshot);
            seal = vault.SealBackup(manifest, info.MasterKeyId);
            Assert.Throws<VaultException>(() => vault.SealBackup(manifest, "another-key"));
        }

        var recovered = Recovered(VaultStore.RecoveryInfo(snapshot));
        var (vaultId, masterKeyId) = (VaultStore.RecoveryInfo(snapshot).VaultId, VaultStore.RecoveryInfo(snapshot).MasterKeyId);
        Assert.True(VaultStore.VerifyBackupSeal(recovered, vaultId, masterKeyId, manifest, seal));
        Assert.False(VaultStore.VerifyBackupSeal(recovered, vaultId, masterKeyId, Bytes("""{"format":"fake-changed"}"""), seal));
        Assert.False(VaultStore.VerifyBackupSeal(recovered, vaultId, masterKeyId, manifest, seal.AsSpan(..^1)));
        Assert.Throws<VaultException>(() => VaultStore.VerifyBackupSeal(recovered, "another-vault", masterKeyId, manifest, seal));

        // A key that is not this vault's active master key is refused, and the vault is left as it was.
        using var target = new TestKeys();
        var wrong = (byte[])recovered.Clone();
        wrong[^1] ^= 1;
        Assert.Throws<VaultException>(() => VaultStore.RestoreWithRecoveredKey(snapshot, wrong, target.Add("target"), clock));
        Assert.Throws<VaultException>(() => VaultStore.RestoreWithRecoveredKey(snapshot, recovered.AsSpan(..^1), target.Add("target-2"), clock));
        Assert.Throws<VaultException>(() => VaultStore.Open(snapshot, target, clock));

        var retired = VaultStore.RestoreWithRecoveredKey(snapshot, recovered, target.Add("target-3"), clock);
        Assert.Equal("origin", Assert.Single(retired).KeyName);
        using (var restored = VaultStore.Open(snapshot, target, clock))
        {
            Assert.Equal("fake value one", Text(restored.Read(Secret("s1"))));
        }

        // The same server restoring its own backup keeps its key, which becomes active again.
        Assert.DoesNotContain(VaultStore.RestoreWithRecoveredKey(snapshot, recovered, target.Get("target-3"), clock), p => p.KeyName == "target-3");
        using (var again = VaultStore.Open(snapshot, target, clock))
        {
            Assert.Equal("fake value one", Text(again.Read(Secret("s1"))));
        }

        CryptographicOperations.ZeroMemory(recovered);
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

    [Fact]
    public void ADR_012_the_recovery_file_uses_pbkdf2_sha256_600000_and_aes_256()
    {
        // EncryptedPrivateKeyInfo (RFC 5958) with PBES2 parameters (RFC 8018), PoC-08 V9 and Q-12.5.
        var file = new AsnReader(Recovery.EncryptedPrivateKey, AsnEncodingRules.DER);
        var info = file.ReadSequence();
        file.ThrowIfNotEmpty();
        var algorithm = info.ReadSequence();
        Assert.Equal("1.2.840.113549.1.5.13", algorithm.ReadObjectIdentifier());
        var pbes2 = algorithm.ReadSequence();
        algorithm.ThrowIfNotEmpty();

        var kdf = pbes2.ReadSequence();
        Assert.Equal("1.2.840.113549.1.5.12", kdf.ReadObjectIdentifier());
        var pbkdf2 = kdf.ReadSequence();
        kdf.ThrowIfNotEmpty();
        Assert.True(pbkdf2.ReadOctetString().Length >= 16);
        Assert.Equal(new BigInteger(RecoveryKey.Iterations), pbkdf2.ReadInteger());
        Assert.Equal(600_000, RecoveryKey.Iterations);
        if (pbkdf2.PeekTag().HasSameClassAndValue(Asn1Tag.Integer))
        {
            Assert.Equal(new BigInteger(32), pbkdf2.ReadInteger());
        }

        // The PRF has a default of hmacWithSHA1 (RFC 8018), so it must be present.
        var prf = pbkdf2.ReadSequence();
        pbkdf2.ThrowIfNotEmpty();
        Assert.Equal("1.2.840.113549.2.9", prf.ReadObjectIdentifier());
        if (prf.HasData)
        {
            prf.ReadNull();
        }

        prf.ThrowIfNotEmpty();

        var scheme = pbes2.ReadSequence();
        pbes2.ThrowIfNotEmpty();
        Assert.Equal("2.16.840.1.101.3.4.1.42", scheme.ReadObjectIdentifier());
        Assert.Equal(16, scheme.ReadOctetString().Length);
        scheme.ThrowIfNotEmpty();

        Assert.NotEmpty(info.ReadOctetString());
        info.ThrowIfNotEmpty();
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
