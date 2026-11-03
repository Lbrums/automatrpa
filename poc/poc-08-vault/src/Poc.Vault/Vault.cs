using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Poc.Vault;

/// <summary>ADR-012 vault prototype. Key hierarchy:
///   protector (CNG RSA machine key, DACL: service + SYSTEM)  --wraps-->  master key (AES-256, one active)
///   master key  --wraps (AES-256-GCM, AAD bound to the row)-->  data key (AES-256, one per secret version)
///   data key    --encrypts (AES-256-GCM, AAD bound to the row)-->  secret value
/// A recovery copy of each master key is wrapped with the recovery public key (RSA-OAEP-SHA256); its private
/// key is kept offline by the administrator, encrypted with a passphrase. Rotating the master key re-wraps the
/// data keys in one transaction; values are never re-encrypted and readers never stop.</summary>
public sealed class Vault : IDisposable
{
    public const string Format = "arp-vault/1";
    readonly SqliteConnection _db;
    readonly string _path;
    public string VaultId { get; }
    readonly ConcurrentDictionary<string, byte[]> _ring;   // mk_id -> master key, pinned; shared by readers
    readonly Vault? _owner;
    public string ActiveMasterKeyId { get => _owner?.ActiveMasterKeyId ?? _active; private set => _active = value; }
    string _active = "";

    Vault(string path, SqliteConnection db, string vaultId, Vault? owner = null)
    { _path = path; _db = db; VaultId = vaultId; _owner = owner; _ring = owner?._ring ?? new(); }

    /// <summary>Another connection for a concurrent reader, sharing this vault's key ring (as the core's
    /// request threads would share one in-memory ring).</summary>
    public Vault Reader() => new(_path, Connect(_path), VaultId, this);

    public static string DbPath(string dir) => Path.Combine(dir, "vault.db");

