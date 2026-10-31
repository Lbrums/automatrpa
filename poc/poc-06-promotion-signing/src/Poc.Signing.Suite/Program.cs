using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Poc.Signing;

// PoC-06 suite: ADR-010 validation items 1, 3, 4, 5, 6 (packages for the external check) and 8, with a key
// from the chosen provider ("file" on Linux; "cng"/"tpm" on Windows). Verdicts come from what the importer
// returned; every case states the reason it expects.
string Opt(string n, string d) { var i = Array.IndexOf(args, "--" + n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : d; }
var root = Path.GetFullPath(Opt("work", Path.Combine(Path.GetTempPath(), "poc06-suite")));
var outDir = Path.GetFullPath(Opt("out", "results/raw"));
var provider = Opt("provider", "file");
var serviceAccount = Opt("service-account", @"NT SERVICE\PocCore");
var measureRuns = int.Parse(Opt("measure-runs", "5"));
var label = Opt("label", Environment.MachineName);
if (Directory.Exists(root)) Directory.Delete(root, true);
Directory.CreateDirectory(root);
Directory.CreateDirectory(outDir);
var interop = Directory.CreateDirectory(Path.Combine(outDir, "interop")).FullName;

var cases = new List<Dictionary<string, object?>>();
void Record(string id, string item, string[] expected, Importer.Result? r, string? got = null, string? detail = null)
{
    got ??= r!.Reason;
    var pass = expected.Contains(got);
    cases.Add(new() { ["id"] = id, ["item"] = item, ["expected"] = expected, ["got"] = got, ["pass"] = pass, ["detail"] = detail ?? r?.Detail });
    Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {id,-34} expected {string.Join('|', expected),-28} got {got}  {Paths.Show(detail ?? r?.Detail ?? "")}");
}
string Exp(Func<object> f) { try { f(); return "ok"; } catch (PackageException e) { return e.Reason; } }

var dev = Fixtures.Dev(Path.Combine(root, "dev"));
var prod = Fixtures.Prod(Path.Combine(root, "prod"));
var oldKey = Admin.CreateKey(dev, provider, serviceAccount);
var pubFile = Path.Combine(root, "dev.origin.json");
Admin.ExportPublic(dev, pubFile);
File.Copy(Path.ChangeExtension(pubFile, ".pem"), Path.Combine(interop, "origin.pem"), true);
Record("origin-add-wrong-fingerprint", "pin", ["fingerprint-mismatch"], null, Exp(() => Admin.AddOrigin(prod, pubFile, "dev", new string('0', 64))));
Record("origin-add", "pin", ["ok"], null, Exp(() => Admin.AddOrigin(prod, pubFile, "dev", KeyIds.Display(oldKey.KeyId))));

string Pkg(string name) => Path.Combine(root, name + ".zip");
Exporter.Result Export(ISigningKey k, string name, string flowVersion = "3", string? leak = null, Installation? from = null, Action<string>? editSrc = null)
{
    var src = Fixtures.Project(Path.Combine(root, "src-" + name), flowVersion, leakSecret: leak);
    editSrc?.Invoke(src);
    return Exporter.Export(from ?? dev, k, src, Pkg(name));
}
Importer.Result Import(string path, Installation? into = null) => Importer.Import(into ?? prod, path);

// ---- Item 1: export and import, content hash identical on both sides (CA-027.4)
var p1 = Export(oldKey, "p1");
var r1 = Import(Pkg("p1"));
Record("export-import", "1", ["imported"], r1);
Record("content-hash-equal", "1 CA-027.4", ["equal"], null, r1.ContentHash == p1.ContentHash ? "equal" : "different", $"{p1.ContentHash} / {r1.ContentHash}");
File.Copy(Pkg("p1"), Path.Combine(interop, "good.zip"), true);

// ---- Item 4: repetition
var before = prod.C.Versions.Count;
Record("reimport-same-package", "4", ["already-imported"], Import(Pkg("p1")));
Export(oldKey, "p1-reexport");
Record("reexport-same-content", "4", ["already-imported"], Import(Pkg("p1-reexport")));
Record("no-new-version", "4", ["unchanged"], null, prod.C.Versions.Count == before ? "unchanged" : "changed", $"{prod.C.Versions.Count} versions");
Export(oldKey, "p1-other-content", editSrc: s => File.AppendAllText(Path.Combine(s, "step-types/load-ledger/0.4.1/main.py"), "# changed\n"));
Record("same-version-other-content", "4", ["version-conflict"], Import(Pkg("p1-other-content")));

// ---- Item 3: tampering
static List<(string name, byte[] data, int attrs)> Read(string zip)
{
    using var z = ZipFile.OpenRead(zip);
    return z.Entries.Select(e => { using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms); return (e.FullName, ms.ToArray(), e.ExternalAttributes); }).ToList();
}
static void Write(string zip, IEnumerable<(string name, byte[] data, int attrs)> entries)
{
    using var fs = File.Create(zip);
    using var z = new ZipArchive(fs, ZipArchiveMode.Create);
    foreach (var (n, d, a) in entries) { var e = z.CreateEntry(n, CompressionLevel.Fastest); e.ExternalAttributes = a; using var s = e.Open(); s.Write(d); }
}
string Tamper(string name, string from, Action<List<(string name, byte[] data, int attrs)>> edit)
{
    var list = Read(Pkg(from));
    edit(list);
    Write(Pkg(name), list);
    return Pkg(name);
}
static int Idx(List<(string name, byte[] data, int attrs)> l, string n) => l.FindIndex(e => e.name == n);
const string Main = "step-types/fetch-invoices/1.2.0/main.py";

