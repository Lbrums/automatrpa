using System.Security.Principal;
using Poc.Admin;

// arp-admin-poc: the core side (serve / service) and the CLI side (client) of the local administration
// channel prototype (ADR-013). Disposable (DEC-50).
//   serve   --endpoint <pipe name | unix socket path> --dacl narrow|wide --audit <file> [--ready <file>]
//   service --endpoint ... --dacl ... --audit ...            (Windows service entry point)
//   client  <whoami|rotate|submit|bench> --endpoint ... [--host <server>] [--service <name>] [--no-verify]
//           [--level identification|impersonation] [--timeout-ms N]
string Arg(string name, string? def = null)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : def ?? throw new ArgumentException($"missing {name}");
}
bool Flag(string name) => args.Contains(name);

if (args.Length == 0) { Console.Error.WriteLine("usage: serve | service | client <command>"); return 64; }
switch (args[0])
{
    case "serve":
    {
        var app = Server.Build(new Server.Options(Arg("--endpoint"), Arg("--dacl", "narrow"), Arg("--audit"), Arg("--ready", "") is "" ? null : Arg("--ready")));
        await app.RunAsync();
        return 0;
    }
    case "service":
        return ServiceHost.Run(new Server.Options(Arg("--endpoint"), Arg("--dacl", "narrow"), Arg("--audit"), null));
    case "client":
    {
        var level = Arg("--level", "identification") == "impersonation" ? TokenImpersonationLevel.Impersonation : TokenImpersonationLevel.Identification;
        var o = new Client.Options(Arg("--endpoint"), Arg("--host", "") is "" ? null : Arg("--host"), Arg("--service", ServiceHost.Name),
            !Flag("--no-verify") && OperatingSystem.IsWindows(), level, int.Parse(Arg("--timeout-ms", "3000")));
        return await Client.Run(o, args[1], Console.Out);
    }
    default:
        Console.Error.WriteLine($"unknown mode {args[0]}");
        return 64;
}