    static SqliteConnection Connect(string path)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        Exec(c, "PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON; PRAGMA secure_delete = ON; PRAGMA busy_timeout = 5000;");
        return c;
    }

    const string Schema = """
        CREATE TABLE vault_meta (k TEXT PRIMARY KEY, v TEXT NOT NULL) STRICT;
        CREATE TABLE protectors (
          id TEXT PRIMARY KEY, kind TEXT NOT NULL, key_name TEXT, provider TEXT, public_spki BLOB,
          state TEXT NOT NULL CHECK (state IN ('pending', 'active', 'retired')), created_at INTEGER NOT NULL) STRICT;
        CREATE TABLE recovery_keys (id TEXT PRIMARY KEY, public_spki BLOB NOT NULL, created_at INTEGER NOT NULL) STRICT;
        CREATE TABLE master_keys (
          id TEXT PRIMARY KEY, state TEXT NOT NULL CHECK (state IN ('active', 'retired')),
          recovery_key_id TEXT NOT NULL REFERENCES recovery_keys (id), recovery_blob BLOB NOT NULL,
          created_at INTEGER NOT NULL, retired_at INTEGER) STRICT;
        CREATE UNIQUE INDEX one_active_master_key ON master_keys (state) WHERE state = 'active';
        CREATE TABLE master_key_wraps (
          master_key_id TEXT NOT NULL REFERENCES master_keys (id) ON DELETE CASCADE,
          protector_id TEXT NOT NULL REFERENCES protectors (id), wrapped BLOB NOT NULL,
          PRIMARY KEY (master_key_id, protector_id)) STRICT;
        CREATE TABLE secret_values (
          secret_id TEXT NOT NULL, version INTEGER NOT NULL, environment TEXT NOT NULL, kind TEXT NOT NULL,
          master_key_id TEXT NOT NULL REFERENCES master_keys (id), data_key BLOB NOT NULL, value BLOB NOT NULL,
          created_at INTEGER NOT NULL, PRIMARY KEY (secret_id, version)) STRICT;
        """;

    // ---------------------------------------------------------------- creation (administrator's CLI, setup)

    /// <summary>Setup (RF-018, run by the local administrator): creates the vault file, records the protector's
    /// public material and the recovery public key, generates the first master key and wraps it for both. The
    /// master key exists in this process only between generation and the return; the CLI zeroes it.</summary>
    public static string Create(string dir, IProtector protector, string protectorId, string? keyName, string? provider, byte[]? spki, byte[] recoverySpki)
    {
        Directory.CreateDirectory(dir);
        var path = DbPath(dir);
        if (File.Exists(path)) throw new InvalidOperationException("vault already exists");
        using var db = Connect(path);
        Exec(db, Schema);
        var vaultId = Guid.CreateVersion7().ToString();
        var now = Now();
        using var tx = db.BeginTransaction();
        Exec(db, "INSERT INTO vault_meta VALUES ('format', $f), ('vault_id', $v)", ("$f", Format), ("$v", vaultId));
        Exec(db, "INSERT INTO protectors VALUES ($id, $k, $n, $p, $s, 'active', $t)", ("$id", protectorId), ("$k", protector.Kind), ("$n", keyName), ("$p", provider), ("$s", spki), ("$t", now));
        var rk = "rk-" + KeyId(recoverySpki)[..16];
        Exec(db, "INSERT INTO recovery_keys VALUES ($id, $s, $t)", ("$id", rk), ("$s", recoverySpki), ("$t", now));
        var mk = NewMasterKey(out var mkId);
        try
        {
            Exec(db, "INSERT INTO master_keys VALUES ($id, 'active', $rk, $rb, $t, NULL)", ("$id", mkId), ("$rk", rk), ("$rb", Recovery.WrapForRecovery(recoverySpki, vaultId, mkId, mk)), ("$t", now));
            Exec(db, "INSERT INTO master_key_wraps VALUES ($m, $p, $w)", ("$m", mkId), ("$p", protectorId), ("$w", protector.Wrap(MkPlain(vaultId, mkId, mk))));
            tx.Commit();
        }
        finally { CryptographicOperations.ZeroMemory(mk); }
        return vaultId;
    }

    // ---------------------------------------------------------------- opening (the core, at start)

    /// <summary>The core's start: unwraps every live master key with the protector it can use.</summary>
    public static Vault Open(string dir, Func<ProtectorRow, IProtector> resolve)
    {
        var path = DbPath(dir);
        if (!File.Exists(path)) throw new FileNotFoundException("no vault", path);
        var db = Connect(path);
        var fmt = Scalar(db, "SELECT v FROM vault_meta WHERE k = 'format'");
        if (fmt != Format) throw new InvalidDataException($"unknown vault format {fmt}");
        var v = new Vault(path, db, Scalar(db, "SELECT v FROM vault_meta WHERE k = 'vault_id'")!);
        v.LoadKeys(resolve);
        return v;
    }

    public record ProtectorRow(string Id, string Kind, string? KeyName, string? Provider, byte[]? Spki, string State);

    public static List<ProtectorRow> Protectors(SqliteConnection db)
    {
        var list = new List<ProtectorRow>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id, kind, key_name, provider, public_spki, state FROM protectors ORDER BY created_at";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : (byte[])r[4], r.GetString(5)));
        return list;
    }

    public List<ProtectorRow> Protectors() => Protectors(_db);
    public static List<ProtectorRow> ProtectorsOf(string dir) { using var db = Connect(DbPath(dir)); return Protectors(db); }

    void LoadKeys(Func<ProtectorRow, IProtector> resolve)
    {
        var active = Protectors().Where(p => p.State == "active").ToList();
        Exception? last = null;
        foreach (var p in active)
        {
            try
            {
                using var prot = resolve(p);
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "SELECT m.id, m.state, w.wrapped FROM master_keys m JOIN master_key_wraps w ON w.master_key_id = m.id WHERE w.protector_id = $p";
                cmd.Parameters.AddWithValue("$p", p.Id);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var id = r.GetString(0);
                    var mk = ParseMkPlain(prot.Unwrap((byte[])r[2]), VaultId, id);
                    _ring[id] = mk;
                    if (r.GetString(1) == "active") ActiveMasterKeyId = id;
                }
                return;
            }
            catch (Exception e) { last = e; }
        }
        throw new CryptographicException("no active protector could unwrap the master key", last);
    }

    // ---------------------------------------------------------------- secrets (the core)

    /// <summary>Writes a new version and deletes the older ones in the same transaction (the old data key goes
    /// with them: crypto-shredding; secure_delete zeroes the freed pages).</summary>
    public int Put(string secretId, string environment, string kind, ReadOnlySpan<byte> value)
    {
        using var tx = _db.BeginTransaction();
        var version = (int)(long)ScalarObj(_db, "SELECT coalesce(max(version), 0) + 1 FROM secret_values WHERE secret_id = $s", ("$s", secretId))!;
        var mkId = ActiveMasterKeyId;
        var dk = RandomNumberGenerator.GetBytes(32);
        try
        {
            var val = Gcm.Seal(dk, value, ValueAad(secretId, version, environment, kind));
            var wrapped = Gcm.Seal(_ring[mkId], dk, DataKeyAad(secretId, version, mkId));
            Exec(_db, "INSERT INTO secret_values VALUES ($s, $v, $e, $k, $m, $d, $x, $t)", ("$s", secretId), ("$v", version), ("$e", environment), ("$k", kind), ("$m", mkId), ("$d", wrapped), ("$x", val), ("$t", Now()));
            Exec(_db, "DELETE FROM secret_values WHERE secret_id = $s AND version < $v", ("$s", secretId), ("$v", version));
            tx.Commit();
        }
        finally { CryptographicOperations.ZeroMemory(dk); }
        return version;
    }

    /// <summary>Delivery to an authorized attempt (RF-011): the caller wipes the result after use.</summary>
    public byte[] Get(string secretId)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT version, environment, kind, master_key_id, data_key, value FROM secret_values WHERE secret_id = $s ORDER BY version DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$s", secretId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new KeyNotFoundException(secretId);
        var version = r.GetInt32(0);
        var mkId = r.GetString(3);
        if (!_ring.TryGetValue(mkId, out var mk)) throw new CryptographicException($"master key {mkId} not loaded");
        var dk = Gcm.Open(mk, (byte[])r[4], DataKeyAad(secretId, version, mkId));
        try { return Gcm.Open(dk, (byte[])r[5], ValueAad(secretId, version, r.GetString(1), r.GetString(2))); }
        finally { CryptographicOperations.ZeroMemory(dk); }
    }

    public IEnumerable<string> SecretIds()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT secret_id FROM secret_values ORDER BY secret_id";
        using var r = cmd.ExecuteReader();
        var l = new List<string>();
        while (r.Read()) l.Add(r.GetString(0));
        return l;
    }

    // ---------------------------------------------------------------- master key rotation (CA-011.5)

    /// <summary>New master key, wrapped for every active protector and for the recovery key; every data key
    /// re-wrapped; the old key retired and its wraps deleted. One transaction: a crash leaves the old state.
    /// The old key stays in memory (the ring) so that a read that started before the commit still opens.
    /// <paramref name="crashAfterRows"/> is a fault-injection hook (FailFast inside the open transaction).</summary>
    public (string oldId, string newId, int rewrapped) RotateMasterKey(Func<ProtectorRow, IProtector> resolve, int crashAfterRows = -1, Action<int>? afterRow = null)
    {
        var oldId = ActiveMasterKeyId;
        var mk = NewMasterKey(out var newId);
        _ring[newId] = mk;
        var n = 0;
        using (var tx = _db.BeginTransaction())
        {
            var rk = Scalar(_db, "SELECT recovery_key_id FROM master_keys WHERE id = $m", ("$m", oldId))!;
            var rkSpki = (byte[])ScalarObj(_db, "SELECT public_spki FROM recovery_keys WHERE id = $r", ("$r", rk))!;
            Exec(_db, "UPDATE master_keys SET state = 'retired', retired_at = $t WHERE id = $m", ("$t", Now()), ("$m", oldId));
            Exec(_db, "INSERT INTO master_keys VALUES ($id, 'active', $rk, $rb, $t, NULL)", ("$id", newId), ("$rk", rk), ("$rb", Recovery.WrapForRecovery(rkSpki, VaultId, newId, mk)), ("$t", Now()));
            foreach (var p in Protectors().Where(p => p.State == "active"))
            {
                using var prot = resolve(p);
                Exec(_db, "INSERT INTO master_key_wraps VALUES ($m, $p, $w)", ("$m", newId), ("$p", p.Id), ("$w", prot.Wrap(MkPlain(VaultId, newId, mk))));
            }
            var rows = new List<(string s, int v, string m, byte[] d)>();
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "SELECT secret_id, version, master_key_id, data_key FROM secret_values";
                using var r = cmd.ExecuteReader();
                while (r.Read()) rows.Add((r.GetString(0), r.GetInt32(1), r.GetString(2), (byte[])r[3]));
            }
            foreach (var (s, v, m, d) in rows)
            {
                var dk = Gcm.Open(_ring[m], d, DataKeyAad(s, v, m));
                var nw = Gcm.Seal(mk, dk, DataKeyAad(s, v, newId));
                CryptographicOperations.ZeroMemory(dk);
                Exec(_db, "UPDATE secret_values SET master_key_id = $m, data_key = $d WHERE secret_id = $s AND version = $v", ("$m", newId), ("$d", nw), ("$s", s), ("$v", v));
                n++;
                afterRow?.Invoke(n);
                if (n == crashAfterRows) Environment.FailFast("PoC-08 fault injection: crash inside the rotation transaction");
            }
            // The retired key keeps its row (audit, recovery of older backups), not its wraps.
            Exec(_db, "DELETE FROM master_key_wraps WHERE master_key_id = $m", ("$m", oldId));
            tx.Commit();
        }
        ActiveMasterKeyId = newId;
        return (oldId, newId, n);
    }

    /// <summary>Drops a retired master key from memory once no read can still need it.</summary>
    public void Forget(string mkId)
    {
        if (mkId == ActiveMasterKeyId) return;
        if (_ring.TryRemove(mkId, out var k)) CryptographicOperations.ZeroMemory(k);
    }

    // ---------------------------------------------------------------- protectors (moving to the TPM, restore)

    /// <summary>Administrator: records a new protector as pending (only its public key; the CLI never sees a
    /// master key). The core activates it by wrapping the live master keys (ActivatePending).</summary>
    public static void AddPendingProtector(string dir, string id, string kind, string keyName, string provider, byte[] spki)
    {
        using var db = Connect(DbPath(dir));
        Exec(db, "INSERT INTO protectors VALUES ($id, $k, $n, $p, $s, 'pending', $t)", ("$id", id), ("$k", kind), ("$n", keyName), ("$p", provider), ("$s", spki), ("$t", Now()));
    }

    /// <summary>The core: wraps every live master key for each pending protector, then makes it active and
    /// retires the others (whose keys the core deletes afterwards).</summary>
    public List<ProtectorRow> ActivatePending(Func<ProtectorRow, IProtector> resolve, bool retireOthers)
    {
        var pending = Protectors().Where(p => p.State == "pending").ToList();
        var retired = new List<ProtectorRow>();
        using var tx = _db.BeginTransaction();
        foreach (var p in pending)
        {
            using var prot = resolve(p);
            foreach (var (id, mk) in _ring)
                if (Scalar(_db, "SELECT state FROM master_keys WHERE id = $m", ("$m", id)) == "active")
                    Exec(_db, "INSERT INTO master_key_wraps VALUES ($m, $p, $w)", ("$m", id), ("$p", p.Id), ("$w", prot.Wrap(MkPlain(VaultId, id, mk))));
            Exec(_db, "UPDATE protectors SET state = 'active' WHERE id = $p", ("$p", p.Id));
        }
        if (retireOthers && pending.Count > 0)
        {
            foreach (var o in Protectors().Where(o => o.State == "active" && pending.All(p => p.Id != o.Id)))
            {
                Exec(_db, "DELETE FROM master_key_wraps WHERE protector_id = $p", ("$p", o.Id));
                Exec(_db, "UPDATE protectors SET state = 'retired' WHERE id = $p", ("$p", o.Id));
                retired.Add(o);
            }
        }
        tx.Commit();
        return retired;
    }

    /// <summary>Restore on a clean server (CA-018.4): with the recovery private key, the administrator's CLI
    /// recovers the active master key from its recovery copy, wraps it for the new server's protector and
    /// retires the old server's protectors, whose keys do not exist here.</summary>
    public static string RestoreWithRecovery(string dir, RSA recoveryPrivate, IProtector newProtector, string newId, string? keyName, string? provider, byte[]? spki)
    {
        using var db = Connect(DbPath(dir));
        var vaultId = Scalar(db, "SELECT v FROM vault_meta WHERE k = 'vault_id'")!;
        using var tx = db.BeginTransaction();
        var mkId = Scalar(db, "SELECT id FROM master_keys WHERE state = 'active'")!;
        var blob = (byte[])ScalarObj(db, "SELECT recovery_blob FROM master_keys WHERE id = $m", ("$m", mkId))!;
        var mk = Recovery.UnwrapFromRecovery(recoveryPrivate, blob, vaultId, mkId);
        try
        {
            foreach (var o in Protectors(db).Where(p => p.State != "retired"))
            {
                Exec(db, "DELETE FROM master_key_wraps WHERE protector_id = $p", ("$p", o.Id));
                Exec(db, "UPDATE protectors SET state = 'retired' WHERE id = $p", ("$p", o.Id));
            }
            Exec(db, "INSERT INTO protectors VALUES ($id, $k, $n, $p, $s, 'active', $t)", ("$id", newId), ("$k", newProtector.Kind), ("$n", keyName), ("$p", provider), ("$s", spki), ("$t", Now()));
            Exec(db, "INSERT INTO master_key_wraps VALUES ($m, $p, $w)", ("$m", mkId), ("$p", newId), ("$w", newProtector.Wrap(MkPlain(vaultId, mkId, mk))));
            tx.Commit();
        }
        finally { CryptographicOperations.ZeroMemory(mk); }
        return mkId;
    }

    /// <summary>Consistent copy for the backup (RF-018, RNF-015): SQLite online backup into a new file.</summary>
    public void BackupTo(string file)
    {
        using var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        dst.Open();
        _db.BackupDatabase(dst);
    }

    public SqliteConnection Connection => _db;

    public void Dispose()
    {
        if (_owner is null)
        {
            foreach (var k in _ring.Values) CryptographicOperations.ZeroMemory(k);
            _ring.Clear();
        }
        _db.Dispose();
    }

    // ---------------------------------------------------------------- formats

    static byte[] NewMasterKey(out string id)
    {
        id = "mk-" + Guid.CreateVersion7().ToString("N");
        var k = GC.AllocateUninitializedArray<byte>(32, pinned: true);
        RandomNumberGenerator.Fill(k);
        return k;
    }

    /// <summary>What a protector wraps: the key bound to its vault and id (RSA-OAEP in .NET takes no label).</summary>
    public static byte[] MkPlain(string vaultId, string mkId, byte[] mk)
    {
        var head = Encoding.ASCII.GetBytes($"{Format}|mk|{vaultId}|{mkId}|");
        var b = new byte[head.Length + 32];
        head.CopyTo(b, 0); mk.CopyTo(b, head.Length);
        return b;
    }

    public static byte[] ParseMkPlain(byte[] plain, string vaultId, string mkId)
    {
        var head = Encoding.ASCII.GetBytes($"{Format}|mk|{vaultId}|{mkId}|");
        try
        {
            if (plain.Length != head.Length + 32 || !plain.AsSpan(0, head.Length).SequenceEqual(head))
                throw new CryptographicException("wrapped master key does not belong to this vault and id");
            var k = GC.AllocateUninitializedArray<byte>(32, pinned: true);
            plain.AsSpan(head.Length).CopyTo(k);
            return k;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    byte[] ValueAad(string s, int v, string env, string kind) => Encoding.UTF8.GetBytes($"{Format}\0value\0{VaultId}\0{s}\0{v}\0{env}\0{kind}");
    byte[] DataKeyAad(string s, int v, string mk) => Encoding.UTF8.GetBytes($"{Format}\0data-key\0{VaultId}\0{s}\0{v}\0{mk}");

    public static string KeyId(byte[] spki) => Convert.ToHexStringLower(SHA256.HashData(spki));
    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static void Exec(SqliteConnection db, string sql, params (string, object?)[] ps)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
    public static object? ScalarObj(SqliteConnection db, string sql, params (string, object?)[] ps)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        return cmd.ExecuteScalar();
    }
    public static string? Scalar(SqliteConnection db, string sql, params (string, object?)[] ps) => ScalarObj(db, sql, ps) as string;
}