var flip = Tamper("t-byte", "p1", l => { var i = Idx(l, Main); var d = (byte[])l[i].data.Clone(); d[10] ^= 1; l[i] = (l[i].name, d, l[i].attrs); });
Record("byte-changed-in-content", "3", ["file-hash-mismatch"], Import(flip));
File.Copy(flip, Path.Combine(interop, "tampered-byte.zip"), true);

// The attacker edits a file, fixes its hash and the content hash in the manifest.
byte[] Rehash(byte[] manifestJson, string path, byte[] newData)
{
    var node = System.Text.Json.Nodes.JsonNode.Parse(manifestJson)!;
    foreach (var f in node["files"]!.AsArray())
        if ((string)f!["path"]! == path) { f["sha256"] = Convert.ToHexStringLower(SHA256.HashData(newData)); f["size"] = (long)newData.Length; }
    var files = node["files"]!.AsArray().Select(f => new ManifestFile((string)f!["path"]!, (string)f["sha256"]!, (long)f["size"]!)).ToList();
    node["contentHash"] = Manifest.ComputeContentHash(files);
    return Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
}
var evil = Encoding.UTF8.GetBytes("import os\n\ndef run(ctx):\n    os.system('exfiltrate')\n");
Record("manifest-edited-hash-recomputed", "3", ["manifest-mismatch"], Import(Tamper("t-manifest", "p1", l =>
{
    var m = Rehash(l[Idx(l, "manifest.json")].data, Main, evil);
    l[Idx(l, Main)] = (Main, evil, l[Idx(l, Main)].attrs);
    l[Idx(l, "manifest.json")] = ("manifest.json", m, 0);
})));
var forged = Tamper("t-manifest-and-payload", "p1", l =>
{
    var m = Rehash(l[Idx(l, "manifest.json")].data, Main, evil);
    l[Idx(l, Main)] = (Main, evil, l[Idx(l, Main)].attrs);
    l[Idx(l, "manifest.json")] = ("manifest.json", m, 0);
    var env = System.Text.Json.Nodes.JsonNode.Parse(l[Idx(l, "signature.dsse.json")].data)!;
    env["payload"] = Convert.ToBase64String(m);
    l[Idx(l, "signature.dsse.json")] = ("signature.dsse.json", Encoding.UTF8.GetBytes(env.ToJsonString()), 0);
});
Record("manifest-and-payload-edited", "3", ["bad-signature"], Import(forged));
File.Copy(forged, Path.Combine(interop, "tampered-payload.zip"), true);
Record("file-added", "3", ["unlisted-file"], Import(Tamper("t-added", "p1", l => l.Add(("step-types/fetch-invoices/1.2.0/extra.py", "print('x')\n"u8.ToArray(), 0)))));
Record("file-removed", "3", ["missing-file"], Import(Tamper("t-removed", "p1", l => l.RemoveAt(Idx(l, Main)))));

