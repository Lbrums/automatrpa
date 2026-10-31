using System.Text.Json;
using Poc.Signing;

// arp-poc: the local CLI of ADR-010 (key create/rotate/export-public, origin add/list/remove) plus export and
// import. On Windows, "service" runs it as the core's service (a virtual account) so that signing happens with
// the service identity, as in the product.
if (args.Length > 0 && args[0] == "service") return ServiceHost.Run();
return Cli.Run(args, Console.Out);

public static class Cli
{
    static readonly JsonSerializerOptions J = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public const string DefaultServiceAccount = @"NT SERVICE\PocCore";

    public static int Run(string[] args, TextWriter o)
    {
        string Opt(string name, string? def = null)
        {
            var i = Array.IndexOf(args, "--" + name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def ?? throw new ArgumentException($"--{name} is required");
        }
        void Out(object v) => o.WriteLine(JsonSerializer.Serialize(v, J));
        var cmd = string.Join(' ', args.TakeWhile(a => !a.StartsWith("--")));
        try
        {
            switch (cmd)
            {
                case "init":
                {
                    var dir = Opt("inst");
                    var i = Opt("mode") == "production" ? Fixtures.Prod(dir, Opt("name")) : Fixtures.Dev(dir, Opt("name"));
                    Out(new { i.C.InstallationId, i.C.Name, i.C.Mode });
                    return 0;
                }
                case "project":
                    Out(new { dir = Fixtures.Project(Opt("out"), Opt("flow-version", "3"), long.Parse(Opt("extra-mb", "0")) * 1024 * 1024, int.Parse(Opt("extra-files", "0"))) });
                    return 0;
                case "key create":
                {
                    var i = Installation.Open(Opt("inst"));
                    using var k = Admin.CreateKey(i, Opt("provider", "cng"), Opt("service-account", DefaultServiceAccount), Opt("service-rights", "GR"), Opt("admin-rights", ""));
                    Out(new { keyId = k.KeyId, fingerprint = KeyIds.Display(k.KeyId), i.C.Key!.Name, provider = Admin.ProviderName(i.C.Key.Provider) });
                    return 0;
                }
                case "key rotate":
                {
                    var i = Installation.Open(Opt("inst"));
                    var (k, old) = Admin.RotateKey(i, Opt("service-account", DefaultServiceAccount), Opt("service-rights", "GR"), Opt("admin-rights", ""));
                    using (k) Out(new { keyId = k.KeyId, fingerprint = KeyIds.Display(k.KeyId), oldKey = old });
                    return 0;
                }
                case "key export-public":
                {
                    var i = Installation.Open(Opt("inst"));
                    var id = Admin.ExportPublic(i, Opt("out"));
                    Out(new { keyId = id, fingerprint = KeyIds.Display(id), file = Opt("out") });
                    return 0;
                }
                case "key delete-retired":
                    Out(Admin.DeleteRetired(Installation.Open(Opt("inst"))));
                    return 0;
                case "key probe":
                    Out(Probe(Installation.Open(Opt("inst"))));
                    return 0;
                case "export":
                {
                    var i = Installation.Open(Opt("inst"));
                    using var k = Admin.OpenKey(i);
                    Out(Exporter.Export(i, k, Opt("src"), Opt("out")));
                    return 0;
                }
                case "import":
                {
                    var r = Importer.Import(Installation.Open(Opt("inst")), Opt("package"));
                    Out(r);
                    return r.Accepted ? 0 : 3;
                }
                case "origin add":
                {
                    var i = Installation.Open(Opt("inst"));
                    var or = Admin.AddOrigin(i, Opt("file"), Opt("name"), Opt("fingerprint"));
                    Out(new { or.Name, or.InstallationId, keys = or.Keys.Select(k => new { k.KeyId, fingerprint = KeyIds.Display(k.KeyId), k.Status }) });
                    return 0;
                }
                case "origin remove":
                {
                    var i = Installation.Open(Opt("inst"));
                    Admin.RemoveKey(i, Opt("keyid"));
                    Out(new { removed = Opt("keyid") });
                    return 0;
                }
                case "origin list":
                    Out(Installation.Open(Opt("inst")).C.Origins);
                    return 0;
                case "versions":
                    Out(Installation.Open(Opt("inst")).C.Versions);
                    return 0;
                default:
                    o.WriteLine("usage: arp-poc init|project|key create|key rotate|key export-public|key probe|export|import|origin add|origin remove|origin list|versions [--options]");
                    return 2;
            }
        }
        catch (PackageException e) { Out(new { error = e.Reason, detail = e.Detail }); return 3; }
        catch (Exception e) { Out(new { error = e.GetType().Name, detail = e.Message }); return 4; }
    }

    /// <summary>What the current account can do with the installation's key: open it, sign, read its DACL,
    /// export the private part. Run as the service, as a standard user and as an administrator.</summary>
    static object Probe(Installation i)
    {
        var win = OperatingSystem.IsWindows();
        var who = win ? System.Security.Principal.WindowsIdentity.GetCurrent() : null;
        var res = new Dictionary<string, object?>
        {
            ["account"] = who?.Name ?? Environment.UserName,
            ["isAdmin"] = who is null ? null : new System.Security.Principal.WindowsPrincipal(who).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator),
            ["keyName"] = i.C.Key?.Name,
            ["provider"] = i.C.Key is null ? null : Admin.ProviderName(i.C.Key.Provider),
        };
        try
        {
            using var k = Admin.OpenKey(i);
            res["open"] = "ok";
            try
            {
                res["sign"] = Dsse.Verify(k.Spki, "probe", [], k.Sign(Dsse.Pae("probe", []))) ? "ok (verified)" : "signature did not verify";
            }
            catch (Exception e) { res["sign"] = $"refused: {e.GetType().Name}: {e.Message.Trim()}"; }
            if (k is CngMachineKey ck)
            {
                try { res["dacl"] = ck.DaclSddl(); } catch (Exception e) { res["dacl"] = $"refused: {e.Message.Trim()}"; }
                res["exports"] = ck.TryExports().ToDictionary(t => t.how, t => t.result);
                res["isMachineKey"] = ck.Key.IsMachineKey;
            }
        }
        catch (Exception e) { res["open"] = $"refused: {e.GetType().Name}: {e.Message.Trim()}"; }
        return res;
    }
}
