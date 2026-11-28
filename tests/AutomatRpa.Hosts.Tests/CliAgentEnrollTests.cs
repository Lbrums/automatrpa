extern alias AgentHost;
extern alias CliHost;

using AgentHost::AutomatRpa.Agent.Admin;
using AgentHost::AutomatRpa.Agent.Credentials;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using AgentAdminCommands = CliHost::AutomatRpa.Cli.AgentAdminCommands;

namespace AutomatRpa.Hosts.Tests;

/// <summary>DEC-115 (DEC-94, rules 1 to 3; ADR-013 item 9; RNF-003): <c>automatrpa agent enroll</c> hands the
/// one-time code to the agent's own channel, so the agent service enrolls itself and its key belongs to the
/// service account. Over the Linux development transport, with a fake enrollment (the real one is tested in
/// <c>AgentCredentialManagerTests</c>) and a fixed caller.</summary>
public sealed class CliAgentEnrollTests : IAsyncDisposable
{
    private const string Code = "fake-enrollment-code-0123456789";

    private readonly string directory = Directory.CreateTempSubdirectory("arp-cli-enroll-").FullName;
    private readonly List<AgentAdminAuditRecord> audit = [];
    private readonly FakeEnrollment enrollment = new();
    private WebApplication? host;

    private string Socket => Path.Combine(directory, "agent", "admin.sock");

    public async ValueTask DisposeAsync()
    {
        if (host is not null)
        {
            await host.DisposeAsync();
        }

        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    private async Task<bool> Start(IAgentEnrollment? with)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("the Unix socket transport is the Linux development channel; Windows uses the agent's pipe");
            return false;
        }

        var caller = new AgentAdminCaller("root", "0", "peer", 42, 0, true, HighIntegrity: true, System: false, Remote: false);
        host = await AgentAdminHost.StartUnixSocketAsync(Socket, new AgentAdminOptions("9.8.7-test", new NoSlots(), with), new ListAudit(audit),
            new FixedCallers(caller), TestContext.Current.CancellationToken);
        return true;
    }

    private (int Code, string Output, string Error) Cli(string stdin, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = AgentAdminCommands.TryRun([.. args, "--agent-socket", Socket], output, error, input: new StringReader(stdin)) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task DEC_115_the_agent_enrolls_itself_with_the_code_from_the_standard_input_and_never_shows_it()
    {
        if (!await Start(enrollment))
        {
            return;
        }

        var (code, output, error) = Cli(Code + "\n", "agent", "enroll", "--core", "https://core.example.test:8444", "--name", "agent-01");

        Assert.Equal((0, string.Empty), (code, error));
        Assert.Contains("enrolled as agent-id-1 in the production environment", output, StringComparison.Ordinal);
        Assert.Equal(("https://core.example.test:8444/", Code, "agent-01"), enrollment.Received);
        Assert.Equal("agent_admin.enroll_agent allowed", $"{audit.Single().Action} {audit.Single().Result}");
        Assert.DoesNotContain(Code, output + error + string.Join(' ', audit), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DEC_115_an_enrolled_agent_and_a_refused_code_are_reported_and_enroll_nothing()
    {
        if (!await Start(enrollment))
        {
            return;
        }

        enrollment.Refusal = "the core refused the enrollment code";
        var refused = Cli(Code, "agent", "enroll", "--name", "agent-01", "--core", "https://core.example.test:8444");
        Assert.Equal(1, refused.Code);
        Assert.Contains("the core refused the enrollment code", refused.Error, StringComparison.Ordinal);

        enrollment.Refusal = null;
        enrollment.Enrolled = true;
        var again = Cli(Code, "agent", "enroll", "--core", "https://core.example.test:8444", "--name", "agent-01");
        Assert.Equal(1, again.Code);
        Assert.Contains("already enrolled", again.Error, StringComparison.Ordinal);

        enrollment.Enrolled = false;
        var http = Cli(Code, "agent", "enroll", "--core", "http://core.example.test:8444", "--name", "agent-01");
        Assert.Contains("must be https", http.Error, StringComparison.Ordinal);

        var empty = Cli(string.Empty, "agent", "enroll", "--core", "https://core.example.test:8444", "--name", "agent-01");
        Assert.Equal(64, empty.Code);
        Assert.Equal(1, enrollment.Calls);
        Assert.Equal(["failed", "failed", "failed"], audit.Select(a => a.Result));
    }

    [Fact]
    public async Task DEC_115_the_cli_entry_point_hands_its_standard_input_to_the_enrollment()
    {
        if (!await Start(enrollment))
        {
            return;
        }

        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = CliHost::AutomatRpa.Cli.Program.Run(["agent", "enroll", "--core", "https://core.example.test:8444", "--name", "agent-01", "--agent-socket", Socket],
            new StringReader(Code + "\n"), output, error);

        Assert.True(code == 0, error.ToString());
        Assert.Equal(Code, enrollment.Received.Token);
    }

    [Fact]
    public async Task DEC_115_an_agent_channel_without_enrollment_says_so()
    {
        if (!await Start(null))
        {
            return;
        }

        var (code, _, error) = Cli(Code, "agent", "enroll", "--core", "https://core.example.test:8444", "--name", "agent-01");

        Assert.Equal(1, code);
        Assert.Contains("does not enroll through its local channel", error, StringComparison.Ordinal);
    }

    private sealed class FakeEnrollment : IAgentEnrollment
    {
        public bool Enrolled { get; set; }

        public string? Refusal { get; set; }

        public int Calls { get; private set; }

        public (string Core, string Token, string Name) Received { get; private set; }

        public Task<(string AgentId, string Environment)> EnrollAsync(Uri core, string token, string name, CancellationToken cancellation)
        {
            Calls++;
            Received = (core.ToString(), token, name);
            return Refusal is { } refusal
                ? Task.FromException<(string, string)>(new CredentialException(refusal))
                : Task.FromResult(("agent-id-1", "production"));
        }
    }

    private sealed class NoSlots : ISlotPasswords
    {
        public IReadOnlyCollection<string> Slots => [];

        public (bool HasPassword, bool RotationPending) State(string slot) => (false, false);

        public void Stage(string slot, ReadOnlySpan<char> password) => throw new InvalidOperationException();

        public bool Commit(string slot) => throw new InvalidOperationException();
    }

    private sealed class FixedCallers(AgentAdminCaller caller) : IAgentAdminCallerSource
    {
        public AgentAdminCaller? Read(HttpContext context) => caller;
    }

    private sealed class ListAudit(List<AgentAdminAuditRecord> records) : IAgentAdminAudit
    {
        public void Record(AgentAdminAuditRecord record)
        {
            lock (records)
            {
                records.Add(record);
            }
        }
    }
}
