using System.Text.Json;
using System.Text.Json.Serialization;

namespace Poc.Signing;

/// <summary>A simulated installation: a directory with its configuration, library catalog, credential names,
/// pinned origins, imported versions and an append-only audit file (RF-020). Stands in for the core's DB.</summary>
public sealed class Installation
{
    public sealed record Library(string Name, string Version, string Sha256);
    public sealed record ActiveKey(string Provider, string Name, string KeyId, string SpkiBase64, DateTime CreatedUtc);
    public sealed record OriginKey(string KeyId, string SpkiBase64, string Status, DateTime AddedUtc, DateTime? RemovedUtc);
    public sealed record Origin(string Name, string InstallationId, List<OriginKey> Keys);
    public sealed record ImportedVersion(string PackageId, string FlowId, string FlowVersion, string ContentHash, string OriginName, string SignedBy, DateTime ImportedUtc);

    public sealed class Config
    {
        public string InstallationId { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = "";
        public string Mode { get; set; } = "development";   // development | production | mixed
        public ActiveKey? Key { get; set; }
        public List<ActiveKey> RetiredKeys { get; set; } = [];
        public List<Library> Catalog { get; set; } = [];
        public List<string> Credentials { get; set; } = [];
        public List<string> Connections { get; set; } = [];
        public List<string> StepContracts { get; set; } = ["automatrpa/step/v1"];
        public ImportLimits Limits { get; set; } = new();
        public List<Origin> Origins { get; set; } = [];
        public List<ImportedVersion> Versions { get; set; } = [];
    }

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public string Dir { get; }
    public Config C { get; private set; }
    string ConfigPath => Path.Combine(Dir, "installation.json");
    public string AuditPath => Path.Combine(Dir, "audit.jsonl");
    /// <summary>Fake secret values of the simulated vault, used only by the export's secret scan.</summary>
    public string VaultPath => Path.Combine(Dir, "vault.fake.json");

    Installation(string dir, Config c) { Dir = dir; C = c; }

    public static Installation Create(string dir, string name, string mode)
    {
        Directory.CreateDirectory(dir);
        var i = new Installation(dir, new Config { Name = name, Mode = mode });
        i.Save();
        i.Audit("installation-created", new { name, mode });
        return i;
    }

    public static Installation Open(string dir) =>
        new(dir, JsonSerializer.Deserialize<Config>(File.ReadAllBytes(Path.Combine(dir, "installation.json")), Json)!);

    public void Save()
    {
        var tmp = ConfigPath + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(C, Json));
        File.Move(tmp, ConfigPath, true);
    }

    public void Reload() => C = Open(Dir).C;

    public void Audit(string action, object detail)
    {
        var line = JsonSerializer.Serialize(new { atUtc = DateTime.UtcNow, installation = C.Name, action, actor = Environment.UserName, detail }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var f = new FileStream(AuditPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        f.Write(Text.Utf8.GetBytes(line + "\n"));
    }

    public Dictionary<string, string> FakeVault() =>
        File.Exists(VaultPath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(VaultPath))! : [];

    public (Origin origin, OriginKey key)? FindKey(string keyId)
    {
        foreach (var o in C.Origins)
            foreach (var k in o.Keys)
                if (k.KeyId == keyId) return (o, k);
        return null;
    }
}

/// <summary>Provisional import limits (Q-10.7), configurable per installation.</summary>
public sealed class ImportLimits
{
    public long MaxPackageBytes { get; set; } = 100L * 1024 * 1024;
    public int MaxFiles { get; set; } = 10_000;
    /// <summary>Sum of the uncompressed sizes; bounds a decompression bomb.</summary>
    public long MaxUncompressedBytes { get; set; } = 200L * 1024 * 1024;
    public long MaxManifestBytes { get; set; } = 8L * 1024 * 1024;
    public int MaxPathLength { get; set; } = 240;
}
