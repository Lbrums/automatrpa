using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Poc.Signing;

/// <summary>Fake fixtures: a development and a production installation with the same library catalog, and a
/// reference project (one flow, two step types, libraries, credential and connection names). All values are
/// obviously fake.</summary>
public static class Fixtures
{
    public static readonly Installation.Library[] Catalog =
    [
        new("requests", "2.32.3", Convert.ToHexStringLower(SHA256.HashData("fake wheel requests-2.32.3"u8))),
        new("openpyxl", "3.1.5", Convert.ToHexStringLower(SHA256.HashData("fake wheel openpyxl-3.1.5"u8))),
        new("playwright", "1.56.0", Convert.ToHexStringLower(SHA256.HashData("fake wheel playwright-1.56.0"u8))),
    ];

    public static Installation Dev(string dir, string name = "dev-fake")
    {
        var i = Installation.Create(dir, name, "development");
        i.C.Catalog.AddRange(Catalog);
        i.C.Credentials.AddRange(["erp-api-fake", "mailbox-fake"]);
        i.C.Connections.Add("erp-db-fake");
        i.Save();
        File.WriteAllText(i.VaultPath, JsonSerializer.Serialize(new Dictionary<string, string>
            { ["erp-api-fake"] = "FAKE-SECRET-erp-0000-not-real", ["mailbox-fake"] = "FAKE-SECRET-mail-1111-not-real" }));
        return i;
    }

    public static Installation Prod(string dir, string name = "prod-fake")
    {
        var i = Installation.Create(dir, name, "production");
        i.C.Catalog.AddRange(Catalog);
        i.C.Credentials.AddRange(["erp-api-fake", "mailbox-fake"]);
        i.C.Connections.Add("erp-db-fake");
        i.Save();
        return i;
    }

    /// <summary>Reference project. extraBytes adds incompressible data files to a step type (the 50 MB
    /// measurement); extraFiles adds that many small files (the entry-count limit).</summary>
    public static string Project(string dir, string flowVersion = "3", long extraBytes = 0, int extraFiles = 0, string? leakSecret = null)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        void W(string rel, string text) { var p = Path.Combine(dir, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        W("flows/invoice-intake.flow.yaml", $$$"""
            # fake flow for PoC-06
            schema: automatrpa/flow/v1
            name: invoice-intake
            version: "{{{flowVersion}}}"
            steps:
              - id: fetch
                type: fetch-invoices@1.2.0
                credentials: [erp-api-fake]
              - id: load
                type: load-ledger@0.4.1
                connection: erp-db-fake
                input: ${{ steps.fetch.output.invoices }}
            """);
        W("step-types/fetch-invoices/1.2.0/step.yaml", "id: fetch-invoices\nversion: 1.2.0\ncontract: automatrpa/step/v1\nentry: main.py\nrequires: [requests==2.32.3]\n");
        W("step-types/fetch-invoices/1.2.0/main.py", "import requests\n\ndef run(ctx):\n    token = ctx.credential('erp-api-fake')\n    return {'invoices': []}\n");
        W("step-types/load-ledger/0.4.1/step.yaml", "id: load-ledger\nversion: 0.4.1\ncontract: automatrpa/step/v1\nentry: main.py\nrequires: [openpyxl==3.1.5]\n");
        W("step-types/load-ledger/0.4.1/main.py", "import openpyxl\n\ndef run(ctx):\n    return {'rows': len(ctx.input)}\n");
        if (leakSecret is not null) W("step-types/fetch-invoices/1.2.0/config.py", $"TOKEN = '{leakSecret}'\n");
        var rng = new Random(606);
        for (var n = 0; extraBytes > 0; n++)
        {
            var chunk = (int)Math.Min(extraBytes, 1024 * 1024);
            var buf = new byte[chunk];
            rng.NextBytes(buf);
            var p = Path.Combine(dir, $"step-types/load-ledger/0.4.1/data/blob{n:D3}.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, buf);
            extraBytes -= chunk;
        }
        for (var n = 0; n < extraFiles; n++) W($"step-types/load-ledger/0.4.1/many/f{n:D5}.txt", $"row {n}\n");
        var spec = new ProjectSpec(new("invoice-intake", flowVersion, "flows/invoice-intake.flow.yaml"),
            [new("fetch-invoices", "1.2.0", "automatrpa/step/v1", "step-types/fetch-invoices/1.2.0"), new("load-ledger", "0.4.1", "automatrpa/step/v1", "step-types/load-ledger/0.4.1")],
            [new("requests", "2.32.3"), new("openpyxl", "3.1.5")], ["erp-api-fake"], ["erp-db-fake"]);
        File.WriteAllBytes(Path.Combine(dir, "project.json"), JsonSerializer.SerializeToUtf8Bytes(spec, Installation.Json));
        return dir;
    }
}