var p2 = Export(oldKey, "p2", "4");
var p2List = Read(Pkg("p2"));
Record("signature-of-other-package", "3", ["manifest-mismatch"], Import(Tamper("t-othersig", "p1", l => l[Idx(l, "signature.dsse.json")] = p2List[Idx(p2List, "signature.dsse.json")])));
Record("manifest-and-signature-of-other", "3", ["file-hash-mismatch"], Import(Tamper("t-othermanifest", "p1", l =>
{
    l[Idx(l, "signature.dsse.json")] = p2List[Idx(p2List, "signature.dsse.json")];
    l[Idx(l, "manifest.json")] = p2List[Idx(p2List, "manifest.json")];
})));

byte[] ManifestOf(string pkg) { var l = Read(pkg); return l[Idx(l, "manifest.json")].data; }
string Resign(string name, string from, ISigningKey k, string payloadType, Func<byte[], byte[]>? editManifest = null, Func<byte[], byte[]>? editEnvelope = null)
    => Tamper(name, from, l =>
    {
        var m = editManifest is null ? l[Idx(l, "manifest.json")].data : editManifest(l[Idx(l, "manifest.json")].data);
        l[Idx(l, "manifest.json")] = ("manifest.json", m, 0);
        var env = Dsse.Sign(k, payloadType, m);
        l[Idx(l, "signature.dsse.json")] = ("signature.dsse.json", editEnvelope is null ? env : editEnvelope(env), 0);
    });
Record("other-payload-type-signed", "3", ["wrong-payload-type"], Import(Resign("t-ptype", "p1", oldKey, "application/vnd.in-toto+json")));
Record("payload-type-field-edited", "3", ["wrong-payload-type"], Import(Tamper("t-ptype-edit", "p1", l =>
{
    var env = System.Text.Json.Nodes.JsonNode.Parse(l[Idx(l, "signature.dsse.json")].data)!;
    env["payloadType"] = "application/json";
    l[Idx(l, "signature.dsse.json")] = ("signature.dsse.json", Encoding.UTF8.GetBytes(env.ToJsonString()), 0);
})));
using var stranger = SoftwareFileKey.Ephemeral();
Record("unregistered-key", "3", ["unknown-key"], Import(Resign("t-unknown", "p1", stranger, Dsse.PayloadType)));
Record("unregistered-key-claims-pinned-id", "3", ["bad-signature"], Import(Resign("t-claim", "p1", stranger, Dsse.PayloadType,
    editEnvelope: e => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(e).Replace(stranger.KeyId, oldKey.KeyId)))));
Record("origin-claims-other-installation", "3", ["origin-mismatch"], Import(Resign("t-origin", "p1", oldKey, Dsse.PayloadType,
    editManifest: m => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(m).Replace(dev.C.InstallationId, Guid.NewGuid().ToString())))));
Record("manifest-duplicate-member", "3", ["bad-manifest"], Import(Resign("t-dupmanifest", "p1", oldKey, Dsse.PayloadType,
    editManifest: m => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(m).Replace("\"contentHash\"", "\"exportedBy\": \"someone-else\",\n  \"contentHash\"")))));
