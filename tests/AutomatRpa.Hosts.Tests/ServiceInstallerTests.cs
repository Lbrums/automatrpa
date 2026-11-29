extern alias CliHost;

using System.Security.AccessControl;
using System.Security.Principal;
using AutomatRpa.Platform.Windows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using InstallCommands = CliHost::AutomatRpa.Cli.InstallCommands;
using UpdateCommands = CliHost::AutomatRpa.Cli.UpdateCommands;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The minimal installer of M3 on a real Windows Server (RNF-010, part; DEC-115; ADR-006 rules 1, 2 and
/// 8; ADR-012 rule 8; DEC-96, DEC-97): <c>automatrpa install core</c> and <c>install agent</c> register the real
/// hosts as services under their virtual accounts, the services start and serve their channels, the folders and
/// rules are as the ADRs say, the agent's copy of each slot password goes through the agent's own pipe, and
/// <c>uninstall</c> removes them. The hosts are copied under Program Files, where a virtual account can read
/// them. Windows Server as an elevated administrator (the CI runners are); it changes the machine, so it runs
/// only there, with <c>ARP_INSTALL_TESTS=required</c> or on a CI runner.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ServiceInstallerTests : IDisposable
{
    private readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AutomatRpaTest-" + Guid.NewGuid().ToString("N")[..8]);

    private bool installed;

    public void Dispose()
    {
        if (OperatingSystem.IsWindows() && installed)
        {
            using var sink = new StringWriter();
            InstallCommands.TryRun(["uninstall", "agent", "--remove-slots", "--slots", "1", "--slot-prefix", "arpi-"], sink, sink);
            InstallCommands.TryRun(["uninstall", "agent", "--remove-slots", "--slots", "2", "--slot-prefix", "arpd-"], sink, sink);
            InstallCommands.TryRun(["uninstall", "core"], sink, sink);
        }

        // The service's process may hold its files for a moment after it reported STOPPED.
        for (var attempt = 0; Directory.Exists(root); attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception e) when ((e is UnauthorizedAccessException or IOException) && attempt < 60)
            {
                Thread.Sleep(500);
            }
        }
    }

    [Theory]
    [InlineData(@"""C:\Program Files\A\core.exe"" run --service --data ""D:\arp data""", @"C:\Program Files\B\core.exe",
        @"""C:\Program Files\B\core.exe"" run --service --data ""D:\arp data""")]
    [InlineData(@"C:\arp\core.exe run --service", @"C:\arp2\core.exe", @"C:\arp2\core.exe run --service")]
    [InlineData(@"C:\arp\core.exe", @"C:\new dir\core.exe", @"""C:\new dir\core.exe""")]
    [InlineData(@"""C:\unclosed", @"C:\x.exe", @"C:\x.exe")]
    public void RNF_010_an_update_replaces_the_program_of_the_service_command_line_and_keeps_its_arguments(string commandLine, string executable, string expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the service installer is Windows only");
        }

        Assert.Equal(expected, ServiceInstaller.WithProgram(commandLine, executable));
    }

    [Theory]
    [InlineData(@"""C:\A\core.exe"" run --service --data ""D:\arp data""", true, @"""C:\A\core.exe"" run --service --data ""D:\arp data"" --maintenance")]
    [InlineData(@"""C:\A\core.exe"" run --service --maintenance", true, @"""C:\A\core.exe"" run --service --maintenance")]
    [InlineData(@"""C:\A\core.exe"" run --service --maintenance --maintenance ", false, @"""C:\A\core.exe"" run --service")]
    [InlineData(@"C:\A\core.exe run --service", false, @"C:\A\core.exe run --service")]
    public void DEC_159_maintenance_mode_is_the_last_argument_of_the_service_command_line(string commandLine, bool on, string expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("the service installer is Windows only");
        }

        Assert.Equal(expected, ServiceInstaller.WithMaintenance(commandLine, on));
    }

    /// <summary>On a CI runner, or on a disposable server with ARP_INSTALL_TESTS=required; never over an
    /// installation that is already there, which the cleanup would remove.</summary>
    private bool Enabled()
    {
        if (!OperatingSystem.IsWindows()
            || (Environment.GetEnvironmentVariable("ARP_INSTALL_TESTS") != "required" && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"))
        {
            return false;
        }

        Assert.SkipWhen(ServiceInstaller.State(InstallCommands.CoreService) is not null || ServiceInstaller.State(InstallCommands.AgentService) is not null,
            "an AutomatRPA service is installed on this server: the test does not touch it");
        installed = true;
        return true;
    }

    private string Install(string folder = "bin")
    {
        // The hosts and their dependencies, as the test output holds them.
        var bin = Path.Combine(root, folder);
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(bin, Path.GetRelativePath(AppContext.BaseDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return bin;
    }

    private static (int Code, string Output, string Error) Cli(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = InstallCommands.TryRun(args, output, error) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task DEC_115_the_core_runs_as_a_service_under_its_virtual_account_with_a_protected_data_folder()
    {
        if (!Enabled())
        {
            Assert.Skip("installs Windows services: Windows CI runners, or ARP_INSTALL_TESTS=required on a disposable Windows Server");
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var bin = Install();
        var data = Path.Combine(root, "core data");
        var (code, output, error) = Cli("install", "core", "--binary", Path.Combine(bin, "AutomatRpa.Core.Host.exe"), "--data", data);

        Assert.True(code == 0, $"install core: {code}\n{output}\n{error}");
        Assert.Equal("running", ServiceInstaller.State(InstallCommands.CoreService));
        var sid = ServiceInstaller.Sid(InstallCommands.CoreService);
        Assert.StartsWith("S-1-5-80-", sid.Value, StringComparison.Ordinal);
        // The vault's machine key of this data folder exists for the core's account and SYSTEM: the administrator
        // who installed it cannot open it (ADR-012 decision 2, DEC-118).
        var vaultKey = AutomatRpa.Abstractions.Keys.VaultKeyNames.Protector(data);
        Assert.Contains($"vault key {vaultKey} created for", output, StringComparison.Ordinal);
        using (var opened = CngRsaKeys.Open(vaultKey))
        {
            Assert.Null(opened);
        }

        Assert.False(CngRsaKeys.CreateUnlessExists(vaultKey, sid), "the key is there: a second creation leaves it");


        // The core serves its local administration channel from the service's process (ADR-013, rule 5) and
        // writes its data, which only SYSTEM, the administrators and its own account can reach (ADR-012 rule 8).
        var process = WaitFor(() => File.Exists(@"\\.\pipe\" + AdminPipe.Name("setup")) ? AdminPipe.ServiceProcessId(InstallCommands.CoreService) : null);
        Assert.NotNull(process);
        using (var pipe = await AdminPipe.ConnectAsync(AdminPipe.Name("setup"), process.Value, TestContext.Current.CancellationToken))
        {
            Assert.True(pipe.IsConnected, "the pipe's server is the service's process");
        }

        Assert.True(File.Exists(Path.Combine(data, "logs", "core.log")), "the service writes its log in the data folder");
        Assert.NotEmpty(WaitFor(() => Directory.EnumerateFileSystemEntries(data).Any() ? "written" : null) ?? string.Empty);
        var (rules, isProtected) = InstallationFolders.Read(data);
        Assert.True(isProtected);
        Assert.Equal(
            new HashSet<string> { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value, sid.Value },
            rules.Select(r => r.Account.Value).ToHashSet());
        Assert.Contains(rules, r => r.Account == sid && r.Rights.HasFlag(FileSystemRights.Modify) && !r.Rights.HasFlag(FileSystemRights.ChangePermissions));
        Assert.Equal("7443,8443", InboundFirewall.Ports(InstallCommands.CoreRule));

        // RNF-010 (DEC-149): the update points the service at the new binary with the same arguments, and the
        // inbound rule follows it with the same ports. The backup is a fake here: the installation is not set up.
        var next = Path.Combine(Install("bin next"), "AutomatRpa.Core.Host.exe");
        var arguments = ServiceInstaller.CommandLineOf(InstallCommands.CoreService)!;
        using (var output2 = new StringWriter())
        using (var error2 = new StringWriter())
        {
            var updated = UpdateCommands.TryRun(["update", "core", "--binary", next, "--backup-out", Path.Combine(root, "before.zip")], TextReader.Null, output2, error2,
                admin: command => 0);
            Assert.True(updated == 0, $"update core: {updated}\n{output2}\n{error2}");
        }

        Assert.Equal("running", ServiceInstaller.State(InstallCommands.CoreService));
        Assert.Equal(ServiceInstaller.WithProgram(arguments, next), ServiceInstaller.CommandLineOf(InstallCommands.CoreService));
        Assert.StartsWith("\"" + next + "\" run --service --data", ServiceInstaller.CommandLineOf(InstallCommands.CoreService), StringComparison.Ordinal);
        Assert.Equal("7443,8443", InboundFirewall.Ports(InstallCommands.CoreRule));

        // DEC-159: maintenance on restarts the service with --maintenance last, and off without it.
        var updatedLine = ServiceInstaller.CommandLineOf(InstallCommands.CoreService)!;
        foreach (var on in new[] { true, false })
        {
            using var output3 = new StringWriter();
            using var error3 = new StringWriter();
            var toggled = UpdateCommands.TryRun(["maintenance", on ? "on" : "off"], TextReader.Null, output3, error3, admin: command => 0);
            Assert.True(toggled == 0, $"maintenance: {toggled}\n{output3}\n{error3}");
            Assert.Equal("running", ServiceInstaller.State(InstallCommands.CoreService));
            Assert.Equal(on ? updatedLine + " --maintenance" : updatedLine, ServiceInstaller.CommandLineOf(InstallCommands.CoreService));
        }

        Assert.Equal(0, Cli("uninstall", "core").Code);
        Assert.Null(ServiceInstaller.State(InstallCommands.CoreService));
        Assert.Null(InboundFirewall.Ports(InstallCommands.CoreRule));
        Assert.True(Directory.Exists(data));
    }

    [Fact]
    public void DEC_115_the_agent_service_takes_its_slot_passwords_through_its_pipe_and_waits_for_the_enrollment()
    {
        if (!Enabled())
        {
            Assert.Skip("installs Windows services: Windows CI runners, or ARP_INSTALL_TESTS=required on a disposable Windows Server");
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var bin = Install();
        var state = Path.Combine(root, "agent state");
        var (code, output, error) = Cli("install", "agent", "--binary", Path.Combine(bin, "AutomatRpa.Agent.exe"), "--slots", "1", "--slot-prefix", "arpi-",
            "--state", state, "--allow", "192.0.2.10");

        Assert.True(code == 0, $"install agent: {code}\n{output}\n{error}");
        Assert.Contains("slot 'arpi-1': password rotated", output, StringComparison.Ordinal);
        // Not enrolled: the service keeps running, serving its channel, and runs no attempt (DEC-115).
        Assert.Equal("running", ServiceInstaller.State(InstallCommands.AgentService));
        var status = Cli2("slot", "status");
        Assert.True(status.Code == 0, status.Error);
        Assert.Contains("slot arpi-1: ok", status.Output, StringComparison.Ordinal);
        // The slot egress rule names the slot (DEC-96).
        var slot = (SecurityIdentifier)new NTAccount(Environment.MachineName, "arpi-1").Translate(typeof(SecurityIdentifier));
        Assert.Null(SlotFirewall.Verify([slot]));
        Assert.True(InstallationFolders.Read(state).Protected);
        Assert.Contains("the agent is not enrolled", WaitFor(() => ReadShared(Path.Combine(state, "logs", "agent.log")) is { } text && text.Contains("not enrolled", StringComparison.Ordinal) ? text : null) ?? string.Empty,
            StringComparison.Ordinal);

        // Installing again over the same state (an upgrade, a new --allow) keeps the agent working: the service is
        // stopped, reconfigured and started, and the slots get a new password through the agent again.
        var again = Cli("install", "agent", "--binary", Path.Combine(bin, "AutomatRpa.Agent.exe"), "--slots", "1", "--slot-prefix", "arpi-",
            "--state", state, "--allow", "192.0.2.11");
        Assert.True(again.Code == 0, $"install agent again: {again.Code}\n{again.Output}\n{again.Error}");
        Assert.Equal("running", ServiceInstaller.State(InstallCommands.AgentService));
        Assert.Contains("slot arpi-1: ok", Cli2("slot", "status").Output, StringComparison.Ordinal);

        Assert.Equal(0, Cli("uninstall", "agent", "--remove-slots", "--slots", "1", "--slot-prefix", "arpi-").Code);
        Assert.Null(ServiceInstaller.State(InstallCommands.AgentService));
        Assert.Throws<IdentityNotMappedException>(() => new NTAccount(Environment.MachineName, "arpi-1").Translate(typeof(SecurityIdentifier)));
    }

    /// <summary>The M3 demonstration (delivery plan, M3 exit: "o cenário de demonstração roda sozinho no CI manual
    /// de fechamento no Windows Server 2022 e 2025", N4): on a server with nothing installed, the core and the agent
    /// are installed as services, the installation is set up and the agent enrolled through the local channels,
    /// then an operator signs in with the CLI, publishes three flows, one per v1 automation kind (API, data and a
    /// page read by a headless browser, RF-013 part), triggers them, follows their state live on the event stream
    /// (CA-015.1, CA-023.2) and reads their logs; the core serves the web UI with its CSP nonce (CA-016.4).</summary>
    [Fact]
    public async Task CA_013_1_the_demonstration_installs_publishes_triggers_and_follows_three_flows_on_installed_services()
    {
        if (!Enabled())
        {
            Assert.Skip("installs Windows services: Windows CI runners, or ARP_INSTALL_TESTS=required on a disposable Windows Server");
            return;
        }

        var python = Environment.GetEnvironmentVariable("ARP_DEMO_PYTHON");
        if (string.IsNullOrEmpty(python) || !File.Exists(python))
        {
            Assert.Fail("ARP_DEMO_PYTHON must name the interpreter with Playwright and its Chromium (the CI's demonstration step prepares it)");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var bin = Install();
        const string password = "fake-Demo-pass-0001";
        var installCore = Cli("install", "core", "--binary", Path.Combine(bin, "AutomatRpa.Core.Host.exe"), "--data", Path.Combine(root, "core data"));
        Assert.True(installCore.Code == 0, $"install core: {installCore.Output}\n{installCore.Error}");

        // The initial setup and the enrollment code over the core's local channel, as an elevated administrator,
        // once the service has opened that channel (a started service may still be opening its database).
        Assert.NotNull(WaitFor(() => File.Exists(@"\\.\pipe\" + AdminPipe.Name("setup")) ? "listening" : null));
        // The pipe is named: the fault-injection tests may run their own core on this runner at the same time.
        var setup = CoreAdmin($"{password}\nfake demo passphrase 0001\n", "setup", "--name", "Demo Corp", "--mode", "development", "--admin", "demo.admin",
            "--tls-self-signed", "localhost,127.0.0.1", "--recovery-key-out", Path.Combine(root, "recovery.key"));
        Assert.True(setup.Code == 0, $"setup: {setup.Output}\n{setup.Error}\ncore log:\n{ReadShared(Path.Combine(root, "core data", "logs", "core.log"))}");
        var status = WaitFor(() => CoreAdmin(null, "admin", "status") is { Code: 0 } s && s.Output.Contains("tls key fingerprint: ", StringComparison.Ordinal) ? s.Output : null);
        Assert.NotNull(status);
        var pin = status.Split('\n').Single(l => l.StartsWith("tls key fingerprint: ", StringComparison.Ordinal))["tls key fingerprint: ".Length..].Trim();
        var code = CoreAdmin(null, "agent", "enrollment-code", "--environment", "development");
        Assert.True(code.Code == 0, code.Error);

        await using var site = await DemoSite.StartAsync(ct);

        // The administrator signs in and makes a developer (RF-019: the administrator role does not publish).
        var login = WaitFor(() => Domain(password + "\n", "login", "--server", "https://localhost:8443", "--user", "demo.admin", "--pin", pin) is { Code: 0 } l ? l.Output : null);
        Assert.NotNull(login);
        const string developerPassword = "fake-Demo-dev-pass-0002";
        var adminLogin = CliHost::AutomatRpa.Cli.DomainCommands.Load()!;
        using (var admin = CliHost::AutomatRpa.Cli.DomainCommands.Client(adminLogin.Server, adminLogin.Pin, adminLogin.Token))
        {
            using var created = await admin.PostAsync("users", Json(new System.Text.Json.Nodes.JsonObject
            {
                ["username"] = "demo.dev",
                ["displayName"] = "Demo developer",
                ["password"] = developerPassword,
            }), ct);
            Assert.True(created.StatusCode == System.Net.HttpStatusCode.Created, $"POST /users: {created.StatusCode} {await created.Content.ReadAsStringAsync(ct)}");
            var developer = (string)System.Text.Json.Nodes.JsonNode.Parse(await created.Content.ReadAsStringAsync(ct))!["id"]!;
            using var granted = await admin.PostAsync("role-grants", Json(new System.Text.Json.Nodes.JsonObject
            {
                ["userId"] = developer,
                ["role"] = "developer",
                ["environment"] = "development",
            }), ct);
            Assert.True(granted.StatusCode == System.Net.HttpStatusCode.Created, $"POST /role-grants: {granted.StatusCode} {await granted.Content.ReadAsStringAsync(ct)}");

            // The environment's allowed destinations: the demonstration's site only (RF-029, DEC-141).
            var siteUri = new Uri(site.Url);
            using var allowed = await admin.PutAsync("network-allowlist?environment=development", Json(new System.Text.Json.Nodes.JsonObject
            {
                ["items"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["host"] = siteUri.Host, ["port"] = siteUri.Port, ["description"] = "demo site" }),
            }), ct);
            Assert.True(allowed.StatusCode == System.Net.HttpStatusCode.OK, $"PUT /network-allowlist: {allowed.StatusCode} {await allowed.Content.ReadAsStringAsync(ct)}");
        }

        // The agent as a service with two slots, the demonstration's interpreter and only the local server allowed.
        var installAgent = Cli("install", "agent", "--binary", Path.Combine(bin, "AutomatRpa.Agent.exe"), "--slots", "2", "--slot-prefix", "arpd-",
            "--state", Path.Combine(root, "agent state"), "--python", python, "--allow", "127.0.0.1");
        Assert.True(installAgent.Code == 0, $"install agent: {installAgent.Output}\n{installAgent.Error}");
        var enroll = Domain(code.Output.Trim() + "\n", "agent", "enroll", "--core", "https://localhost:7443", "--name", "demo-agent");
        Assert.True(enroll.Code == 0, $"enroll: {enroll.Output}\n{enroll.Error}\nagent log:\n{ReadShared(Path.Combine(root, "agent state", "logs", "agent.log"))}");

        // The agent got the list in its welcome; the administrator of its server applies it to the slot rule, and
        // only then do attempts start (DEC-141, fail closed).
        var firewall = WaitFor(() => Cli2("slot", "firewall", "show") is { Code: 0 } f ? f.Output : null);
        Assert.True(firewall?.Contains($"  {new Uri(site.Url).Host}:{new Uri(site.Url).Port}", StringComparison.Ordinal) == true,
            $"slot firewall show: {firewall}\nagent log:\n{ReadShared(Path.Combine(root, "agent state", "logs", "agent.log"))}");
        var apply = Cli2("slot", "firewall", "apply");
        Assert.True(apply.Code == 0, $"slot firewall apply: {apply.Output}\n{apply.Error}");
        if (OperatingSystem.IsWindows())
        {
            // The rule the agent checks before each attempt now names the list of the dispatches (DEC-96).
            SecurityIdentifier[] slotSids =
            [
                (SecurityIdentifier)new NTAccount(Environment.MachineName, "arpd-1").Translate(typeof(SecurityIdentifier)),
                (SecurityIdentifier)new NTAccount(Environment.MachineName, "arpd-2").Translate(typeof(SecurityIdentifier)),
            ];
            Assert.Null(SlotFirewall.VerifyList(slotSids, firewall!.Split(' ')[2].TrimEnd(',')));
        }

        // The developer, from the CLI: login, the folder, three flows.
        Assert.Equal(0, Domain(developerPassword + "\n", "login", "--server", "https://localhost:8443", "--user", "demo.dev", "--pin", pin).Code);
        var stored = CliHost::AutomatRpa.Cli.DomainCommands.Load()!;
        using var api = CliHost::AutomatRpa.Cli.DomainCommands.Client(stored.Server, stored.Pin, stored.Token);
        var folders = System.Text.Json.Nodes.JsonNode.Parse(await api.GetStringAsync("folders?environment=development", ct))!;
        var folder = (string)folders["items"]!.AsArray().Single(f => (string?)f!["name"] == "default")!["id"]!;

        var flows = new Dictionary<string, (string Flow, string[] Params, string Log)>
        {
            ["demo_api"] = ("""
                schema: automatrpa/flow/v1
                id: demo_api
                params:
                  url: { type: string, required: true }
                steps:
                  - id: fetch
                    uses: std.http.get_json@1.0.0
                    with: { url: "${{ params.url }}", field: currency }
                outputs:
                  currency: ${{ steps.fetch.outputs.value }}
                """, ["--param", $"url={site.Url}/rates"], "GET answered 200"),
            ["demo_data"] = ("""
                schema: automatrpa/flow/v1
                id: demo_data
                params:
                  csv: { type: string, required: true }
                steps:
                  - id: total
                    uses: std.data.csv_sum@1.0.0
                    with: { csv: "${{ params.csv }}", column: amount }
                outputs:
                  total: ${{ steps.total.outputs.total }}
                """, ["--param", "csv=item,amount\nfake a,10.10\nfake b,0.20\n"], "summed 2 rows"),
            ["demo_web"] = ("""
                schema: automatrpa/flow/v1
                id: demo_web
                params:
                  url: { type: string, required: true }
                steps:
                  - id: read
                    uses: std.web.page_title@1.0.0
                    with: { url: "${{ params.url }}" }
                outputs:
                  title: ${{ steps.read.outputs.title }}
                """, ["--param", $"url={site.Url}/page"], "page read"),
        };

        using var events = await EventLines.OpenAsync(api, ct);
        var runs = new Dictionary<string, string>();
        foreach (var (key, (flow, parameters, _)) in flows)
        {
            var file = Path.Combine(root, key + ".flow.yaml");
            await File.WriteAllTextAsync(file, flow.ReplaceLineEndings("\n"), ct);
            var published = Domain(null, "flow", "publish", file, "--folder", folder, "--environment", "development");
            Assert.True(published.Code == 0, $"publish {key}: {published.Output}\n{published.Error}");
            var triggered = Domain(null, ["run", "trigger", "--flow", key, "--environment", "development", .. parameters]);
            Assert.True(triggered.Code == 0, $"trigger {key}: {triggered.Output}\n{triggered.Error}");
            runs[key] = triggered.Output.Split(' ')[1];
        }

        foreach (var (key, run) in runs)
        {
            var shown = WaitFor<string>(() => Domain(null, "run", "show", run) is { Code: 0 } s && (s.Output.Contains("state: succeeded", StringComparison.Ordinal)
                || s.Output.Contains("state: failed", StringComparison.Ordinal)) ? s.Output : null, seconds: 240);
            var logs = await AttemptLogs(api, run, ct);
            Assert.True(shown?.Contains("state: succeeded", StringComparison.Ordinal) == true,
                $"{key}: {shown ?? "no final state"}\nlogs:\n{logs}\nstep runs:\n{await api.GetStringAsync($"runs/{run}/step-runs", ct)}\nagent log:\n{ReadShared(Path.Combine(root, "agent state", "logs", "agent.log"))}\ncore log:\n{ReadShared(Path.Combine(root, "core data", "logs", "core.log"))}");
            Assert.Contains(flows[key].Log, logs, StringComparison.Ordinal);
            // The state reached the event stream (CA-023.2), the source of the live view (CA-015.1).
            Assert.True(events.Seen($"\"id\":\"{run}\"", "\"to\":\"succeeded\""), $"{key}: no run.state succeeded on the event stream");
        }

        // The web UI on the same origin, with a fresh nonce in the page and the policy (CA-016.4).
        using var page = await api.GetAsync(new Uri(stored.Server, "/runs"), ct);
        Assert.Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
        var policy = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("script-src 'self';", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("__CSP_NONCE__", await page.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
    }

    private static StringContent Json(System.Text.Json.Nodes.JsonObject body) => new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    /// <summary>A command of the core's local channel on the pipe the installed core serves until it restarts.</summary>
    private static (int Code, string Output, string Error) CoreAdmin(string? input, params string[] args) =>
        Domain(input, [.. args, "--admin-pipe", AdminPipe.Name("setup")]);

    private static (int Code, string Output, string Error) Domain(string? input, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = CliHost::AutomatRpa.Cli.Program.Run(args, input is null ? new StringReader(string.Empty) : new StringReader(input), output, error);
        return (code, output.ToString(), error.ToString());
    }

    private static async Task<string> AttemptLogs(HttpClient api, string run, CancellationToken ct)
    {
        var text = new System.Text.StringBuilder();
        var steps = System.Text.Json.Nodes.JsonNode.Parse(await api.GetStringAsync($"runs/{run}/step-runs", ct))!;
        foreach (var step in steps["items"]!.AsArray())
        {
            foreach (var attempt in step!["attempts"]?.AsArray() ?? [])
            {
                var logs = System.Text.Json.Nodes.JsonNode.Parse(await api.GetStringAsync($"attempts/{attempt!["id"]}/logs?limit=200", ct))!;
                foreach (var line in logs["items"]!.AsArray())
                {
                    text.AppendLine((string?)line!["message"]);
                }
            }
        }

        return text.ToString();
    }

    /// <summary>The lines of <c>GET /events</c>, read in the background.</summary>
    private sealed class EventLines : IDisposable
    {
        private readonly List<string> lines = [];
        private readonly CancellationTokenSource stop = new();
        private HttpResponseMessage? response;

        public static async Task<EventLines> OpenAsync(HttpClient api, CancellationToken ct)
        {
            var events = new EventLines();
            var request = new HttpRequestMessage(HttpMethod.Get, "events");
            request.Headers.Accept.ParseAdd("text/event-stream");
            events.response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            events.response.EnsureSuccessStatusCode();
            var stream = await events.response.Content.ReadAsStreamAsync(ct);
            _ = Task.Run(async () =>
            {
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(events.stop.Token) is { } line)
                {
                    lock (events.lines)
                    {
                        events.lines.Add(line);
                    }
                }
            }, CancellationToken.None);
            return events;
        }

        public bool Seen(params string[] parts)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < until)
            {
                lock (lines)
                {
                    if (lines.Any(l => parts.All(p => l.Contains(p, StringComparison.Ordinal))))
                    {
                        return true;
                    }
                }

                Thread.Sleep(200);
            }

            return false;
        }

        public void Dispose()
        {
            stop.Cancel();
            response?.Dispose();
            stop.Dispose();
        }
    }

    /// <summary>The local site of the API and web scenarios: a JSON document and a page with a title.</summary>
    private sealed class DemoSite : IAsyncDisposable
    {
        private readonly Microsoft.AspNetCore.Builder.WebApplication app;

        private DemoSite(Microsoft.AspNetCore.Builder.WebApplication app) => this.app = app;

        public string Url => app.Urls.First().TrimEnd('/');

        public static async Task<DemoSite> StartAsync(CancellationToken ct)
        {
            var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.MapGet("/rates", () => Microsoft.AspNetCore.Http.Results.Json(new { currency = "BRL", rate = 5.25 }));
            app.MapGet("/page", () => Microsoft.AspNetCore.Http.Results.Content("<!doctype html><title>AutomatRPA demo page</title><p>fake content</p>", "text/html"));
            await app.StartAsync(ct);
            return new DemoSite(app);
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    private static (int Code, string Output, string Error) Cli2(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = CliHost::AutomatRpa.Cli.AgentAdminCommands.TryRun(args, output, error) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    private static string? ReadShared(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return new StreamReader(stream).ReadToEnd();
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static T? WaitFor<T>(Func<T?> probe, int seconds = 60)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            if (probe() is { } value)
            {
                return value;
            }

            if (DateTime.UtcNow > until)
            {
                return default;
            }

            Thread.Sleep(250);
        }
    }
}
