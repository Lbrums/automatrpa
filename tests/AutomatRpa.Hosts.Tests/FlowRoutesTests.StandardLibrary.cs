using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The standard step library (RF-014): the HTTP step checks the server's certificate by default
/// (CA-014.2). The step runs as a process through the SDK's documented local command, as an agent runs it; its
/// other behaviors are tested with doubles in the SDK's tests (sdk/python/tests/test_std_steps.py).</summary>
public sealed partial class FlowRoutesTests
{
    [Fact]
    public async Task CA_014_2_an_http_request_to_a_server_with_an_invalid_certificate_fails_unless_explicitly_allowed()
    {
        // A self-signed certificate no trust store holds: what an attacker in the middle, or a misconfigured
        // server, presents.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        await using var server = builder.Build();
        var calls = 0;
        server.MapGet("/rates", () =>
        {
            Interlocked.Increment(ref calls);
            return Results.Json(new { currency = "BRL" });
        });
        await server.StartAsync(TestContext.Current.CancellationToken);
        var url = $"https://localhost:{new Uri(server.Urls.First()).Port}/rates";
        var step = Path.Combine(Repository, "catalog", "std.http.request", "1.0.0");

        var refused = await Sdk("run", step, "--inputs", Inputs("refused", new JsonObject { ["url"] = url }));
        var allowed = await Sdk("run", step, "--inputs", Inputs("allowed", new JsonObject { ["url"] = url, ["insecure_skip_tls_verify"] = true }));

        Assert.Equal(1, refused.Code);
        Assert.Contains("failed (permanent): the server's TLS certificate is not trusted", refused.Error, StringComparison.Ordinal);
        Assert.Equal(1, calls);
        Assert.True(allowed.Code == 0, allowed.Error);
        Assert.Equal("BRL", (string?)JsonNode.Parse(allowed.Output)!["json"]!["currency"]);
        Assert.Equal(200, (int)JsonNode.Parse(allowed.Output)!["status"]!);
        // Turning the check off is explicit and leaves a warning in the log (RF-014).
        Assert.Contains("[warning] TLS certificate verification is off for this request", allowed.Error, StringComparison.Ordinal);
    }

    private string Inputs(string name, JsonObject inputs)
    {
        var path = Path.Combine(directory, name + ".inputs.json");
        File.WriteAllText(path, inputs.ToJsonString());
        return path;
    }
}