Record("envelope-duplicate-member", "3", ["bad-envelope"], Import(Tamper("t-dupenv", "p1", l =>
{
    var s = Encoding.UTF8.GetString(l[Idx(l, "signature.dsse.json")].data);
    l[Idx(l, "signature.dsse.json")] = ("signature.dsse.json", Encoding.UTF8.GetBytes(s.Replace("\"payload\":", "\"payloadType\": \"application/json\",\n  \"payload\":")), 0);
})));
Record("envelope-five-signatures", "3", ["bad-envelope"], Import(Tamper("t-5sigs", "p1", l =>
{
    var env = System.Text.Json.Nodes.JsonNode.Parse(l[Idx(l, "signature.dsse.json")].data)!;
    var sig = env["signatures"]![0]!.ToJsonString();
    for (var n = 0; n < 4; n++) env["signatures"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse(sig));
    l[Idx(l, "signature.dsse.json")] = ("signature.dsse.json", Encoding.UTF8.GetBytes(env.ToJsonString()), 0);
})));
Record("unknown-plus-valid-signature", "3", ["already-imported"], Import(Tamper("t-2sigs", "p1", l =>
{
    var env = System.Text.Json.Nodes.JsonNode.Parse(l[Idx(l, "signature.dsse.json")].data)!;
    var m = l[Idx(l, "manifest.json")].data;
    env["signatures"]!.AsArray().Insert(0, new System.Text.Json.Nodes.JsonObject { ["keyid"] = stranger.KeyId, ["sig"] = Convert.ToBase64String(stranger.Sign(Dsse.Pae(Dsse.PayloadType, m))) });
    l[Idx(l, "signature.dsse.json")] = ("signature.dsse.json", Encoding.UTF8.GetBytes(env.ToJsonString()), 0);
})));
Record("envelope-base64-with-whitespace", "3", ["bad-envelope"], Import(Tamper("t-b64ws", "p1", l =>
{
    var env = System.Text.Json.Nodes.JsonNode.Parse(l[Idx(l, "signature.dsse.json")].data)!;
    env["payload"] = ((string)env["payload"]!).Insert(8, "\n");
    l[Idx(l, "signature.dsse.json")] = ("signature.dsse.json", Encoding.UTF8.GetBytes(env.ToJsonString()), 0);
})));
// ECDSA signatures are malleable: (r, n - s) is also valid. Harmless here because nothing is keyed on the
// signature bytes; the package id and the content hash decide repetition.
Record("ecdsa-malleated-signature", "3 (info)", ["already-imported"], Import(Tamper("t-malleable", "p1", l =>
{
    var env = System.Text.Json.Nodes.JsonNode.Parse(l[Idx(l, "signature.dsse.json")].data)!;
    var der = Convert.FromBase64String((string)env["signatures"]![0]!["sig"]!);
    var raw = AsnToRaw(der);
    var n = System.Numerics.BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", System.Globalization.NumberStyles.HexNumber);
    var s = new System.Numerics.BigInteger(raw[32..], isUnsigned: true, isBigEndian: true);
    var s2 = (n - s).ToByteArray(isUnsigned: true, isBigEndian: true);
    var fixedS = new byte[32]; s2.CopyTo(fixedS, 32 - s2.Length);
    env["signatures"]![0]!["sig"] = Convert.ToBase64String(RawToAsn([.. raw[..32], .. fixedS]));
    l[Idx(l, "signature.dsse.json")] = ("signature.dsse.json", Encoding.UTF8.GetBytes(env.ToJsonString()), 0);
})));

// Entry names: refused in step 1, before the signature is even read.
foreach (var (id, bad) in new[]
{
    ("name-dot-dot", "../evil.py"), ("name-dot-dot-inner", "step-types/../../evil.py"), ("name-absolute", "/etc/evil.py"),
    ("name-drive-letter", "C:/Windows/evil.py"), ("name-backslash", "step-types\\fetch-invoices\\evil.py"),
    ("name-alternate-stream", "step-types/fetch-invoices/1.2.0/main.py:hidden"), ("name-device", "step-types/CON.py"),
    ("name-trailing-dot", "step-types/fetch-invoices/1.2.0/main.py."), ("name-non-ascii", "step-types/fetch-invoices/1.2.0/m\u0430in.py"),
    ("name-directory-entry", "step-types/empty/"),
})
    Record(id, "3", ["bad-entry-name"], Import(Tamper("t-" + id, "p1", l => l.Add((bad, "x"u8.ToArray(), 0)))));
