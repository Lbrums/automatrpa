extern alias AgentHost;
extern alias CliHost;
extern alias CoreHost;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The M0 placeholders of the three hosts: <c>--version</c> prints the version and exits 0, anything
/// else prints the usage and exits 64. Tests in one class run one at a time, so redirecting the console is safe.</summary>
public class HostEntryPointTests
{
    private static (int Code, string Out, string Err) Run(Func<string[], int> main, params string[] args)
    {
        var (oldOut, oldErr) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            return (main(args), output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    public static TheoryData<string> Hosts => ["core", "agent", "cli"];

    private static Func<string[], int> EntryPoint(string host) => host switch
    {
        "core" => CoreHost::AutomatRpa.Core.Host.Program.Main,
        "agent" => AgentHost::AutomatRpa.Agent.Program.Main,
        _ => CliHost::AutomatRpa.Cli.Program.Main,
    };

    [Theory]
    [MemberData(nameof(Hosts))]
    public void Version_prints_the_product_version(string host)
    {
        var (code, output, _) = Run(EntryPoint(host), "--version");
        Assert.Equal(0, code);
        Assert.False(string.IsNullOrWhiteSpace(output));
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public void Unknown_arguments_print_the_usage_and_exit_64(string host)
    {
        var (code, _, error) = Run(EntryPoint(host), "--unknown");
        Assert.Equal(64, code);
        Assert.Contains("usage", error, StringComparison.Ordinal);
    }
}
