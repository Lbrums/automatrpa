extern alias AgentHost;
extern alias CliHost;

using AutomatRpa.Abstractions.Secrets;
using Agent = AgentHost::AutomatRpa.Agent.Program;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>A secret on the command line is refused, with how to pass it instead (CA-018.3, RF-011, RNF-003):
/// by both programs of the product, before any command runs and without writing the value anywhere.</summary>
public sealed class SecretArgumentTests
{
    private const string FakeSecret = "fake-secret-value-0000";

    [Theory]
    [InlineData("agent", "enrollment-code", "--environment", "dev", "--token", FakeSecret)]
    [InlineData("admin", "status", "--password=" + FakeSecret)]
    [InlineData("vault", "rotate-master-key", "--recovery-passphrase", FakeSecret)]
    [InlineData("validate", "--api_key", FakeSecret, "flow.flow.yaml")]
    [InlineData("--secret", FakeSecret)]
    public void CA_018_3_the_cli_refuses_a_secret_argument_and_says_how_to_pass_it(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = Cli.Run(args, output, error);

        Assert.Equal(Cli.Usage, code);
        Assert.Empty(output.ToString());
        Assert.Contains("is refused", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("standard input", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSecret, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("enroll", "--core", "https://core.test", "--name", "a", "--token", FakeSecret)]
    [InlineData("run", "--private-key=" + FakeSecret)]
    public void CA_018_3_the_agent_refuses_a_secret_argument_and_says_how_to_pass_it(params string[] args)
    {
        using var error = new StringWriter();

        var code = Agent.Run(args, new StringReader(string.Empty), TextWriter.Null, error, null, TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Equal(Agent.Usage, code);
        Assert.Contains("is refused", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSecret, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "validate", "--catalog", "c", "--format", "json", "f.flow.yaml")]
    [InlineData(null, "agent", "enrollment-code", "--environment", "token-env")]
    [InlineData("--Token", "x", "--Token=y")]
    [InlineData("-password", "-password")]
    public void CA_018_3_only_options_that_name_a_secret_are_refused(string? expected, params string[] args) =>
        Assert.Equal(expected, SecretArguments.Find(args));
}
