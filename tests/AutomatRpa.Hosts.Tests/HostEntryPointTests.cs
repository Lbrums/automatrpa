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

    public static TheoryData<string> Services => ["core", "agent"];

    /// <summary>RNF-010, the minimal installer of M3: <c>run --service</c> runs only under the Windows service
    /// control manager. From a console it stops at once with the reason, on Windows (the dispatcher refuses a
    /// process the manager did not start) and elsewhere (no service manager), and never starts the host.</summary>
    [Theory]
    [MemberData(nameof(Services))]
    public void RNF_010_run_as_a_service_refuses_a_process_the_service_manager_did_not_start(string host)
    {
        var (code, _, error) = Run(EntryPoint(host), "run", "--service");
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(1, code);
            Assert.Contains("service control manager", error, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(64, code);
            Assert.Contains("only under the Windows service control manager", error, StringComparison.Ordinal);
        }
    }

    /// <summary>RF-010 and RF-017 (provisional DEC-147): the core reads its request limits and run disk quota, and
    /// the agent its disk quotas, from the command line; a value that is not a count shows the usage.</summary>
    [Fact]
    public void RF_017_the_core_takes_its_request_limits_and_run_disk_quota_from_the_command_line()
    {
        var (code, _, error) = Run(EntryPoint("core"), "run", "--api-requests-per-minute", "10", "--login-requests-per-minute", "0",
            "--run-disk-quota-gib", "5", "--run-limit", "20", "--service");
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 64, code);
        Assert.Contains("service control manager", error, StringComparison.Ordinal);

        Assert.Equal(64, Run(EntryPoint("core"), "run", "--run-disk-quota-gib", "much").Code);
        Assert.Equal(64, Run(EntryPoint("core"), "run", "--api-requests-per-minute", "-1").Code);
        Assert.Equal(64, Run(EntryPoint("core"), "run", "--run-limit", "0").Code);
        Assert.Equal(64, Run(EntryPoint("core"), "run", "--run-limit", "1001").Code);
    }

    [Theory]
    [InlineData(AgentHost::AutomatRpa.Agent.Program.Unavailable, "--attempt-disk-quota-mib", "512", "--disk-quota-gib", "20", "--min-free-gib", "1")]
    [InlineData(AgentHost::AutomatRpa.Agent.Program.Usage, "--disk-quota-gib", "lots")]
    [InlineData(AgentHost::AutomatRpa.Agent.Program.Usage, "--min-free-gib", "-2")]
    public void RF_010_the_agent_takes_its_disk_quotas_from_the_command_line(int expected, params string[] flags)
    {
        using var error = new StringWriter();

        // Without a machine key store the agent stops after reading its command line, before connecting.
        Assert.Equal(expected, AgentHost::AutomatRpa.Agent.Program.Run(["run", .. flags], new StringReader(string.Empty), TextWriter.Null, error, null,
            TimeProvider.System, TestContext.Current.CancellationToken));
    }
}
