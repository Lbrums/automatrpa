extern alias CliHost;
extern alias CoreHost;

using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Catalog.Libraries;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using CoreHost::AutomatRpa.Core.Host.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AdminCommands = CliHost::AutomatRpa.Cli.AdminCommands;
using Cli = CliHost::AutomatRpa.Cli.Program;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The catalog commands of the CLI (RF-024, DEC-23) against the real administration channel of the core
/// over its Linux development transport, with a real platform database: only the local channel changes the
/// catalog and only for an administrator (CA-024.1), local packages need no network (CA-024.5), a package index
/// whose hash differs is refused (CA-024.4), the closure is complete (CA-024.7) and every change is audited
/// (CA-024.6). Packages are fake wheels written at test time.</summary>
public sealed class CliCatalogTests : IAsyncDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("arp-cli-catalog-").FullName;
    private readonly SqliteConnection connection;
    private readonly AuditTrail trail;
    private readonly LibraryCatalog catalog;
    private WebApplication? host;
    private WebApplication? index;

    public CliCatalogTests()
    {
        var database = Path.Combine(directory, "platform.db");
        new Migrator(TimeProvider.System).Migrate(database, PlatformMigrations.All);
        connection = PlatformDatabase.Open(database);
        trail = new AuditTrail(connection, TimeProvider.System);
        catalog = new LibraryCatalog(connection, Path.Combine(directory, "data"), trail, TimeProvider.System);
    }

    private string Socket => Path.Combine(directory, "admin", "admin.sock");

    public async ValueTask DisposeAsync()
    {
        if (host is not null)
        {
            await host.DisposeAsync();
        }

        if (index is not null)
        {
            await index.DisposeAsync();
        }

        connection.Dispose();
        SqliteConnection.ClearAllPools();
        // No audit record holds a secret (CA-020.3).
        var leaks = AuditSecretScan.Under(directory);
        Directory.Delete(directory, recursive: true);
        Assert.Empty(leaks);
    }

    private async Task Start(bool allowed = true)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the Unix socket is the Linux development transport; the named pipe has its own tests on Windows Server");
        host = await AdminChannelHost.StartUnixSocketAsync(Socket, new LocalAdminContext("1.2.3-test", null) { Catalog = catalog }, connection, trail,
            new FixedCallers(new AdminCaller("FAKE\\admin", "S-1-5-21-1-2-3-500", "interactive", 77, 1, allowed, allowed, false, false)),
            TestContext.Current.CancellationToken);
    }

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = Cli.Run([.. args, "--admin-socket", Socket], output, error);
        return (code, output.ToString(), error.ToString());
    }

    private string Wheel(string name, string version, params string[] requires)
    {
        var dist = name.Replace('-', '_') + "-" + version;
        var metadata = new StringBuilder($"Metadata-Version: 2.1\nName: {name}\nVersion: {version}\nLicense: MIT\n");
        foreach (var requirement in requires)
        {
            metadata.Append("Requires-Dist: ").Append(requirement).Append('\n');
        }

        var file = Path.Combine(directory, $"{dist}-py3-none-any.whl");
        using (var archive = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry($"{dist}.dist-info/METADATA").Open()))
            {
                writer.Write(metadata.ToString());
            }

            using (var writer = new StreamWriter(archive.CreateEntry($"{name.Replace('-', '_')}/__init__.py").Open()))
            {
                writer.Write("VERSION = '" + version + "'\n");
            }
        }

        return file;
    }

    private List<(string Action, string Result, string Label)> Audit()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT action, result, actor_label FROM audit_events ORDER BY id;";
        using var rows = command.ExecuteReader();
        var list = new List<(string, string, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        }

        return list;
    }

    [Fact]
    public async Task CA_024_1_changing_the_catalog_without_local_privilege_on_the_server_is_refused()
    {
        await Start(allowed: false);

        var (code, _, error) = Run("catalog", "add", Wheel("fake-idna", "3.7"));

        Assert.Equal(AdminCommands.NoPermission, code);
        Assert.NotEmpty(error);
        Assert.Empty(catalog.Entries());
        Assert.Contains(("admin.approve_catalog_packages", "denied", "FAKE\\admin"), Audit());
    }

    [Fact]
    public async Task CA_024_5_local_packages_are_homologated_with_their_closure_on_a_server_without_internet()
    {
        await Start();

        var (code, output, error) = Run("catalog", "add", Wheel("fake-http", "2.31.0", "fake-idna>=2.5"), Wheel("fake-idna", "3.7"));

        Assert.True(code == Cli.Ok, error);
        Assert.Contains("2 catalog entries in force", output, StringComparison.Ordinal);
        Assert.Equal(["fake-http", "fake-idna"], catalog.Entries().Select(e => e.Name));
        Assert.All(catalog.Entries(), e => Assert.Equal("local_package", e.SourceKind));
        var listed = Run("catalog", "list");
        Assert.Contains("library fake-idna 3.7 sha256:", listed.Out, StringComparison.Ordinal);
        Assert.Contains("by FAKE\\admin", listed.Out, StringComparison.Ordinal);
        Assert.Contains("\"name\": \"fake-http\"", Run("catalog", "list", "--format", "json").Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CA_024_7_a_library_without_its_dependencies_is_refused_with_what_is_missing()
    {
        await Start();

        var (code, _, error) = Run("catalog", "add", Wheel("fake-http", "2.31.0", "fake-idna>=2.5"));

        Assert.Equal(AdminCommands.Failed, code);
        Assert.Contains("fake-idna>=2.5 (required by fake-http 2.31.0)", error, StringComparison.Ordinal);
        Assert.Empty(catalog.Entries());
    }

    [Fact]
    public async Task CA_024_6_catalog_changes_from_the_cli_are_audited_with_the_operating_system_user()
    {
        await Start();
        Assert.Equal(Cli.Ok, Run("catalog", "add", Wheel("fake-idna", "3.7")).Code);
        var archive = Path.Combine(directory, "python-3.12.8-embed-amd64.zip");
        File.WriteAllBytes(archive, [0x50, 0x4B, 0x05, 0x06, .. new byte[18]]);
        Assert.Equal(Cli.Ok, Run("catalog", "add-interpreter", "--version", "3.12.8", "--license", "PSF-2.0", archive).Code);
        var browser = Path.Combine(directory, "chromium-131.zip");
        File.WriteAllBytes(browser, [0x50, 0x4B, 0x05, 0x06, .. new byte[18], 1]);
        Assert.Equal(Cli.Ok, Run("catalog", "add-browser", "--name", "chromium", "--version", "131.0.6778.33", "--license", "BSD-3-Clause", browser).Code);

        var removed = Run("catalog", "remove", "library", "fake-idna", "3.7");

        Assert.Equal(Cli.Ok, removed.Code);
        Assert.Equal(["python", "browser"], catalog.Entries().Select(e => e.Kind).OrderByDescending(k => k));
        var audit = Audit();
        Assert.Equal(3, audit.Count(a => a == ("catalog.add", "allowed", "FAKE\\admin")));
        Assert.Contains(("catalog.remove", "allowed", "FAKE\\admin"), audit);
        Assert.Contains(("admin.remove_catalog_entry", "allowed", "FAKE\\admin"), audit);
        Assert.Equal(AdminCommands.Failed, Run("catalog", "remove", "library", "fake-idna", "3.7").Code);
    }

    [Fact]
    public async Task CA_024_4_a_package_from_an_index_whose_hash_differs_from_the_announced_one_is_refused()
    {
        await Start();
        var good = Wheel("fake-idna", "3.7");
        var bytes = await File.ReadAllBytesAsync(good, TestContext.Current.CancellationToken);
        var address = await StartIndex(bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));

        var (code, output, error) = Run("catalog", "add", "--index", address, "fake_idna==3.7");

        Assert.True(code == Cli.Ok, error);
        Assert.Contains("from repository", output, StringComparison.Ordinal);
        var entry = Assert.Single(catalog.Entries());
        Assert.Equal(("repository", Convert.ToHexStringLower(SHA256.HashData(bytes))), (entry.SourceKind, entry.Sha256));

        await index!.DisposeAsync();
        address = await StartIndex(Wheels("fake-certs", "2024.2.2"), new string('0', 64), project: "fake-certs");
        var refused = Run("catalog", "add", "--index", address, "fake-certs==2024.2.2");
        Assert.Equal(AdminCommands.Failed, refused.Code);
        Assert.Contains("not the announced", refused.Err, StringComparison.Ordinal);
        Assert.Single(catalog.Entries());
    }

    [Fact]
    public async Task RF_024_an_index_without_tls_or_without_the_version_is_refused()
    {
        await Start();

        Assert.Equal(Cli.Usage, Run("catalog", "add", "--index", "http://pypi.example.invalid/simple/", "fake-idna==3.7").Code);
        var address = await StartIndex(Wheels("fake-idna", "3.7"), new string('0', 64));
        Assert.Equal(AdminCommands.Failed, Run("catalog", "add", "--index", address, "fake-idna==9.9").Code);
        Assert.Equal(Cli.Usage, Run("catalog", "add", "--index", address, "fake-idna").Code);
        Assert.Equal(Cli.NoInput, Run("catalog", "add", Path.Combine(directory, "absent.whl")).Code);
        Assert.Equal(Cli.Usage, Run("catalog", "add-browser", "--name", "chromium", "x.zip").Code);
        Assert.Equal(Cli.Usage, Run("catalog", "frobnicate").Code);
        Assert.Empty(catalog.Entries());
    }

    [Fact]
    public async Task RF_024_the_vulnerability_base_is_imported_and_the_list_warns_about_affected_entries()
    {
        await Start();
        Assert.Equal(Cli.Ok, Run("catalog", "add", Wheel("fake-idna", "3.7")).Code);
        var single = Path.Combine(directory, "FAKE-1.json");
        await File.WriteAllTextAsync(single, """{"id":"FAKE-1","summary":"fake\nissue","database_specific":{"severity":"HIGH"},"affected":[{"package":{"ecosystem":"PyPI","name":"fake-idna"},"versions":["3.7"]}]}""", TestContext.Current.CancellationToken);
        var export = Path.Combine(directory, "osv.zip");
        using (var archive = ZipFile.Open(export, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("FAKE-2.json").Open());
            writer.Write("""{"id":"FAKE-2","affected":[{"package":{"ecosystem":"PyPI","name":"other"},"versions":["1.0"]}]}""");
        }

        var (code, output, error) = Run("catalog", "vulnerabilities", "import", single, export);

        Assert.True(code == Cli.Ok, error);
        Assert.Contains("2 advisories read, 1 new matches", output, StringComparison.Ordinal);
        Assert.Contains("WARNING vulnerability FAKE-1 (HIGH): fake issue", Run("catalog", "list").Out, StringComparison.Ordinal);
        Assert.Equal(Cli.NoInput, Run("catalog", "vulnerabilities", "import", Path.Combine(directory, "absent.json")).Code);
        await File.WriteAllTextAsync(single, "not json", TestContext.Current.CancellationToken);
        Assert.Equal(AdminCommands.Failed, Run("catalog", "vulnerabilities", "import", single).Code);
    }

    private byte[] Wheels(string name, string version) => File.ReadAllBytes(Wheel(name, version));

    /// <summary>A PEP 691 simple index on the loopback address, serving one wheel with the hash it announces.</summary>
    private async Task<string> StartIndex(byte[] wheel, string announced, string project = "fake-idna")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        index = builder.Build();
        var file = project.Replace('-', '_') + "-" + (project == "fake-idna" ? "3.7" : "2024.2.2") + "-py3-none-any.whl";
        index.MapGet($"/simple/{project}/", () => Results.Text(
            $$$"""{"meta":{"api-version":"1.1"},"name":"{{{project}}}","files":[{"filename":"{{{file}}}","url":"../../files/{{{file}}}","hashes":{"sha256":"{{{announced}}}"}},{"filename":"{{{project}}}-0.1.tar.gz","url":"x","hashes":{"sha256":"00"}}]}""",
            "application/vnd.pypi.simple.v1+json"));
        index.MapGet($"/files/{file}", () => Results.Bytes(wheel, "application/octet-stream"));
        await index.StartAsync(TestContext.Current.CancellationToken);
        var address = index.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return address + "/simple/";
    }

    private sealed class FixedCallers(AdminCaller caller) : IAdminCallerSource
    {
        public AdminCaller? Read(HttpContext context) => caller;
    }
}
