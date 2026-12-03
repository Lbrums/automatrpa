using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Audit;
using AutomatRpa.Core.Catalog.Libraries;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Persistence.Migrations;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Catalog.Tests;

/// <summary>The homologated catalog on a real platform database (RF-024): closure, hashes, offline packages,
/// audit, removal and the vulnerability base. The packages are fake wheels written at test time.</summary>
public sealed class LibraryCatalogTests : IDisposable
{
    private static readonly AuditActor Admin = new("os_user", "S-1-5-21-0-0-0-1001", @"FAKE\admin", "cli");

    private readonly string directory = Directory.CreateTempSubdirectory("arp-catalog-").FullName;
    private readonly SqliteConnection connection;
    private readonly LibraryCatalog catalog;
    private readonly StepTypeStore stepTypes;

    public LibraryCatalogTests()
    {
        var path = Path.Combine(directory, "platform.db");
        new Migrator(TimeProvider.System).Migrate(path, PlatformMigrations.All);
        connection = PlatformDatabase.Open(path);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO environments (id, kind, name) VALUES ('env-dev', 'development', 'dev');";
            command.ExecuteNonQuery();
        }

        var audit = new AuditTrail(connection, TimeProvider.System);
        catalog = new LibraryCatalog(connection, Path.Combine(directory, "data"), audit, TimeProvider.System);
        stepTypes = new StepTypeStore(connection, Path.Combine(directory, "data"), audit, TimeProvider.System, catalog);
    }

    public void Dispose()
    {
        connection.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    private CatalogPackage Wheel(string name, string version, string? license = "MIT", params string[] requires)
    {
        var file = Path.Combine(directory, Wheels.FileName(name, version));
        File.WriteAllBytes(file, Wheels.Wheel(name, version, license, requires));
        return new CatalogPackage("library", Path.GetFileName(file), file, "local_package", Path.GetFileName(file));
    }

    private CatalogPackage Archive(string kind, string name, string version, string content)
    {
        var file = Path.Combine(directory, $"{name}-{version}.zip");
        File.WriteAllBytes(file, Wheels.Zip(("README.txt", content)));
        return new CatalogPackage(kind, Path.GetFileName(file), file, "local_package", Path.GetFileName(file), name, version, "PSF-2.0");
    }

    private List<(string Action, string Detail)> Audit()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT action, detail FROM audit_events WHERE action LIKE 'catalog.%' ORDER BY id;";
        using var rows = command.ExecuteReader();
        var list = new List<(string, string)>();
        while (rows.Read())
        {
            list.Add((rows.GetString(0), rows.GetString(1)));
        }

        return list;
    }

    [Fact]
    public void CA_024_7_homologating_a_library_without_its_transitive_dependencies_is_refused()
    {
        var refused = Assert.Throws<CatalogRefusedException>(() => catalog.Approve([Wheel("fake-http", "2.31.0", "Apache-2.0", "fake-idna<4,>=2.5", "fake-certs>=2017.4.17")], Admin));

        Assert.Equal(["fake-certs>=2017.4.17 (required by fake-http 2.31.0)", "fake-idna<4,>=2.5 (required by fake-http 2.31.0)"], refused.Missing);
        Assert.Empty(catalog.Entries());
        Assert.Empty(Audit());
    }

    [Fact]
    public void CA_024_7_the_same_operation_may_include_the_transitive_dependencies_explicitly()
    {
        var entries = catalog.Approve([Wheel("fake-http", "2.31.0", "Apache-2.0", "fake-idna<4,>=2.5", "fake-certs>=2017.4.17"), Wheel("fake-idna", "3.7"), Wheel("fake-certs", "2024.2.2", "MPL-2.0")], Admin);

        Assert.Equal(["fake-http", "fake-idna", "fake-certs"], entries.Select(e => e.Name));
        var http = catalog.Entries().Single(e => e.Name == "fake-http");
        Assert.Equal(2, http.DependsOn.Count);
        Assert.Equal(entries.Where(e => e.Name != "fake-http").Select(e => e.Id).Order(), http.DependsOn.Order());
    }

    [Fact]
    public void CA_024_7_a_dependency_may_already_be_in_the_catalog_and_must_satisfy_the_specifier()
    {
        catalog.Approve([Wheel("fake-idna", "2.0")], Admin);

        var refused = Assert.Throws<CatalogRefusedException>(() => catalog.Approve([Wheel("fake-http", "2.31.0", "MIT", "fake-idna>=2.5")], Admin));
        Assert.Single(refused.Missing);

        catalog.Approve([Wheel("fake-idna", "3.7")], Admin);
        var entry = catalog.Approve([Wheel("fake-http", "2.31.0", "MIT", "fake-idna>=2.5")], Admin).Single();
        Assert.Equal(catalog.Entries().Single(e => e.Name == "fake-idna" && e.Version == "3.7").Id, entry.DependsOn.Single());
    }

    [Fact]
    public void CA_024_7_dependencies_that_do_not_apply_on_the_windows_agent_or_are_optional_extras_are_not_required()
    {
        var entry = catalog.Approve([Wheel("fake-cli", "1.0", "MIT", "fake-linux-only; sys_platform == 'linux'", "fake-socks; extra == 'socks'", "fake-old; python_version < '3.8'")], Admin).Single();

        Assert.Empty(entry.DependsOn);
    }

    [Fact]
    public void CA_024_7_the_closure_is_checked_for_every_cataloged_interpreter()
    {
        catalog.Approve([Archive("python", "python", "3.10.11", "fake interpreter")], Admin);

        // Needed on Python 3.10 but not on 3.12: with a 3.10 interpreter in the catalog it is required.
        var refused = Assert.Throws<CatalogRefusedException>(() => catalog.Approve([Wheel("fake-cli", "1.0", "MIT", "fake-tomli; python_version < '3.11'")], Admin));
        Assert.StartsWith("fake-tomli", refused.Missing.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void RF_024_an_interpreter_or_browser_archive_with_an_entry_the_agents_refuse_is_refused_when_cataloged()
    {
        // Windows PowerShell's Compress-Archive writes backslashes; the agents expand only forward slashes, so the
        // catalog refuses the archive instead of every dispatch of its steps (finding V-8 of the Windows validation).
        var backslashes = Path.Combine(directory, "chromium-backslash.zip");
        File.WriteAllBytes(backslashes, Wheels.Zip(("chrome-headless-shell-win64\\chrome-headless-shell.exe", "fake browser")));
        var notZip = Path.Combine(directory, "python-not-zip.zip");
        File.WriteAllText(notZip, "not a zip");

        var refused = Assert.Throws<ArgumentException>(() => catalog.Approve([new CatalogPackage("browser", "chromium-backslash.zip", backslashes, "local_package", null, "chromium-headless-shell", "1248.0", "BSD-3-Clause")], Admin));
        Assert.Contains("chrome-headless-shell-win64\\chrome-headless-shell.exe", refused.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => catalog.Approve([new CatalogPackage("python", "python-not-zip.zip", notZip, "local_package", null, "python", "3.12.10", "PSF-2.0")], Admin));
        Assert.Empty(catalog.Entries());
        Assert.Single(catalog.Approve([Archive("browser", "chromium-headless-shell", "1248.0", "fake browser")], Admin));
    }

    [Fact]
    public void RF_024_a_wheel_built_for_another_interpreter_than_the_agents_is_refused()
    {
        // Finding V-7 of the Windows validation: a cffi built for CPython 3.10 installed, then failed to import in the step.
        CatalogPackage Built(string tags)
        {
            var file = Path.Combine(directory, $"fake_native-1.0-{tags}.whl");
            File.WriteAllBytes(file, Wheels.Wheel("fake-native", "1.0", "MIT"));
            return new CatalogPackage("library", Path.GetFileName(file), file, "local_package", Path.GetFileName(file));
        }

        foreach (var tags in new[] { "cp310-cp310-win_amd64", "cp314-cp314t-win_amd64", "pp311-pypy311_pp73-win_amd64", "cp312-cp312-manylinux_2_28_x86_64" })
        {
            var refused = Assert.Throws<CatalogRefusedException>(() => catalog.Approve([Built(tags)], Admin));
            Assert.Equal($"fake_native-1.0-{tags}.whl (CPython 3.12 on Windows x64)", refused.Missing.Single());
            File.Delete(Path.Combine(directory, $"fake_native-1.0-{tags}.whl"));
        }

        Assert.Single(catalog.Approve([Built("cp39-abi3-win_amd64")], Admin));
    }

    [Fact]
    public void CA_024_4_a_package_whose_hash_differs_from_the_announced_one_is_refused()
    {
        var package = Wheel("fake-idna", "3.7") with { SourceKind = "repository", Source = "https://pypi.example.invalid/simple/", ExpectedSha256 = new string('0', 64) };

        var refused = Assert.Throws<CatalogRefusedException>(() => catalog.Approve([package], Admin));
        Assert.Contains("not the announced", refused.Message, StringComparison.Ordinal);
        Assert.Empty(catalog.Entries());
    }

    [Fact]
    public void CA_024_4_a_version_already_cataloged_with_other_bytes_is_refused_and_the_same_bytes_are_kept()
    {
        var first = catalog.Approve([Wheel("fake-idna", "3.7")], Admin).Single();
        Assert.Equal((first.Id, first.Sha256), catalog.Approve([Wheel("fake-idna", "3.7")], Admin).Select(e => (e.Id, e.Sha256)).Single());

        Assert.Throws<CatalogRefusedException>(() => catalog.Approve([Wheel("fake-idna", "3.7", "Apache-2.0")], Admin));
        Assert.Equal(first.Sha256, catalog.Entries().Single().Sha256);
    }

    [Fact]
    public void CA_024_4_the_core_never_serves_stored_bytes_that_do_not_match_their_hash()
    {
        var entry = catalog.Approve([Wheel("fake-idna", "3.7")], Admin).Single();
        using (var stream = catalog.Open(entry.Sha256))
        {
            Assert.NotNull(stream);
        }

        File.WriteAllText(catalog.BlobPath(entry.Sha256), "tampered");

        Assert.Throws<CatalogRefusedException>(() => catalog.Open(entry.Sha256));
        Assert.Null(catalog.Open(new string('a', 64)));
        Assert.Null(catalog.Open("../../etc/passwd"));
    }

    [Fact]
    public void CA_024_5_homologation_from_local_packages_needs_no_network()
    {
        // The packages are local files; the catalog never opens a connection (no address is configured here).
        var entries = catalog.Approve([Wheel("fake-idna", "3.7"), Archive("python", "python", "3.12.8", "fake interpreter"), Archive("browser", "chromium", "131.0.6778.33", "fake browser")], Admin);

        Assert.All(entries, e => Assert.Equal("local_package", e.SourceKind));
        Assert.Equal(["library", "python", "browser"], entries.Select(e => e.Kind));
        Assert.All(entries, e => Assert.True(File.Exists(catalog.BlobPath(e.Sha256))));
    }

    [Fact]
    public void CA_024_6_every_catalog_change_is_audited_with_author_action_and_time()
    {
        var entry = catalog.Approve([Wheel("fake-idna", "3.7")], Admin).Single();
        catalog.ImportVulnerabilities(["""{"id":"FAKE-2026-1","affected":[{"package":{"ecosystem":"PyPI","name":"fake_idna"},"versions":["3.7"]}]}"""], "osv-export.zip", Admin);
        Assert.True(catalog.Remove("library", "Fake_IDNA", "3.7", Admin));

        var audit = Audit();
        Assert.Equal(["catalog.add", "catalog.vulnerabilities_import", "catalog.remove"], audit.Select(a => a.Action));
        Assert.Contains(entry.Sha256, audit[0].Detail, StringComparison.Ordinal);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT actor_kind, actor_label, source, at FROM audit_events WHERE action LIKE 'catalog.%';";
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            Assert.Equal(("os_user", @"FAKE\admin", "cli"), (rows.GetString(0), rows.GetString(1), rows.GetString(2)));
            Assert.True(rows.GetInt64(3) > 0);
        }

        Assert.Equal(@"FAKE\admin", entry.ApprovedBy);
    }

    [Fact]
    public void RF_024_an_entry_records_name_exact_version_hash_license_source_approver_and_time()
    {
        var entry = catalog.Approve([Wheel("Fake.Idna", "3.7", "BSD-3-Clause")], Admin).Single();

        Assert.Equal(("library", "fake-idna", "3.7", "BSD-3-Clause", "local_package"), (entry.Kind, entry.Name, entry.Version, entry.License, entry.SourceKind));
        Assert.Equal(64, entry.Sha256.Length);
        Assert.Equal(Wheels.FileName("Fake.Idna", "3.7"), entry.Source);
        Assert.True(entry.ApprovedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public void RF_024_a_removal_is_refused_while_a_library_or_a_published_step_type_depends_on_it()
    {
        catalog.Approve([Wheel("fake-http", "2.31.0", "MIT", "fake-idna"), Wheel("fake-idna", "3.7")], Admin);

        var byLibrary = Assert.Throws<CatalogRefusedException>(() => catalog.Remove("library", "fake-idna", "3.7", Admin));
        Assert.Equal(["fake-http 2.31.0"], byLibrary.Missing);

        stepTypes.Publish("env-dev", Manifest("fake.http.call", [("fake-http", "2.31.0")]), Files(), "custom", Admin);
        var byStepType = Assert.Throws<CatalogRefusedException>(() => catalog.Remove("library", "fake-http", "2.31.0", Admin));
        Assert.Equal(["fake.http.call 1.0.0"], byStepType.Missing);
        Assert.False(catalog.Remove("library", "fake-absent", "1.0", Admin));
        Assert.Equal(2, catalog.Entries().Count);
    }

    [Fact]
    public void CA_024_2_publishing_a_step_type_with_a_dependency_outside_the_catalog_fails_listing_the_missing_ones()
    {
        catalog.Approve([Wheel("fake-idna", "3.7")], Admin);

        var refused = Assert.Throws<CatalogRefusedException>(() => stepTypes.Publish("env-dev", Manifest("fake.http.call", [("fake-idna", "3.7"), ("fake-http", "2.31.0"), ("fake-xlsx", "1.0")]), Files(), "custom", Admin));

        Assert.Equal(["fake-http==2.31.0", "fake-xlsx==1.0"], refused.Missing);
        Assert.Null(stepTypes.Listing("env-dev", "fake.http.call", "1.0.0"));
    }

    [Fact]
    public void CA_013_4_a_browser_outside_the_catalog_cannot_be_used_and_a_cataloged_one_travels_to_the_agents()
    {
        static string WithBrowser(string name)
        {
            var manifest = JsonNode.Parse(Manifest(name, []))!.AsObject();
            manifest["dependencies"] = new JsonArray(new JsonObject { ["kind"] = "browser", ["name"] = "Chromium-Headless-Shell", ["version"] = "140.0.7339.16" });
            return manifest.ToJsonString();
        }

        // The interpreters stay out of the way: none is cataloged, so only the browser is checked.
        var refused = Assert.Throws<CatalogRefusedException>(() => stepTypes.Publish("env-dev", WithBrowser("fake.web.before"), Files(), "custom", Admin));
        Assert.Equal(["browser chromium-headless-shell 140.0.7339.16"], refused.Missing);

        catalog.Approve([Archive("browser", "chromium-headless-shell", "140.0.7339.16", "fake browser")], Admin);
        stepTypes.Publish("env-dev", WithBrowser("fake.web.after"), Files(), "custom", Admin);

        var library = Assert.Single(stepTypes.Libraries("env-dev", "fake.web.after", "1.0.0")!);
        Assert.Equal(("browser", "chromium-headless-shell", "140.0.7339.16"), (library.Kind, library.Name, library.Version));
        Assert.Throws<CatalogRefusedException>(() => catalog.Remove("browser", "chromium-headless-shell", "140.0.7339.16", Admin));
    }

    [Fact]
    public void CA_024_2_once_the_catalog_holds_an_interpreter_the_step_type_runtime_must_be_one_of_them()
    {
        Assert.NotNull(stepTypes.Publish("env-dev", Manifest("fake.any.before", []), Files(), "custom", Admin).VersionId);
        catalog.Approve([Archive("python", "python", "3.11.9", "fake interpreter")], Admin);

        var refused = Assert.Throws<CatalogRefusedException>(() => stepTypes.Publish("env-dev", Manifest("fake.any.after", []), Files(), "custom", Admin));
        Assert.Equal(["python 3.12"], refused.Missing);

        catalog.Approve([Archive("python", "python", "3.12.8", "fake interpreter")], Admin);
        stepTypes.Publish("env-dev", Manifest("fake.any.after", []), Files(), "custom", Admin);
        Assert.Equal("3.12.8", LibraryCatalog.Interpreter(catalog.Entries(), "3.12")!.Version);
        Assert.Throws<CatalogRefusedException>(() => catalog.Remove("python", "python", "3.12.8", Admin));
    }

    [Fact]
    public void RF_024_the_export_is_a_hashed_requirements_file_for_the_local_sdk()
    {
        catalog.Approve([Wheel("fake-idna", "3.7"), Archive("python", "python", "3.12.8", "fake interpreter")], Admin);
        var idna = catalog.Entries().Single(e => e.Kind == "library");

        var export = catalog.Export();

        Assert.Contains($"fake-idna==3.7 --hash=sha256:{idna.Sha256}\n", export, StringComparison.Ordinal);
        Assert.Contains("# python python 3.12.8 sha256:", export, StringComparison.Ordinal);
    }

    [Fact]
    public void RF_024_the_vulnerability_base_marks_affected_entries_by_list_and_by_range()
    {
        catalog.Approve([Wheel("fake-idna", "3.7"), Wheel("fake-http", "2.31.0"), Archive("browser", "chromium", "131.0.6778.33", "fake browser")], Admin);

        var found = catalog.ImportVulnerabilities(
        [
            """{"id":"FAKE-1","summary":"fake issue","database_specific":{"severity":"HIGH"},"affected":[{"package":{"ecosystem":"PyPI","name":"Fake.Idna"},"ranges":[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"fixed":"3.8"}]}]}]}""",
            """{"id":"FAKE-2","affected":[{"package":{"ecosystem":"PyPI","name":"fake-http"},"ranges":[{"type":"ECOSYSTEM","events":[{"introduced":"1.0"},{"fixed":"2.0"}]}]}]}""",
            """{"id":"FAKE-3","affected":[{"package":{"ecosystem":"Chromium","name":"chromium"},"ranges":[{"type":"ECOSYSTEM","events":[{"introduced":"120"},{"last_affected":"131.0.6778.33"}]}]}]}""",
        ], "fake-osv", Admin);

        Assert.Equal(["FAKE-1", "FAKE-3"], found.Select(f => f.AdvisoryId));
        var idna = catalog.Entries().Single(e => e.Name == "fake-idna").Vulnerabilities.Single();
        Assert.Equal(("FAKE-1", "HIGH", "fake issue", "fake-osv"), (idna.AdvisoryId, idna.Severity, idna.Summary, idna.Source));
        Assert.Empty(catalog.Entries().Single(e => e.Name == "fake-http").Vulnerabilities);
        // Imported again: nothing new.
        Assert.Empty(catalog.ImportVulnerabilities(["""{"id":"FAKE-1","affected":[{"package":{"ecosystem":"PyPI","name":"fake-idna"},"versions":["3.7"]}]}"""], "fake-osv", Admin));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"summary":"no id"}""")]
    public void RF_024_a_document_that_is_not_an_osv_advisory_is_refused(string json) =>
        Assert.Throws<ArgumentException>(() => catalog.ImportVulnerabilities([json], "fake-osv", Admin));

    [Fact]
    public void RF_024_bad_package_descriptions_are_refused()
    {
        var wheel = Wheel("fake-idna", "3.7");
        Assert.Throws<ArgumentException>(() => catalog.Approve([], Admin));
        Assert.Throws<ArgumentException>(() => catalog.Approve([wheel with { Kind = "plugin" }], Admin));
        Assert.Throws<ArgumentException>(() => catalog.Approve([wheel with { SourceKind = "internet" }], Admin));
        Assert.Throws<ArgumentException>(() => catalog.Approve([wheel with { FileName = "fake_idna-3.7.tar.gz" }], Admin));
        Assert.Throws<ArgumentException>(() => catalog.Approve([wheel with { Version = "3.8" }], Admin));
        Assert.Throws<ArgumentException>(() => catalog.Approve([wheel with { Path = Path.Combine(directory, "absent.whl") }], Admin));
        Assert.Throws<ArgumentException>(() => catalog.Approve([wheel, wheel], Admin));
        Assert.Throws<ArgumentException>(() => catalog.Approve([Wheel("fake-nolicense", "1.0", license: null)], Admin));
        Assert.Throws<ArgumentException>(() => catalog.Approve([Archive("python", "python", "3.12-beta", "x")], Admin));
        Assert.Throws<ArgumentException>(() => catalog.Approve([Archive("browser", "chromium", "131", "x") with { Name = null }], Admin));
        Assert.Throws<ArgumentException>(() => catalog.Approve([Archive("browser", "chrom ium", "131", "x")], Admin));
        var notWheel = Path.Combine(directory, "broken-1.0-py3-none-any.whl");
        File.WriteAllText(notWheel, "not a zip");
        Assert.Throws<ArgumentException>(() => catalog.Approve([new CatalogPackage("library", "broken-1.0-py3-none-any.whl", notWheel, "local_package", null)], Admin));
        Assert.Empty(catalog.Entries());
    }

    private static string Manifest(string name, IReadOnlyList<(string Name, string Version)> dependencies) => new JsonObject
    {
        ["manifest_version"] = 1,
        ["name"] = name,
        ["version"] = "1.0.0",
        ["contract_version"] = 1,
        ["runtime"] = new JsonObject { ["language"] = "python", ["version"] = "3.12" },
        ["entry_point"] = new JsonObject { ["path"] = "main.py" },
        ["dependencies"] = new JsonArray([.. dependencies.Select(d => (JsonNode)new JsonObject { ["name"] = d.Name, ["version"] = d.Version })]),
    }.ToJsonString();

    private static Dictionary<string, byte[]> Files() => new(StringComparer.Ordinal) { ["main.py"] = "print('fake step')\n"u8.ToArray() };
}
