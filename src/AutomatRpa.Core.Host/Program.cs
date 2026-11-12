using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AutomatRpa.Core.Host;

/// <summary>Entry point of the core.</summary>
public static class Program
{
    /// <summary>Success.</summary>
    public const int Ok = 0;

    /// <summary>The core could not start or stopped on an error.</summary>
    public const int Failed = 1;

    /// <summary>The command line is wrong (sysexits EX_USAGE).</summary>
    public const int Usage = 64;

    private const string Help = """
        usage:
          automatrpa-core --version
          automatrpa-core run [--data <folder>] [--maintenance] [--agent-endpoint <address:port>]
                              [--admin-pipe <name>] [--admin-socket <path>]
            (serves the local administration channel in every state; once the installation is set up with
             'automatrpa setup', and outside --maintenance, serves the agents and runs the queue;
             stops on Ctrl+C or SIGTERM)
        """;

    /// <summary>Runs the program and returns the process exit code.</summary>
    public static int Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Cancel();
        }

        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        return Run(args, Console.Out, Console.Error, stop.Token);
    }

    /// <summary>Runs a command with the given streams; <paramref name="stop"/> ends <c>run</c>.</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        switch (args)
        {
            case ["--version"]:
                output.WriteLine(ProductVersion());
                return Ok;
            case ["run", .. var rest]:
                return RunCore(rest, error, stop);
            default:
                error.WriteLine(Help);
                return Usage;
        }
    }

    /// <summary>The informational version of this assembly.</summary>
    public static string ProductVersion() =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>The core's data folder when <c>--data</c> is not given.</summary>
    public static string DefaultDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AutomatRpa", "core");

    private static int RunCore(string[] args, TextWriter error, CancellationToken stop)
    {
        var options = new CoreOptions(DefaultDataDirectory(), ProductVersion()) { Log = error };
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data" when i + 1 < args.Length:
                    options = options with { DataDirectory = args[++i] };
                    break;
                case "--maintenance":
                    options = options with { Maintenance = true };
                    break;
                case "--agent-endpoint" when i + 1 < args.Length && IPEndPoint.TryParse(args[i + 1], out var endpoint):
                    options = options with { AgentEndpoint = endpoint };
                    i++;
                    break;
                case "--admin-pipe" when i + 1 < args.Length:
                    options = options with { AdminPipe = args[++i] };
                    break;
                case "--admin-socket" when i + 1 < args.Length:
                    options = options with { AdminSocket = args[++i] };
                    break;
                default:
                    error.WriteLine(Help);
                    return Usage;
            }
        }

        try
        {
            var runtime = CoreRuntime.StartAsync(options, cancellation: stop).GetAwaiter().GetResult();
            try
            {
                error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"automatrpa-core {options.ProductVersion} started, data in {options.DataDirectory}"));
                stop.WaitHandle.WaitOne();
                return Ok;
            }
            finally
            {
                runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException
            or AutomatRpa.Core.Vault.VaultException or System.Security.Cryptography.CryptographicException)
        {
            error.WriteLine($"the core cannot start: {e.Message}");
            return Failed;
        }
    }
}
