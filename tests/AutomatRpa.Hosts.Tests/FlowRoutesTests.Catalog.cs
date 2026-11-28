extern alias CoreHost;

using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Catalog.Libraries;
using AutomatRpa.Core.Persistence;
using CoreHost::AutomatRpa.Core.Host.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The catalog, read only, and the step type routes (RF-024, RF-004; API specification, section 4.3):
/// no route of the public API changes the catalog (CA-024.1), a step type whose dependencies the catalog lacks
/// is refused with what is missing (CA-024.2), publication exists only in development (CA-005.4) and the
/// developer exports the catalog to reproduce the environment (RF-024).</summary>
public sealed partial class FlowRoutesTests
{
    private static readonly int[] JsonArrayOfOne = [1];
    private static readonly AuditActor CatalogAdmin = new("os_user", "S-1-5-21-0-0-0-500", @"FAKE\admin", "cli");

    private static byte[] StepTypeZip(string name, string version, params (string Name, string Version)[] dependencies)
    {
        var manifest = new JsonObject
        {
            ["manifest_version"] = 1,
            ["name"] = name,
            ["version"] = version,
            ["contract_version"] = 1,
            ["runtime"] = new JsonObject { ["language"] = "python", ["version"] = "3.12" },
            ["entry_point"] = new JsonObject { ["path"] = "main.py" },
            ["dependencies"] = new JsonArray([.. dependencies.Select(d => (JsonNode)new JsonObject { ["name"] = d.Name, ["version"] = d.Version })]),
        };
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in new[] { ("manifest.json", manifest.ToJsonString()), ("main.py", "print('fake step')\n"), ("lib/helper.py", "X = 1\n") })
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(text);
            }
        }

        return memory.ToArray();
    }

    private static async Task<Reply> SendZip(Caller caller, string path, byte[] zip)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(zip) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
        request.Headers.Add(PublicApi.CsrfHeader, caller.Csrf);
        var response = await caller.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, text.TrimStart().StartsWith('{') ? JsonNode.Parse(text)!.AsObject() : null, text, response);
    }

    private void CatalogWheel(string name, string version)
    {
        var dist = name.Replace('-', '_') + "-" + version;
        var file = Path.Combine(directory, dist + "-py3-none-any.whl");
        using (var archive = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry($"{dist}.dist-info/METADATA").Open());
            writer.Write($"Metadata-Version: 2.1\nName: {name}\nVersion: {version}\nLicense: MIT\n");
        }

        core!.Libraries.Approve([new CatalogPackage("library", Path.GetFileName(file), file, "local_package", Path.GetFileName(file))], CatalogAdmin);
    }

    [Fact]
    public async Task CA_017_1_every_catalog_and_step_type_operation_of_the_specification_is_served_with_its_permission()
    {
        await Start();
        var specified = RunRoutesTests.Operations().Where(o => o.Tags.Contains("Catalog"))
            .ToDictionary(o => $"{o.Method} {o.Path.Replace("{path}", "{*path}", StringComparison.Ordinal)}", o => o.Permission, StringComparer.Ordinal);

        var app = WebApplication.CreateSlimBuilder().Build();
        using var connection = PlatformDatabase.Open(core!.DatabasePath);
        CatalogRoutes.Map(app.MapGroup(string.Empty), new CatalogRouteServices(connection, core.Setup.Current, Data, TimeProvider.System));
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Where(e => !e.RoutePattern.RawText!.StartsWith("/catalog/{**", StringComparison.Ordinal) && e.RoutePattern.RawText != "/catalog")
            .Select(e => $"{e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}").Order(StringComparer.Ordinal).ToList();
        await app.DisposeAsync();

        Assert.Equal(specified.Keys.Order(StringComparer.Ordinal), mapped);
        Assert.Equal(specified.OrderBy(p => p.Key, StringComparer.Ordinal), CatalogRoutes.Permissions.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task CA_024_1_changing_the_catalog_through_the_api_is_refused_and_audited()
    {
        await Start();
        CatalogWheel("fake-idna", "3.7");
        var admin = await As("administrator");
        var id = core!.Libraries.Entries().Single().Id;

        foreach (var (method, path) in new[] { (HttpMethod.Post, "catalog/entries"), (HttpMethod.Put, $"catalog/entries/{id}"), (HttpMethod.Delete, $"catalog/entries/{id}"), (HttpMethod.Patch, $"catalog/entries/{id}"), (HttpMethod.Post, "catalog") })
        {
            var refused = await Send(admin, method, path, new { name = "fake-evil", version = "6.6.6" });
            Assert.Equal(HttpStatusCode.MethodNotAllowed, refused.Status);
            Assert.Equal("catalog.local_only", (string?)refused.Body!["code"]);
        }

        Assert.Single(core.Libraries.Entries());
        Assert.Equal(5, Audit("authorization.denied").Count(a => a.Actor == "administrator"));
    }

    [Theory]
    [InlineData("administrator", true)]
    [InlineData("developer", true)]
    [InlineData("approver", true)]
    [InlineData("operator", false)]
    [InlineData("reader", false)]
    [InlineData("auditor", false)]
    public async Task RF_024_developers_read_and_export_the_catalog_read_only(string role, bool allowed)
    {
        await Start();
        CatalogWheel("fake-idna", "3.7");
        var caller = await As(role);

        var list = await Send(caller, HttpMethod.Get, "catalog/entries");
        var export = await Send(caller, HttpMethod.Get, "catalog/export");

        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, list.Status);
        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, export.Status);
        if (allowed)
        {
            var entry = list.Body!["items"]!.AsArray().Single()!;
            Assert.Equal(("library", "fake-idna", "3.7", @"FAKE\admin"), ((string?)entry["kind"], (string?)entry["name"], (string?)entry["version"], (string?)entry["approvedBy"]));
            Assert.Contains($"fake-idna==3.7 --hash=sha256:{(string?)entry["sha256"]}", export.Text, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.OK, (await Send(caller, HttpMethod.Get, $"catalog/entries/{(string?)entry["id"]}")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await Send(caller, HttpMethod.Get, "catalog/entries/nothing")).Status);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(caller, HttpMethod.Get, "catalog/entries?kind=plugin")).Status);
            Assert.Empty((await Send(caller, HttpMethod.Get, "catalog/entries?kind=browser")).Body!["items"]!.AsArray());
        }
    }

    [Fact]
    public async Task CA_024_2_publishing_a_step_type_with_a_dependency_outside_the_catalog_through_the_api_lists_the_missing_ones()
    {
        await Start();
        CatalogWheel("fake-idna", "3.7");
        var developer = await As("developer");

        var refused = await SendZip(developer, "step-types?environment=development", StepTypeZip("fake.http.call", "1.0.0", ("fake-idna", "3.7"), ("fake-http", "2.31.0")));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.Status);
        Assert.Equal("catalog.dependency_missing", (string?)refused.Body!["code"]);
        Assert.Equal(["fake-http==2.31.0"], refused.Body["errors"]!.AsArray().Select(e => (string)e!["message"]!));
        var validated = await Send(developer, HttpMethod.Post, "step-types/validate?environment=development",
            JsonNode.Parse(Encoding.UTF8.GetString(ReadEntry(StepTypeZip("fake.http.call", "1.0.0", ("fake-http", "2.31.0")), "manifest.json"))));
        Assert.Equal((false, "fake-http==2.31.0"), ((bool)validated.Body!["valid"]!, (string)validated.Body["missing"]![0]!));

        CatalogWheel("fake-http", "2.31.0");
        var published = await SendZip(developer, "step-types?environment=development", StepTypeZip("fake.http.call", "1.0.0", ("fake-idna", "3.7"), ("fake-http", "2.31.0")));

        Assert.Equal(HttpStatusCode.Created, published.Status);
        Assert.Equal(["lib/helper.py", "main.py"], published.Body!["files"]!.AsArray().Select(f => (string)f!["path"]!));
        Assert.Contains(Audit("step_type.publish"), a => a.Actor == "developer");
        // The libraries it uses can no longer be removed.
        Assert.Throws<CatalogRefusedException>(() => core!.Libraries.Remove("library", "fake-http", "2.31.0", CatalogAdmin));
    }

    [Fact]
    public async Task CA_005_4_a_step_type_is_published_only_in_development()
    {
        await Start();
        var developer = await As("developer");
        var admin = await As("administrator");

        foreach (var caller in new[] { developer, admin })
        {
            var refused = await SendZip(caller, "step-types?environment=production", StepTypeZip("fake.local.step", "1.0.0"));
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        }

        Assert.Equal(HttpStatusCode.Created, (await SendZip(developer, "step-types?environment=development", StepTypeZip("fake.local.step", "1.0.0"))).Status);
        Assert.Contains(Audit("authorization.denied"), a => a.Actor == "developer");
    }

    [Fact]
    public async Task RF_004_step_types_and_their_immutable_versions_are_read_with_their_files()
    {
        await Start();
        var developer = await As("developer");
        var first = await SendZip(developer, "step-types?environment=development", StepTypeZip("fake.read.step", "1.0.0"));
        var typeId = (string)first.Body!["stepTypeId"]!;

        var second = await SendZip(developer, $"step-types/{typeId}/versions", StepTypeZip("fake.read.step", "1.1.0"));
        Assert.Equal(HttpStatusCode.Created, second.Status);
        var same = await SendZip(developer, $"step-types/{typeId}/versions", StepTypeZip("fake.read.step", "1.1.0"));
        Assert.Equal(HttpStatusCode.Created, same.Status);
        Assert.Equal((string?)second.Body!["id"], (string?)same.Body!["id"]);
        var other = StepTypeZip("fake.read.step", "1.1.0", ("fake-absent", "1.0"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendZip(developer, $"step-types/{typeId}/versions", other)).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendZip(developer, $"step-types/{typeId}/versions", StepTypeZip("fake.other.step", "1.2.0"))).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await SendZip(developer, "step-types?environment=development", StepTypeZip("fake.read.step", "2.0.0"))).Status);

        // definition.read, without ide.use: the approver reads; the reader (history only) does not.
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(await As("reader"), HttpMethod.Get, "step-types?environment=development")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(await As("reader"), HttpMethod.Get, $"step-types/{typeId}")).Status);
        var reader = await As("approver");
        var listed = await Send(reader, HttpMethod.Get, "step-types?environment=development");
        Assert.Contains(listed.Body!["items"]!.AsArray(), t => (string?)t!["name"] == "fake.read.step");
        var type = await Send(reader, HttpMethod.Get, $"step-types/{typeId}");
        Assert.Equal(["1.0.0", "1.1.0"], type.Body!["versions"]!.AsArray().Select(v => (string)v!["version"]!));
        Assert.Equal(2, (await Send(reader, HttpMethod.Get, $"step-types/{typeId}/versions")).Body!["items"]!.AsArray().Count);
        var versionId = (string)second.Body["id"]!;
        var version = await Send(reader, HttpMethod.Get, $"step-type-versions/{versionId}");
        Assert.Equal("fake.read.step", (string?)version.Body!["manifest"]!["name"]);
        Assert.Equal(2, (await Send(reader, HttpMethod.Get, $"step-type-versions/{versionId}/files")).Body!["items"]!.AsArray().Count);
        var file = await Send(reader, HttpMethod.Get, $"step-type-versions/{versionId}/files/lib/helper.py");
        Assert.Equal(("X = 1\n", "application/octet-stream"), (file.Text, file.Response.Content.Headers.ContentType?.MediaType));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(reader, HttpMethod.Get, $"step-type-versions/{versionId}/files/absent.py")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(reader, HttpMethod.Get, "step-type-versions/nothing")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(reader, HttpMethod.Get, "step-types/nothing")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(reader, HttpMethod.Get, "step-types/nothing/versions")).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(reader, HttpMethod.Get, "step-types")).Status);
    }

    [Fact]
    public async Task RF_004_a_step_type_package_that_is_not_a_valid_zip_with_a_manifest_is_refused()
    {
        await Start();
        var developer = await As("developer");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendZip(developer, "step-types?environment=development", "not a zip"u8.ToArray())).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendZip(developer, "step-types?environment=development", Zip(("main.py", "x")))).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendZip(developer, "step-types?environment=development", Zip(("manifest.json", "{}"), ("main.py", "x")))).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendZip(developer, "step-types?environment=development", Zip(("manifest.json", "[1]"), ("main.py", "x")))).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendZip(developer, "step-types?environment=development", Zip(("manifest.json", "{}"), ("../evil.py", "x")))).Status);
        using var request = new HttpRequestMessage(HttpMethod.Post, "step-types?environment=development") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Add(PublicApi.CsrfHeader, developer.Csrf);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await developer.Client.SendAsync(request, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(developer, HttpMethod.Post, "step-types/validate?environment=development", JsonArrayOfOne)).Status);
        var invalid = await Send(developer, HttpMethod.Post, "step-types/validate?environment=development", new { name = "x" });
        Assert.False((bool)invalid.Body!["valid"]!);
        Assert.NotEmpty(invalid.Body["errors"]!.AsArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(await As("reader"), HttpMethod.Post, "step-types/validate?environment=development", new { name = "x" })).Status);
    }

    private static byte[] Zip(params (string Path, string Text)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in entries)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(text);
            }
        }

        return memory.ToArray();
    }

    private static byte[] ReadEntry(byte[] zip, string path)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        using var stream = archive.GetEntry(path)!.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}

