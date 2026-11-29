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

    /// <summary>The highest <c>--run-limit</c> the core takes (provisional DEC-151).</summary>
    public const int MaxRunLimit = 1000;

    private const string Help = """
        usage:
          automatrpa-core --version
          automatrpa-core run [--data <folder>] [--maintenance] [--agent-endpoint <address:port>] [--api-endpoint <address:port>]
                              [--admin-pipe <name>] [--admin-socket <path>] [--service]
                              [--api-requests-per-minute <n>] [--login-requests-per-minute <n>]
                              [--run-disk-quota-gib <n>] [--run-limit <n>]
            (--service: started by the Windows service control manager as the service AutomatRpaCore;
             serves the local administration channel in every state; once the installation is set up with
             'automatrpa setup', and outside --maintenance, serves the agents and runs the queue;
             stops on Ctrl+C or SIGTERM; the API allows 120 requests a minute per identity and 5 logins a
             minute per address by default, 0 turns a limit off; the files of one run may take 10 GiB of
             the data folder by default, 0 turns that quota off; --run-limit sets how many runs run at once,
             by default 1.25 per vCPU, at most 20)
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

    /// <summary>Name of the core's Windows service (the minimal installer of M3).</summary>
    public const string ServiceName = "AutomatRpaCore";

    private static int RunCore(string[] args, TextWriter error, CancellationToken stop)
    {
        var options = new CoreOptions(DefaultDataDirectory(), ProductVersion()) { Log = error };
        var service = false;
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
                case "--api-endpoint" when i + 1 < args.Length && IPEndPoint.TryParse(args[i + 1], out var api):
                    options = options with { ApiEndpoint = api };
                    i++;
                    break;
                case "--admin-pipe" when i + 1 < args.Length:
                    options = options with { AdminPipe = args[++i] };
                    break;
                case "--admin-socket" when i + 1 < args.Length:
                    options = options with { AdminSocket = args[++i] };
                    break;
                case "--service":
                    service = true;
                    break;
                case "--api-requests-per-minute" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var requests):
                    options = options with { RateLimits = options.RateLimits with { RequestsPerMinute = requests } };
                    i++;
                    break;
                case "--login-requests-per-minute" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var logins):
                    options = options with { RateLimits = options.RateLimits with { LoginPerMinute = logins } };
                    i++;
                    break;
                case "--run-disk-quota-gib" when i + 1 < args.Length && long.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var gib) && gib <= 1L << 20:
                    options = options with { RunDiskBytes = gib << 30 };
                    i++;
                    break;
                case "--run-limit" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var runLimit) && runLimit is >= 1 and <= MaxRunLimit:
                    options = options with { RunLimit = runLimit };
                    i++;
                    break;
                default:
                    error.WriteLine(Help);
                    return Usage;
            }
        }

        if (!service)
        {
            return Serve(options, error, stop);
        }

        if (!OperatingSystem.IsWindows())
        {
            error.WriteLine("--service runs only under the Windows service control manager");
            return Usage;
        }

        try
        {
            return AutomatRpa.Platform.Windows.WindowsService.Run(ServiceName, token =>
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(token, stop);
                // Under the service manager the standard error goes nowhere: the log is a file of the data folder (RNF-006).
                using var log = ServiceLog(Path.Combine(options.DataDirectory, "logs"), "core.log");
                try
                {
                    return Task.FromResult(Serve(options with { Log = log }, log, both.Token));
                }
                catch (Exception e)
                {
                    log.WriteLine($"the core stopped on an unexpected error: {e}");
                    throw;
                }
            });
        }
        catch (InvalidOperationException e)
        {
            error.WriteLine(e.Message);
            return Failed;
        }
    }

    /// <summary>The log of a service: <paramref name="file"/> in <paramref name="folder"/>, appended, one line at a
    /// time, safe to share between threads.</summary>
    public static TextWriter ServiceLog(string folder, string file)
    {
        Directory.CreateDirectory(folder);
        var stream = new FileStream(Path.Combine(folder, file), FileMode.Append, FileAccess.Write, FileShare.Read);
        return TextWriter.Synchronized(new StreamWriter(stream, new System.Text.UTF8Encoding(false)) { AutoFlush = true });
    }

    private static int Serve(CoreOptions options, TextWriter error, CancellationToken stop)
    {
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
