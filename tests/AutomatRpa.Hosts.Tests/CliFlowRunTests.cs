extern alias CliHost;

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using DomainCommands = CliHost::AutomatRpa.Cli.DomainCommands;
using FlowRunCommands = CliHost::AutomatRpa.Cli.FlowRunCommands;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The flow and run commands of the CLI (RF-018 domain operations, RF-017; CA-017.2; CA-001.3): what each
/// sends to the public API with the stored person token and how it shows the answer, against a recording fake of
/// the API over TLS with a pinned key. The routes themselves are tested on the core's host.</summary>
public sealed class CliFlowRunTests : IAsyncDisposable
{
    private const string FlowId = "0199a000-0000-7000-8000-000000000001";
    private const string FolderId = "0199a000-0000-7000-8000-0000000000f0";
    private const string RunId = "0199a000-0000-7000-8000-0000000000a1";

    private readonly string directory = Directory.CreateTempSubdirectory("arp-cli-flow-").FullName;
    private readonly List<(string Method, string Path, string? Key, string Body, string? Authorization)> requests = [];
    private WebApplication? api;

    private string Profile => Path.Combine(directory, "profile");

    public async ValueTask DisposeAsync()
    {
        if (api is not null)
        {
            await api.DisposeAsync();
        }

        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    private static readonly JsonObject Run = new()
    {
        ["id"] = RunId,
        ["environment"] = "production",
        ["flow"] = new JsonObject { ["id"] = FlowId, ["key"] = "invoices" },
        ["flowVersion"] = new JsonObject { ["id"] = FlowId, ["number"] = 3 },
        ["state"] = "queued",
        ["priority"] = "normal",
        ["triggerKind"] = "api",
        ["triggeredBy"] = "root.admin",
        ["requestedAt"] = "2026-11-18T00:00:00Z",
        ["queue"] = new JsonObject { ["position"] = 2, ["reason"] = "global_limit" },
        ["version"] = 1,
    };

    private async Task Start(Func<HttpContext, string, IResult> answer)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        api = builder.Build();
        api.Map("/api/v1/{**path}", async (HttpContext http) =>
        {
            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var path = http.Request.Path.Value![("/api/v1/".Length)..] + http.Request.QueryString.Value;
            lock (requests)
            {
                requests.Add((http.Request.Method, path, http.Request.Headers["Idempotency-Key"].FirstOrDefault(), body, http.Request.Headers.Authorization.FirstOrDefault()));
            }

            return answer(http, path);
        });
        await api.StartAsync(TestContext.Current.CancellationToken);
        var address = new Uri(api.Urls.First());
        var login = new JsonObject
        {
            ["server"] = $"https://localhost:{address.Port}/",
            ["pin"] = CertificateFingerprints.Of(certificate),
            ["token"] = "arp_0123456789abcdef_fake-token-value-not-a-real-one-0000000000",
            ["tokenId"] = "0123456789abcdef",
            ["expiresAt"] = DateTimeOffset.UtcNow.AddHours(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
        var file = DomainCommands.LoginFile(Profile);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var bytes = Encoding.UTF8.GetBytes(login.ToJsonString());
        await File.WriteAllBytesAsync(file, OperatingSystem.IsWindows() ? AutomatRpa.Platform.Windows.UserProtectedData.Protect(bytes, "automatrpa cli token v1") : bytes,
            TestContext.Current.CancellationToken);
    }

    private (int Code, string Output, string Error) Cli(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = FlowRunCommands.TryRun(args, output, error, Profile) ?? -1;
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task RF_018_flow_publish_creates_a_flow_or_saves_a_version_with_an_idempotency_key_and_the_file_as_lf_text()
    {
        await Start((http, path) => path switch
        {
            "flows" => Results.Json(new JsonObject { ["id"] = FlowId, ["key"] = "invoices", ["environment"] = "production" }, statusCode: 201),
            _ when path.EndsWith("/versions", StringComparison.Ordinal) && http.Request.Headers["Idempotency-Key"] == "repeat-key-0001" =>
                Results.Json(new JsonObject { ["number"] = 2 }, statusCode: 200),
            _ => Results.Json(new JsonObject { ["number"] = 3 }, statusCode: 201),
        });
        var file = Path.Combine(directory, "invoices.flow.yaml");
        await File.WriteAllTextAsync(file, "id: invoices\r\nsteps: []\r\n", TestContext.Current.CancellationToken);

        var created = Cli("flow", "publish", file, "--folder", FolderId, "--environment", "production", "--message", "first");
        var saved = Cli("flow", "publish", file, "--flow", FlowId);
        var same = Cli("flow", "publish", file, "--flow", FlowId, "--idempotency-key", "repeat-key-0001");

        Assert.Equal((0, $"flow invoices created ({FlowId}) in production, version 1"), (created.Code, created.Output.Trim()));
        Assert.Equal("version 3 saved", saved.Output.Trim());
        Assert.Equal("the content equals version 2: nothing was created", same.Output.Trim());
        var body = JsonNode.Parse(requests[0].Body)!;
        Assert.Equal(("id: invoices\nsteps: []\n", FolderId, "production", "first"),
            ((string?)body["content"], (string?)body["folderId"], (string?)body["environment"], (string?)body["message"]));
        Assert.Equal(("POST", $"flows/{FlowId}/versions"), (requests[1].Method, requests[1].Path));
        Assert.All(requests, r => Assert.True(r.Key is { Length: >= 8 }, "every publication carries an Idempotency-Key"));
        Assert.All(requests, r => Assert.StartsWith("Bearer arp_", r.Authorization, StringComparison.Ordinal));
        Assert.NotEqual(requests[0].Key, requests[1].Key);
    }

    [Fact]
    public async Task CA_001_3_a_refused_publication_shows_the_validators_diagnostics()
    {
        await Start((_, _) => Results.Json(new JsonObject
        {
            ["code"] = "validation.failed",
            ["title"] = "The flow is not valid",
            ["diagnostics"] = new JsonArray(new JsonObject { ["line"] = 2, ["column"] = 3, ["code"] = "FLOW-STEP-001", ["message"] = "unknown step type" }),
        }, statusCode: 422, contentType: "application/problem+json"));
        var file = Path.Combine(directory, "bad.flow.yaml");
        await File.WriteAllTextAsync(file, "id: bad\n", TestContext.Current.CancellationToken);

        var (code, _, error) = Cli("flow", "publish", file, "--flow", FlowId);

        Assert.Equal(1, code);
        Assert.Contains("validation.failed", error, StringComparison.Ordinal);
        Assert.Contains("2:3: FLOW-STEP-001 unknown step type", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_017_2_run_trigger_sends_the_key_the_parameters_as_text_and_reports_a_replay()
    {
        await Start((http, _) => http.Request.Headers["Idempotency-Key"] == "same-key-0001"
            ? Results.Json(Run, statusCode: 200)
            : Results.Json(Run, statusCode: 201));

        var first = Cli("run", "trigger", "--flow", "invoices", "--environment", "production", "--param", "month=2026-11", "--param", "note=a=b", "--priority", "high");
        var replay = Cli("run", "trigger", "--flow", "invoices", "--idempotency-key", "same-key-0001");

        Assert.Equal((0, $"run {RunId} queued (invoices v3)"), (first.Code, first.Output.Trim()));
        Assert.EndsWith("already triggered with this key", replay.Output.Trim(), StringComparison.Ordinal);
        var body = JsonNode.Parse(requests[0].Body)!;
        Assert.Equal(("invoices", "production", "2026-11", "a=b", "high"),
            ((string?)body["flow"]!["key"], (string?)body["flow"]!["environment"], (string?)body["parameters"]!["month"], (string?)body["parameters"]!["note"], (string?)body["priority"]));
        Assert.Equal("same-key-0001", requests[1].Key);
    }

    [Fact]
    public async Task RF_015_run_show_and_list_and_flow_list_show_the_state_and_the_queue_position()
    {
        await Start((_, path) => path switch
        {
            var p when p.StartsWith("runs/", StringComparison.Ordinal) => Results.Json(Run),
            var p when p.StartsWith("runs", StringComparison.Ordinal) => Results.Json(new JsonObject { ["items"] = new JsonArray(Run.DeepClone()), ["position"] = "1-1" }),
            _ => Results.Json(new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject { ["id"] = FlowId, ["key"] = "invoices", ["environment"] = "production", ["activeVersion"] = new JsonObject { ["number"] = 3 } }),
            }),
        });

        var show = Cli("run", "show", RunId);
        var list = Cli("run", "list", "--environment", "production", "--state", "queued,running", "--limit", "5");
        var flows = Cli("flow", "list", "--key", "inv");

        Assert.Equal(0, show.Code);
        Assert.Contains("state: queued", show.Output, StringComparison.Ordinal);
        Assert.Contains("queue: position 2, global_limit", show.Output, StringComparison.Ordinal);
        Assert.Contains($"{RunId}\tqueued\tinvoices v3", list.Output, StringComparison.Ordinal);
        Assert.Equal("runs?environment=production&state=queued%2Crunning&limit=5", requests[1].Path);
        Assert.Contains("invoices\tproduction\tactive v3", flows.Output, StringComparison.Ordinal);
        Assert.Equal("flows?q=inv", requests[2].Path);
    }

    [Fact]
    public async Task CA_018_5_every_command_with_structured_output_prints_the_documented_json_with_format_json()
    {
        await Start((_, path) => path switch
        {
            var p when p.StartsWith("runs/", StringComparison.Ordinal) => Results.Json(Run),
            var p when p.StartsWith("runs?", StringComparison.Ordinal) => Results.Json(new JsonObject { ["items"] = new JsonArray(Run.DeepClone()), ["page"] = new JsonObject(), ["position"] = "1-1" }),
            "runs" => Results.Json(Run, statusCode: 201),
            var p when p.StartsWith("flows/", StringComparison.Ordinal) => Results.Json(new JsonObject { ["id"] = "v", ["number"] = 4 }, statusCode: 201),
            "flows" => Results.Json(new JsonObject { ["id"] = FlowId, ["key"] = "invoices", ["environment"] = "production" }, statusCode: 201),
            _ => Results.Json(new JsonObject { ["items"] = new JsonArray(), ["page"] = new JsonObject() }),
        });
        var file = Path.Combine(directory, "invoices.flow.yaml");
        await File.WriteAllTextAsync(file, "id: invoices\n", TestContext.Current.CancellationToken);

        string[][] commands =
        [
            ["run", "show", RunId, "--format", "json"],
            ["run", "list", "--format", "json"],
            ["run", "trigger", "--flow", "invoices", "--format", "json"],
            ["flow", "list", "--format", "json"],
            ["flow", "publish", file, "--flow", FlowId, "--format", "json"],
            ["flow", "publish", file, "--folder", FolderId, "--format", "json"],
        ];
        foreach (var command in commands)
        {
            var (code, output, error) = Cli(command);
            Assert.True(code == 0, $"{string.Join(' ', command)}: {error}");
            // One line of JSON, the API's own answer (documented in openapi.yaml), and nothing else.
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Single(lines);
            Assert.IsType<JsonObject>(JsonNode.Parse(lines[0]));
        }

        Assert.Equal(Run.ToJsonString(), Cli("run", "show", RunId, "--format", "json").Output.Trim());
    }

    [Theory]
    [InlineData("flow", "publish", "x.flow.yaml")]
    [InlineData("flow", "publish", "x.flow.yaml", "--folder", FolderId, "--flow", FlowId)]
    [InlineData("flow", "publish", "x.flow.yaml", "--flow", "not-a-guid")]
    [InlineData("flow", "publish", "x.flow.yaml", "--flow", FlowId, "--environment", "production")]
    [InlineData("run", "trigger", "--environment", "production")]
    [InlineData("run", "show", "not-a-guid")]
    [InlineData("run", "list", "--limit", "many")]
    [InlineData("flow", "list", "--unknown", "x")]
    public async Task RF_018_a_wrong_command_line_sends_nothing(params string[] args)
    {
        await Start((_, _) => Results.Ok());

        Assert.Equal(64, Cli(args).Code);
        Assert.Empty(requests);
    }

    [Fact]
    public void RF_018_without_a_login_the_commands_say_so_and_other_commands_are_not_theirs()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(77, FlowRunCommands.TryRun(["run", "list"], output, error, Profile));
        Assert.Contains("automatrpa login", error.ToString(), StringComparison.Ordinal);
        Assert.Null(FlowRunCommands.TryRun(["whoami"], output, error, Profile));
    }

    [Fact]
    public async Task RF_018_a_refusal_of_the_api_is_reported_with_its_code()
    {
        await Start((_, _) => Results.Json(new JsonObject { ["code"] = "auth.forbidden", ["title"] = "Forbidden" }, statusCode: 403, contentType: "application/problem+json"));

        var (code, _, error) = Cli("run", "show", RunId);

        Assert.Equal(77, code);
        Assert.Contains("the core refused (403) auth.forbidden: Forbidden", error, StringComparison.Ordinal);
    }
}