/// <summary>The standard SQL steps on external databases (RF-014, DEC-40, DEC-133) take their drivers from the
/// homologated catalog: the core publishes them only once an administrator has added the drivers (CA-024.2).</summary>
public sealed partial class FlowRoutesTests
{
    [Fact]
    public async Task CA_024_2_a_standard_sql_step_waits_for_its_drivers_in_the_catalog()
    {
        await Start();
        var root = Directory.CreateDirectory(Path.Combine(directory, "initial-catalog")).FullName;
        foreach (var name in new[] { "std.sql.postgresql", "std.sql.sqlserver" })
        {
            var target = Directory.CreateDirectory(Path.Combine(root, name, "1.0.0")).FullName;
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Repository, "catalog", name, "1.0.0")))
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }
        }

        var log = new List<string>();
        Assert.Empty(CoreHost::AutomatRpa.Core.Host.InitialCatalog.Publish(root, core!.StepTypes!, [development], log.Add));
        Assert.Contains(log, l => l.Contains("std.sql.postgresql@1.0.0 is not published: the catalog lacks pg8000==1.31.6", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("std.sql.sqlserver@1.0.0 is not published: the catalog lacks python-tds==1.17.1, pyopenssl==26.4.0", StringComparison.Ordinal));

        CatalogWheel("pg8000", "1.31.6");

        Assert.Equal(["std.sql.postgresql@1.0.0"], CoreHost::AutomatRpa.Core.Host.InitialCatalog.Publish(root, core.StepTypes!, [development], log.Add));
        Assert.NotNull(core.StepTypes!.Listing(development, "std.sql.postgresql", "1.0.0"));
    }
}