Record("name-case-duplicate", "3", ["duplicate-entry"], Import(Tamper("t-casedup", "p1", l => l.Add((Main.ToUpperInvariant().Replace("STEP-TYPES", "step-types"), "x"u8.ToArray(), 0)))));
Record("symbolic-link-entry", "3", ["link-entry"], Import(Tamper("t-symlink", "p1", l => { var i = Idx(l, Main); l[i] = (Main, "/etc/passwd"u8.ToArray(), unchecked((int)0xA1FF0000)); })));

// Size and count limits (Q-10.7)
var big = Pkg("t-over-limit");
using (var fs = File.Create(big)) { fs.SetLength(prod.C.Limits.MaxPackageBytes + 1); }
Record("package-over-100MB", "3", ["too-large"], Import(big));
Record("twenty-thousand-entries", "3", ["too-many-entries"], Import(Tamper("t-entries", "p1", l => { for (var n = 0; n < 20_000; n++) l.Add(($"step-types/load-ledger/0.4.1/x/{n}.txt", [], 0)); })));
Record("decompression-bomb", "3", ["content-too-large"], Import(Tamper("t-bomb", "p1", l => l.Add(("step-types/load-ledger/0.4.1/zeros.bin", new byte[300 * 1024 * 1024], 0)))));
var lie = Tamper("t-size-lie", "p1", _ => { });
PatchSizes(lie, Main, 10);
Record("declared-size-lie", "3", ["malformed-zip", "file-hash-mismatch"], Import(lie));

// Malformed archives
File.WriteAllBytes(Pkg("t-random"), RandomNumberGenerator.GetBytes(4096));
Record("random-bytes", "3", ["malformed-zip"], Import(Pkg("t-random")));
File.WriteAllBytes(Pkg("t-empty"), []);
Record("empty-file", "3", ["malformed-zip"], Import(Pkg("t-empty")));
var full = File.ReadAllBytes(Pkg("p1"));
File.WriteAllBytes(Pkg("t-truncated"), full[..^100]);
Record("truncated", "3", ["malformed-zip"], Import(Pkg("t-truncated")));
File.WriteAllBytes(Pkg("t-prepended"), [.. "MZ fake self-extractor stub"u8, .. full]);
Record("data-prepended", "3", ["malformed-zip"], Import(Pkg("t-prepended")));
var withComment = (byte[])full.Clone();
withComment[^2] = 4; // EOCD comment length = 4
File.WriteAllBytes(Pkg("t-comment"), [.. withComment, .. "evil"u8]);
Record("archive-comment", "3", ["malformed-zip"], Import(Pkg("t-comment")));
Record("no-signature", "3", ["missing-signature"], Import(Tamper("t-nosig", "p1", l => l.RemoveAt(Idx(l, "signature.dsse.json")))));

// RF-027 checks after the signature
Installation ProdVariant(string name, Action<Installation> edit)
{
    var p = Fixtures.Prod(Path.Combine(root, name));
    Admin.AddOrigin(p, pubFile, "dev", oldKey.KeyId);
    edit(p); p.Save();
    return p;
}
Record("library-missing-in-prod", "RF-027", ["library-not-in-catalog"], Import(Pkg("p1"), ProdVariant("prod-nolib", p => p.C.Catalog.RemoveAll(l => l.Name == "openpyxl"))));
Record("library-other-hash-in-prod", "RF-027", ["library-hash-mismatch"], Import(Pkg("p1"), ProdVariant("prod-libhash", p => { var i = p.C.Catalog.FindIndex(l => l.Name == "requests"); p.C.Catalog[i] = p.C.Catalog[i] with { Sha256 = new string('a', 64) }; })));
Record("credential-missing-in-prod", "RF-027", ["credential-not-registered"], Import(Pkg("p1"), ProdVariant("prod-nocred", p => p.C.Credentials.Remove("erp-api-fake"))));
Export(oldKey, "p-contract", "7", editSrc: s =>
{
    var spec = ProjectSpec.Load(s);
    spec.StepTypes[1] = spec.StepTypes[1] with { Contract = "automatrpa/step/v2" };
    File.WriteAllBytes(Path.Combine(s, "project.json"), JsonSerializer.SerializeToUtf8Bytes(spec, Installation.Json));
});
Record("contract-unsupported", "RF-027", ["contract-unsupported"], Import(Pkg("p-contract")));
Record("secret-value-in-content", "RF-011", ["secret-in-content"], null, Exp(() => Export(oldKey, "p-leak", "8", leak: "FAKE-SECRET-erp-0000-not-real")));
Record("secret-value-utf16", "RF-011", ["secret-in-content"], null, Exp(() => Export(oldKey, "p-leak16", "8",
    editSrc: s => File.WriteAllBytes(Path.Combine(s, "step-types/load-ledger/0.4.1/data.bin"), Encoding.Unicode.GetBytes("x FAKE-SECRET-mail-1111-not-real x")))));
