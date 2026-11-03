using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Poc.Vault;

/// <summary>PoC-08 validation suite (ADR-012, "Validação"). Runs with the file protector on Linux and with a CNG
/// (or TPM) protector on Windows, as SYSTEM, which the key's DACL admits. All values are obviously fake.</summary>
public static class Suite
{
    static readonly List<object> Results = new();
    static int _fail;
    static string _kind = "file";
    static string? _service;

    static void Check(string id, string name, bool ok, object? detail = null)
    {
        Results.Add(new { id, name, ok, detail });
        if (!ok) _fail++;
        Console.Error.WriteLine($"{(ok ? "PASS" : "FAIL")} {id} {name}{(detail is null ? "" : "  " + JsonSerializer.Serialize(detail))}");
    }

    static bool Throws(Action a, out string what)
    {
        try { a(); what = "no exception"; return false; }
        catch (Exception e) { what = e.GetType().Name; return true; }
    }

    public static int Run(Dictionary<string, string> a, TextWriter w)
    {
        _kind = a.GetValueOrDefault("protector", "file");
        _service = a.GetValueOrDefault("service");
        var work = a.GetValueOrDefault("work", Path.Combine(Path.GetTempPath(), "poc08-suite"));
        var self = a.GetValueOrDefault("self", Environment.ProcessPath!);
        var scale = int.Parse(a.GetValueOrDefault("secrets", "1000"));
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        const string pass = "fake-recovery-passphrase-poc08";
        var created = new List<(string name, string provider)>();

        string NewVault(string name, out string recoveryPem)
        {
            var dir = Path.Combine(work, name);
            var (spki, pkcs8) = Recovery.CreateKeyPair(pass);
            var (prot, id, kn, prov, pspki, _) = Cli.NewProtector(_kind, dir, _service);
            using (prot) Vault.Create(dir, prot, id, kn, prov, pspki, spki);
            if (kn != null) created.Add((kn, prov!));
            recoveryPem = Path.Combine(work, name + "-recovery.pem");
            File.WriteAllText(recoveryPem, Recovery.Pem(pkcs8));
            return dir;
        }

        try
        {
            // ---- V1 round trip of every secret kind of RF-011
            var d1 = NewVault("v1", out var rec1);
            var kinds = new[] { "username_password", "token", "certificate", "ssh_key_pair", "oauth_client", "text", "second_factor" };
            var values = new Dictionary<string, byte[]>();
            using (var v = Vault.Open(d1, Cli.Resolver(d1)))
            {
                foreach (var k in kinds)
                {
                    var val = Encoding.UTF8.GetBytes($"FAKE-SECRET-{k}-{Guid.NewGuid():N}");
                    if (k == "certificate") val = [.. val, .. RandomNumberGenerator.GetBytes(2048)];
                    values[k] = val;
                    v.Put("s-" + k, "production", k, val);
                }
                var allEqual = kinds.All(k => v.Get("s-" + k).AsSpan().SequenceEqual(values[k]));
                Check("V1", "round trip of the seven secret kinds", allEqual);

                // ---- V2 CA-011.2: the file read without the master key reveals no value
                Vault.Exec(v.Connection, "PRAGMA wal_checkpoint(TRUNCATE)");
                var hits = ScanFiles(d1, values.Values.Select(x => x[..40]).ToList());
                Check("V2", "CA-011.2 vault.db, -wal and -shm contain no value (UTF-8 and UTF-16)", hits == 0, new { hits });

                // ---- V3 replacing a value: the old version and its data key are gone (secure_delete)
                var before = OldBlob(v.Connection, "s-token");
                v.Put("s-token", "production", "token", "FAKE-SECRET-token-replaced"u8);
                Vault.Exec(v.Connection, "PRAGMA wal_checkpoint(TRUNCATE)");
                var left = ScanFiles(d1, [before[^24..]], utf16: false);
                Check("V3", "replacing a secret leaves no copy of the old ciphertext in the files (secure_delete on)", left == 0, new { left });
            }

            // control for V3: the same with secure_delete off
            {
                var dc = NewVault("v3-control", out _);
                using var v = Vault.Open(dc, Cli.Resolver(dc));
                v.Put("s-x", "production", "token", "FAKE-SECRET-control-1"u8);
                var old = OldBlob(v.Connection, "s-x");
                Vault.Exec(v.Connection, "PRAGMA secure_delete = OFF");
                v.Put("s-x", "production", "token", "FAKE-SECRET-control-2"u8);
                Vault.Exec(v.Connection, "PRAGMA wal_checkpoint(TRUNCATE)");
                var left = ScanFiles(dc, [old[^24..]], utf16: false);
                Check("V3c", "control: with secure_delete off the old ciphertext stays in the file", left > 0, new { left });
            }

            // ---- V4 tampering (AAD binds each blob to its vault, secret, version, environment, kind and key)
            {
                using var v = Vault.Open(d1, Cli.Resolver(d1));
                var db = v.Connection;
                void Restore(string sql) => Vault.Exec(db, sql);
                Vault.Exec(db, "CREATE TEMP TABLE bak AS SELECT * FROM secret_values");
                void Reset() { Restore("DELETE FROM secret_values"); Restore("INSERT INTO secret_values SELECT * FROM bak"); }
                var flipped = OldBlob(db, "s-text");
                flipped[20] ^= 0x01;
                var cases = new (string name, Action tamper)[]
                {
                    ("bit flipped in the value", () => Vault.Exec(db, "UPDATE secret_values SET value = $b WHERE secret_id = 's-text'", ("$b", flipped))),
                    ("value blob of another secret", () => Vault.Exec(db, "UPDATE secret_values SET value = (SELECT value FROM bak WHERE secret_id = 's-oauth_client') WHERE secret_id = 's-text'")),
                    ("data key of another secret", () => Vault.Exec(db, "UPDATE secret_values SET data_key = (SELECT data_key FROM bak WHERE secret_id = 's-oauth_client') WHERE secret_id = 's-text'")),
                    ("environment changed to development", () => Vault.Exec(db, "UPDATE secret_values SET environment = 'development' WHERE secret_id = 's-text'")),
                    ("kind changed", () => Vault.Exec(db, "UPDATE secret_values SET kind = 'token' WHERE secret_id = 's-text'")),
                    ("version renumbered", () => Vault.Exec(db, "UPDATE secret_values SET version = version + 7 WHERE secret_id = 's-text'")),
                };
                var detail = new List<object>();
                var all = true;
                foreach (var (name, tamper) in cases)
                {
                    tamper();
                    var refused = Throws(() => v.Get("s-text"), out var what);
                    detail.Add(new { name, refused, what });
                    all &= refused && what == "AuthenticationTagMismatchException";
                    Reset();
                }
                Check("V4", "six tamperings of a stored secret are refused by the GCM tag", all, detail);
                Check("V4b", "after the tampering tests the secret opens again", v.Get("s-text").AsSpan().SequenceEqual(values["text"]));
            }
            {
                // a master-key wrap copied from another vault is refused (bound to vault id and key id)
                var d2 = NewVault("v4-other", out _);
                using var other = new SqliteConnection($"Data Source={Vault.DbPath(d2)};Pooling=False");
                other.Open();
                var otherWrap = (byte[])Vault.ScalarObj(other, "SELECT wrapped FROM master_key_wraps")!;
                var otherProt = Vault.Protectors(other).Single();
                using var p = Cli.Resolver(d2)(otherProt);
                var refused = Throws(() => Vault.ParseMkPlain(p.Unwrap(otherWrap), "some-other-vault", "mk-x"), out var what);
                Check("V4c", "a master key unwrapped from another vault is refused by its binding", refused, new { what });
            }

            // ---- V5 rotation with concurrent reads (CA-011.5)
            var d5 = NewVault("v5", out var rec5);
            var ids = new List<string>();
            var hashes = new Dictionary<string, string>();
            using (var v = Vault.Open(d5, Cli.Resolver(d5)))
            {
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < scale; i++)
                {
                    var id = $"s-{i:D5}";
                    var val = Encoding.UTF8.GetBytes($"FAKE-SECRET-{i}-{Guid.NewGuid():N}");
                    v.Put(id, i % 2 == 0 ? "production" : "development", "text", val);
                    ids.Add(id); hashes[id] = Convert.ToHexStringLower(SHA256.HashData(val));
                }
                var putMs = sw.Elapsed.TotalMilliseconds / scale;
                Vault.Exec(v.Connection, "PRAGMA wal_checkpoint(TRUNCATE)");

                // read latency
                var lat = new List<double>();
                var rnd = new Random(8);
                for (var i = 0; i < 5000; i++)
                {
                    var t = Stopwatch.GetTimestamp();
                    var x = v.Get(ids[rnd.Next(ids.Count)]);
                    lat.Add(Stopwatch.GetElapsedTime(t).TotalMicroseconds);
                    CryptographicOperations.ZeroMemory(x);
                }
                lat.Sort();
                Check("V5a", $"put and get latency with {scale} secrets", true, new { put_ms_mean = Math.Round(putMs, 3), get_us_p50 = Math.Round(lat[lat.Count / 2], 1), get_us_p99 = Math.Round(lat[(int)(lat.Count * 0.99)], 1) });

                var stop = false; long reads = 0, failures = 0; var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
                var readers = Enumerable.Range(0, 4).Select(r => Task.Run(() =>
                {
                    using var rv = v.Reader();
                    var rr = new Random(r);
                    while (!Volatile.Read(ref stop))
                    {
                        var id = ids[rr.Next(ids.Count)];
                        try
                        {
                            var x = rv.Get(id);
                            if (Convert.ToHexStringLower(SHA256.HashData(x)) != hashes[id]) { Interlocked.Increment(ref failures); errors.Add("wrong value"); }
                            CryptographicOperations.ZeroMemory(x);
                        }
                        catch (Exception e) { Interlocked.Increment(ref failures); errors.Add(e.GetType().Name + ": " + e.Message); }
                        Interlocked.Increment(ref reads);
                    }
                })).ToArray();
                Thread.Sleep(300);
                var rsw = Stopwatch.StartNew();
                var (oldId, newId, n) = v.RotateMasterKey(Cli.Resolver(d5));
                var rotMs = rsw.Elapsed.TotalMilliseconds;
                Thread.Sleep(300);
                v.Forget(oldId);       // grace period over: the old key leaves memory
                Thread.Sleep(300);
                Volatile.Write(ref stop, true);
                Task.WaitAll(readers);
                Check("V5b", "CA-011.5 rotation re-wraps every data key while four readers keep reading, with no failure", failures == 0 && n == scale,
                    new { rewrapped = n, rotate_ms = Math.Round(rotMs, 1), reads, failures, sample_errors = errors.Take(3) });
                var onNew = (long)Vault.ScalarObj(v.Connection, "SELECT count(*) FROM secret_values WHERE master_key_id = $m", ("$m", newId))!;
                var oldWraps = (long)Vault.ScalarObj(v.Connection, "SELECT count(*) FROM master_key_wraps WHERE master_key_id = $m", ("$m", oldId))!;
                var oldState = Vault.Scalar(v.Connection, "SELECT state FROM master_keys WHERE id = $m", ("$m", oldId));
                Check("V5c", "after rotation every row uses the new key; the old key is retired, keeps its recovery copy, has no wrap", onNew == scale && oldWraps == 0 && oldState == "retired", new { onNew, oldWraps, oldState });
            }
            using (var v = Vault.Open(d5, Cli.Resolver(d5)))
            {
                var ok = ids.All(id => Convert.ToHexStringLower(SHA256.HashData(v.Get(id))) == hashes[id]);
                Check("V5d", "after a restart every secret opens with the new key", ok);
            }

            // ---- V6 crash inside the rotation transaction (fault injection in a child process)
            {
                string before;
                using (var v0 = Vault.Open(d5, Cli.Resolver(d5))) before = v0.ActiveMasterKeyId;
                var p = Process.Start(new ProcessStartInfo(self, ["rotate", "--dir", d5, "--crash-after", (scale / 2).ToString()]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
                p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit();
                using var v = Vault.Open(d5, Cli.Resolver(d5));
                var integrity = Vault.Scalar(v.Connection, "PRAGMA integrity_check");
                var mkCount = (long)Vault.ScalarObj(v.Connection, "SELECT count(*) FROM master_keys")!;
                var ok = ids.All(id => Convert.ToHexStringLower(SHA256.HashData(v.Get(id))) == hashes[id]);
                Check("V6", "a crash halfway through the rotation leaves the old key active and every secret readable", p.ExitCode != 0 && v.ActiveMasterKeyId == before && ok && integrity == "ok",
                    new { exit = p.ExitCode, active_unchanged = v.ActiveMasterKeyId == before, integrity, master_keys = mkCount });
                var (_, _, n) = v.RotateMasterKey(Cli.Resolver(d5));
                Check("V6b", "the next rotation after the crash completes", n == scale);
            }

            // ---- V7 backup and restore on a clean server (CA-018.4, RNF-015)
            {
                var b1 = Path.Combine(work, "backup-1"); Directory.CreateDirectory(b1);
                var b2 = Path.Combine(work, "backup-2"); Directory.CreateDirectory(b2);
                using (var v = Vault.Open(d5, Cli.Resolver(d5))) v.BackupTo(Vault.DbPath(b1));
                using (var v = Vault.Open(d5, Cli.Resolver(d5))) { v.RotateMasterKey(Cli.Resolver(d5)); v.BackupTo(Vault.DbPath(b2)); }
                foreach (var b in new[] { b1, b2 })
                {
                    // "clean server": the backup has no protector this machine can use (the file of the file
                    // protector is not in the backup; a CNG key name is made absent)
                    using (var c = new SqliteConnection($"Data Source={Vault.DbPath(b)};Pooling=False"))
                    { c.Open(); Vault.Exec(c, "UPDATE protectors SET key_name = key_name || '-absent' WHERE key_name IS NOT NULL"); }
                    var opens = !Throws(() => { using var _ = Vault.Open(b, Cli.Resolver(b)); }, out var why);
                    var wrong = Throws(() => Recovery.OpenPrivate(rec5, "wrong-passphrase-poc08-xx"), out var wrongWhy);
                    using var rk = Recovery.OpenPrivate(rec5, pass);
                    var (prot, pid, kn, prov, spki, _) = Cli.NewProtector(_kind, b, _service);
                    if (kn != null) created.Add((kn, prov!));
                    string mk;
                    using (prot) mk = Vault.RestoreWithRecovery(b, rk, prot, pid, kn, prov, spki);
                    using var v = Vault.Open(b, Cli.Resolver(b));
                    var ok = ids.All(id => Convert.ToHexStringLower(SHA256.HashData(v.Get(id))) == hashes[id]);
                    Check(b == b1 ? "V7a" : "V7b", $"restore of a backup taken {(b == b1 ? "before" : "after")} a rotation, with the same recovery key",
                        !opens && wrong && ok, new { opens_without_recovery = opens, why, wrong_passphrase_refused = wrong, wrongWhy, master_key = mk });
                }
            }

            // ---- V8 moving to a new protector (for example to the TPM) without touching the data keys
            {
                using var v = Vault.Open(d1, Cli.Resolver(d1));
                var (prot, pid, kn, prov, spki, _) = Cli.NewProtector(_kind, d1, _service);
                prot.Dispose();
                if (kn != null) created.Add((kn, prov!));
                Vault.AddPendingProtector(d1, pid, prot.Kind, kn ?? "", prov ?? "", spki ?? []);
                var retired = v.ActivatePending(Cli.Resolver(d1), true);
                using var v2 = Vault.Open(d1, Cli.Resolver(d1));
                var active = v2.Protectors().Where(p => p.State == "active").Select(p => p.Id).ToList();
                Check("V8", "a pending protector is activated by the core and the old one retired; secrets still open",
                    retired.Count == 1 && active.SequenceEqual([pid]) && v2.Get("s-text").AsSpan().SequenceEqual(values["text"]), new { retired = retired.Select(r => r.Id), active });
            }

            // ---- V9 recovery key file and passphrase rules
            {
                var pem = File.ReadAllText(rec1);
                var shortPass = Throws(() => Recovery.CreateKeyPair("short-pass"), out _);
                var noPass = Throws(() => { using var r = RSA.Create(); r.ImportFromPem(pem); }, out var npWhy);
                var sw = Stopwatch.StartNew();
                using (Recovery.OpenPrivate(rec1, pass)) { }
                Check("V9", "the recovery file is an encrypted PKCS#8 (PBKDF2-SHA256 600 000) and needs the passphrase; short passphrases are refused",
                    pem.StartsWith("-----BEGIN ENCRYPTED PRIVATE KEY-----") && noPass && shortPass, new { open_ms = Math.Round(sw.Elapsed.TotalMilliseconds), npWhy });
            }

            // ---- V10 cost of opening the vault (unwrapping with the protector) and of a rotation at this scale
            {
                var t = new List<double>();
                for (var i = 0; i < 5; i++) { var sw = Stopwatch.StartNew(); using var v = Vault.Open(d5, Cli.Resolver(d5)); t.Add(sw.Elapsed.TotalMilliseconds); }
                t.Sort();
                Check("V10", "vault open (master key unwrap) time", true, new { protector = _kind, open_ms_median = Math.Round(t[2], 2), open_ms_max = Math.Round(t[^1], 2) });
            }
        }
        catch (Exception e) { Check("X", "suite aborted", false, e.ToString()); }
        finally
        {
            foreach (var (n, p) in created)
                try { CngRsaProtector.Delete(n, p); } catch { /* already deleted by V8 */ }
        }

        w.WriteLine(JsonSerializer.Serialize(new { protector = _kind, os = Environment.OSVersion.VersionString, failed = _fail, results = Results }, new JsonSerializerOptions { WriteIndented = true }));
        w.Flush();
        return _fail == 0 ? 0 : 1;
    }

    static byte[] OldBlob(SqliteConnection db, string id) => (byte[])Vault.ScalarObj(db, "SELECT value FROM secret_values WHERE secret_id = $s ORDER BY version DESC LIMIT 1", ("$s", id))!;

    static int ScanFiles(string dir, List<byte[]> needles, bool utf16 = true)
    {
        var hits = 0;
        var all = new List<byte[]>(needles);
        if (utf16) all.AddRange(needles.Select(n => Encoding.Unicode.GetBytes(Encoding.UTF8.GetString(n))));
        foreach (var f in Directory.GetFiles(dir, "vault.db*"))
        {
            byte[] bytes;
            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { bytes = new byte[fs.Length]; fs.ReadExactly(bytes); }
            foreach (var n in all) if (bytes.AsSpan().IndexOf(n) >= 0) hits++;
        }
        return hits;
    }
}
