using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Poc.Vault;

return args.Length > 0 && args[0] == "service" && OperatingSystem.IsWindows() ? ServiceHost.Run() : Cli.Run(args, Console.Out);

/// <summary>PoC-08 CLI. Every output is one JSON object. Secret values and passphrases are read from stdin, never
/// from arguments (RF-018), and a value is never printed: `get` prints its SHA-256 only.</summary>
public static class Cli
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static int Run(string[] args, TextWriter w)
    {
        var o = new Dictionary<string, object?> { ["command"] = string.Join(' ', args.Take(1)), ["user"] = Environment.UserName };
        int code = 0;
        try
        {
            var a = Args(args.Skip(1));
            // PoC only: a Windows service has no stdin, so the remote scripts hand the fake passphrase or value
            // to commands run inside the service through a file they delete afterwards. Never in the product.
            if (a.TryGetValue("stdin-file", out var sf)) Console.SetIn(new StringReader(File.ReadAllText(sf)));
            switch (args.FirstOrDefault())
            {
                case "init": Init(a, o); break;
                case "probe": Probe(a, o); break;
                case "put": Put(a, o); break;
                case "get": Get(a, o); break;
                case "rotate": Rotate(a, o); break;
                case "protector-add": ProtectorAdd(a, o); break;
                case "protector-activate": ProtectorActivate(a, o); break;
                case "restore": Restore(a, o); break;
                case "exports": Exports(a, o); break;
                case "backup": Backup(a, o); break;
                case "hashes": Hashes(a, o); break;
                case "suite": code = Suite.Run(a, w); return code;
                default: throw new ArgumentException("commands: init probe put get rotate protector-add protector-activate restore exports suite service");
            }
            o["ok"] = true;
        }
        catch (Exception e)
        {
            o["ok"] = false;
            o["error"] = $"{e.GetType().Name}: {e.Message.Trim()}";
            if (e.InnerException is { } ie) o["inner"] = $"{ie.GetType().Name}: {ie.Message.Trim()}";
            code = 2;
        }
        w.WriteLine(JsonSerializer.Serialize(o, Json));
        w.Flush();
        return code;
    }

    static Dictionary<string, string> Args(IEnumerable<string> xs)
    {
        var d = new Dictionary<string, string>();
        string? k = null;
        foreach (var x in xs)
        {
            if (x.StartsWith("--")) { if (k != null) d[k] = "true"; k = x[2..]; }
            else if (k != null) { d[k] = x; k = null; }
        }
        if (k != null) d[k] = "true";
        return d;
    }

    static string Req(Dictionary<string, string> a, string k) => a.TryGetValue(k, out var v) ? v : throw new ArgumentException($"--{k} is required");

    /// <summary>One line from stdin (a passphrase or a value). Never an argument.</summary>
    static string StdinLine() => Console.In.ReadLine() ?? throw new ArgumentException("expected a line on stdin");

    public static string NewProtectorId() => "p-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
    public static string KeyNameFor(string protectorId) => $"AutomatRPA-Vault-{protectorId}";

    /// <summary>The core's resolver: opens the protector a row names.</summary>
    public static Func<Vault.ProtectorRow, IProtector> Resolver(string dir) => p => p.Kind switch
    {
        "cng" or "cng-tpm" => CngRsaProtector.Open(p.Kind, p.KeyName!, p.Provider!),
        "dpapi-machine" => new DpapiProtector(true),
        "dpapi-user" => new DpapiProtector(false),
        "file" => FileProtector.Open(Path.Combine(dir, $"protector-{p.Id}.key")),
        _ => throw new InvalidDataException($"unknown protector {p.Kind}"),
    };

    /// <summary>Creates a protector of the given kind. For a CNG key, the creator holds the key handle only
    /// while wrapping: the DACL then admits only the service account and SYSTEM.</summary>
    public static (IProtector prot, string id, string? name, string? provider, byte[]? spki, string? dacl) NewProtector(string kind, string dir, string? service)
    {
        var id = NewProtectorId();
        switch (kind)
        {
            case "cng":
            case "tpm":
                var c = CngRsaProtector.Create(KeyNameFor(id), kind == "tpm", service ?? throw new ArgumentException("--service is required"));
                return (c, id, c.KeyName, c.Provider, c.Spki, c.DaclSddl());
            case "dpapi-machine": return (new DpapiProtector(true), id, null, null, null, null);
            case "dpapi-user": return (new DpapiProtector(false), id, null, null, null, null);
            case "file":
                Directory.CreateDirectory(dir);
                return (FileProtector.Create(Path.Combine(dir, $"protector-{id}.key")), id, null, null, null, null);
            default: throw new ArgumentException($"unknown protector {kind}");
        }
    }

    static void Init(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        var pass = StdinLine();
        var (spki, pkcs8) = Recovery.CreateKeyPair(pass);
        var (prot, id, name, provider, pspki, dacl) = NewProtector(Req(a, "protector"), dir, a.GetValueOrDefault("service"));
        using (prot)
        {
            o["vault_id"] = Vault.Create(dir, prot, id, name, provider, pspki, spki);
        }
        var outFile = Req(a, "recovery-out");
        File.WriteAllText(outFile, Recovery.Pem(pkcs8));
        o["protector"] = new { id, kind = prot.Kind, name, provider, dacl };
        o["recovery_key_fingerprint"] = Vault.KeyId(spki)[..32];
        o["recovery_file"] = outFile;
    }

    static void Probe(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var v = Vault.Open(dir, Resolver(dir));
        o["open_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
        o["active_master_key"] = v.ActiveMasterKeyId;
        o["protectors"] = v.Protectors().Select(p => new { p.Id, p.Kind, p.State });
    }

    static void Put(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        var value = Encoding.UTF8.GetBytes(StdinLine());
        using var v = Vault.Open(dir, Resolver(dir));
        o["version"] = v.Put(Req(a, "id"), a.GetValueOrDefault("env", "development"), a.GetValueOrDefault("kind", "text"), value);
        CryptographicOperations.ZeroMemory(value);
    }

    static void Get(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        using var v = Vault.Open(dir, Resolver(dir));
        var value = v.Get(Req(a, "id"));
        o["value_sha256"] = Convert.ToHexStringLower(SHA256.HashData(value));
        CryptographicOperations.ZeroMemory(value);
    }

    static void Rotate(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        using var v = Vault.Open(dir, Resolver(dir));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (old, nw, n) = v.RotateMasterKey(Resolver(dir), a.TryGetValue("crash-after", out var c) ? int.Parse(c) : -1);
        o["rotate_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
        o["old"] = old; o["new"] = nw; o["rewrapped"] = n;
    }

    static void ProtectorAdd(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        var kind = Req(a, "protector");
        if (kind is not ("cng" or "tpm")) throw new ArgumentException("protector-add supports cng and tpm");
        var (prot, id, name, provider, spki, dacl) = NewProtector(kind, dir, Req(a, "service"));
        prot.Dispose();
        Vault.AddPendingProtector(dir, id, kind == "tpm" ? "cng-tpm" : "cng", name!, provider!, spki!);
        o["pending"] = new { id, name, provider, dacl };
    }

    static void ProtectorActivate(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        using var v = Vault.Open(dir, Resolver(dir));
        var retired = v.ActivatePending(Resolver(dir), a.ContainsKey("retire-others"));
        var deleted = new List<object>();
        foreach (var r in retired.Where(r => r.Kind is "cng" or "cng-tpm"))
        {
            try { CngRsaProtector.Delete(r.KeyName!, r.Provider!); deleted.Add(new { r.Id, deleted = true }); }
            catch (Exception e) { deleted.Add(new { r.Id, deleted = false, error = e.Message.Trim() }); }
        }
        o["retired"] = retired.Select(r => r.Id);
        o["deleted_keys"] = deleted;
    }

    static void Restore(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        var pass = StdinLine();
        using var rk = Recovery.OpenPrivate(Req(a, "recovery-key"), pass);
        var (prot, id, name, provider, spki, dacl) = NewProtector(Req(a, "protector"), dir, a.GetValueOrDefault("service"));
        using (prot) o["master_key"] = Vault.RestoreWithRecovery(dir, rk, prot, id, name, provider, spki);
        o["protector"] = new { id, kind = prot.Kind, name, provider, dacl };
    }

    static void Backup(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        using var v = Vault.Open(dir, Resolver(dir));
        var outDir = Req(a, "out");
        Directory.CreateDirectory(outDir);
        v.BackupTo(Vault.DbPath(outDir));
        o["backup"] = Vault.DbPath(outDir);
    }

    /// <summary>SHA-256 of every secret's current value (to compare a restored vault with its origin).</summary>
    static void Hashes(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        using var v = Vault.Open(dir, Resolver(dir));
        o["active_master_key"] = v.ActiveMasterKeyId;
        o["hashes"] = v.SecretIds().ToDictionary(id => id, id => { var x = v.Get(id); var h = Convert.ToHexStringLower(SHA256.HashData(x)); CryptographicOperations.ZeroMemory(x); return h; });
    }

    static void Exports(Dictionary<string, string> a, Dictionary<string, object?> o)
    {
        var dir = Req(a, "dir");
        var p = Vault.ProtectorsOf(dir).First(p => p.State == "active" && p.Kind.StartsWith("cng"));
        using var c = CngRsaProtector.Open(p.Kind, p.KeyName!, p.Provider!);
        o["dacl"] = c.DaclSddl();
        o["attempts"] = c.TryExports().Select(t => new { t.how, t.result }).ToList();
    }
}