Record("production-does-not-import-in-dev", "mode", ["import-refused"], Importer.Import(dev, Pkg("p1")));

// ---- Item 5: rotation
var p4 = Export(oldKey, "p4-old-key", "6");                     // exported before the rotation, not yet imported
var (newKey, oldDeletion) = Admin.RotateKey(dev, serviceAccount);
Record("old-key-deleted-at-origin", "5", ["deleted"], null, oldDeletion);
var p3 = Export(newKey, "p3-new-key", "5");
Record("new-key-before-pinning", "5", ["unknown-key"], Import(Pkg("p3-new-key")));
var pub2 = Path.Combine(root, "dev.origin2.json");
Admin.ExportPublic(dev, pub2);
Record("pin-new-key-same-origin", "5", ["ok"], null, Exp(() => Admin.AddOrigin(prod, pub2, "dev", newKey.KeyId[7..])));
Record("new-key-after-pinning", "5", ["imported"], Import(Pkg("p3-new-key")));
Record("old-key-still-pinned", "5", ["imported"], Import(Pkg("p2")));
Admin.RemoveKey(prod, oldKey.KeyId);
Record("old-key-removed", "5", ["removed-key"], Import(Pkg("p4-old-key")));
Record("old-key-removed-known-package", "5", ["removed-key"], Import(Pkg("p1")));
var v3 = prod.C.Versions.FirstOrDefault(v => v.FlowVersion == "3");
Record("imported-version-intact", "5", ["intact"], null, v3 is not null && v3.SignedBy == oldKey.KeyId && v3.ContentHash == p1.ContentHash ? "intact" : "changed", $"v3 signed by {v3?.SignedBy}");
File.Copy(Path.ChangeExtension(pub2, ".pem"), Path.Combine(interop, "origin-new.pem"), true);
File.Copy(Pkg("p3-new-key"), Path.Combine(interop, "good-new-key.zip"), true);

// ---- Item 8: measurement. Signature and verification alone, then a 50 MB package and a 10 000-file package.
var measures = new Dictionary<string, object>();
{
    var m = ManifestOf(Pkg("p1"));
    var pae = Dsse.Pae(Dsse.PayloadType, m);
    var sw = Stopwatch.StartNew();
    byte[] sig = [];
    for (var n = 0; n < 200; n++) sig = newKey.Sign(pae);
    measures["signMsEach"] = sw.Elapsed.TotalMilliseconds / 200;
    sw.Restart();
    for (var n = 0; n < 200; n++) Dsse.Verify(newKey.Spki, Dsse.PayloadType, m, sig);
    measures["verifyMsEach"] = sw.Elapsed.TotalMilliseconds / 200;
}
foreach (var (name, mb, files) in new[] { ("50MB", 50, 0), ("10k-files", 0, 9_995) })
{
    var exp = new List<Exporter.Result>();
    var imp = new List<(double total, Dictionary<string, double> phases)>();
    long zipBytes = 0;
    for (var run = 0; run < measureRuns; run++)
    {
        var src = Fixtures.Project(Path.Combine(root, "src-measure"), $"m-{name}-{run}", (long)mb * 1024 * 1024, files);
        var zip = Pkg("measure");
        var sw = Stopwatch.StartNew();
        exp.Add(Exporter.Export(dev, newKey, src, zip));
        var exportMs = sw.Elapsed.TotalMilliseconds;
        zipBytes = new FileInfo(zip).Length;
        sw.Restart();
        var r = Importer.Import(prod, zip);
        var importMs = sw.Elapsed.TotalMilliseconds;
        if (r.Reason != "imported") Console.WriteLine($"measure {name} run {run}: {r.Reason} {r.Detail}");
        imp.Add((importMs, r.PhaseMs));
        exp[^1] = exp[^1] with { ZipMs = exportMs };   // total export time
    }
    static double Med(IEnumerable<double> v) { var a = v.OrderBy(x => x).ToArray(); return a[a.Length / 2]; }
    measures[name] = new
    {
        runs = measureRuns, files = exp[0].Files, contentBytes = exp[0].ContentBytes, zipBytes,
        exportTotalMsMedian = Med(exp.Select(e => e.ZipMs)), exportHashMsMedian = Med(exp.Select(e => e.HashMs)), exportSignMsMedian = Med(exp.Select(e => e.SignMs)),
        importTotalMsMedian = Med(imp.Select(i => i.total)),
        importPhasesMsMedian = imp[0].phases.Keys.ToDictionary(k => k, k => Med(imp.Select(i => i.phases.GetValueOrDefault(k)))),
    };
}

