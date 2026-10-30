using System.Text.Json;
using Poc.Flow;

// flowc: the CLI entry point of the single validator (ADR-005, option I).
//   flowc validate <file>... --catalog <dir> [--environment <file>] [--json]
//   flowc schema
// Exit code: 0 valid, 1 invalid, 2 usage error.
if (args.Length == 0) return Usage();
switch (args[0])
{
    case "bench":
        return Bench.Run(args.Skip(1).ToArray());
    case "schema":
        Console.WriteLine(FlowLoader.SchemaText());
        return 0;
    case "validate":
    {
        var files = new List<string>();
        string? catalogDir = null, envFile = null;
        var json = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--catalog": catalogDir = args[++i]; break;
                case "--environment": envFile = args[++i]; break;
                case "--json": json = true; break;
                default: files.Add(args[i]); break;
            }
        }
        if (files.Count == 0 || catalogDir is null) return Usage();
        var catalog = Catalog.LoadDirectory(catalogDir);
        if (envFile is not null) catalog.Environment = EnvironmentInfo.Load(envFile);

        var all = new List<Diagnostic>();
        foreach (var f in files) all.AddRange(FlowValidation.ValidateFile(f, catalog));
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(all, FlowValidation.JsonOptions));
        else
            foreach (var d in all) Console.WriteLine(d);
        return all.Count == 0 ? 0 : 1;
    }
    default:
        return Usage();
}

static int Usage()
{
    Console.Error.WriteLine("usage: flowc validate <file>... --catalog <dir> [--environment <file>] [--json] | flowc schema");
    return 2;
}