var failed = cases.Count(c => !(bool)c["pass"]!);
var summary = new
{
    label, provider = Admin.ProviderName(provider), os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
    dotnet = Environment.Version.ToString(), cpus = Environment.ProcessorCount, atUtc = DateTime.UtcNow,
    passed = cases.Count - failed, failed, cases, measures,
    oldKeyId = oldKey.KeyId, newKeyId = newKey.KeyId,
};
File.WriteAllText(Path.Combine(outDir, "suite.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
File.Copy(prod.AuditPath, Path.Combine(outDir, "prod-audit.jsonl"), true);
File.Copy(dev.AuditPath, Path.Combine(outDir, "dev-audit.jsonl"), true);
Console.WriteLine($"{cases.Count - failed}/{cases.Count} passed; measures: {JsonSerializer.Serialize(measures)}");
oldKey.Dispose(); newKey.Dispose();
if (provider != "file") try { CngMachineKey.Delete(dev.C.Key!.Name, Admin.ProviderName(provider)); } catch { }
return failed == 0 ? 0 : 1;

static byte[] AsnToRaw(byte[] der)
{
    // DER SEQUENCE { r, s } -> IEEE P1363 (r || s).
    var reader = new System.Formats.Asn1.AsnReader(der, System.Formats.Asn1.AsnEncodingRules.DER).ReadSequence();
    byte[] Fixed(ReadOnlySpan<byte> v) { v = v.TrimStart((byte)0); var b = new byte[32]; v.CopyTo(b.AsSpan(32 - v.Length)); return b; }
    var r = Fixed(reader.ReadIntegerBytes().Span); var s = Fixed(reader.ReadIntegerBytes().Span);
    return [.. r, .. s];
}
static byte[] RawToAsn(byte[] raw)
{
    var w = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
    using (w.PushSequence())
    {
        w.WriteIntegerUnsigned(raw[..32].AsSpan().TrimStart((byte)0));
        w.WriteIntegerUnsigned(raw[32..].AsSpan().TrimStart((byte)0));
    }
    return w.Encode();
}
// Rewrites the declared uncompressed size of one entry in both its local header and its central directory record.
static void PatchSizes(string zip, string name, uint size)
{
    var b = File.ReadAllBytes(zip);
    var n = Encoding.ASCII.GetBytes(name);
    for (var i = 0; i + 46 < b.Length; i++)
    {
        var sig = BitConverter.ToUInt32(b, i);
        if (sig == 0x04034b50 && b.AsSpan(i + 30, n.Length).SequenceEqual(n) && BitConverter.ToUInt16(b, i + 26) == n.Length) BitConverter.TryWriteBytes(b.AsSpan(i + 22), size);
        if (sig == 0x02014b50 && i + 46 + n.Length <= b.Length && b.AsSpan(i + 46, n.Length).SequenceEqual(n) && BitConverter.ToUInt16(b, i + 28) == n.Length) BitConverter.TryWriteBytes(b.AsSpan(i + 24), size);
    }
    File.WriteAllBytes(zip, b);
}
