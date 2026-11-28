extern alias AgentHost;

using System.IO.Compression;
using System.Security.Cryptography;
using AgentHost::AutomatRpa.Agent.Credentials;
using AgentHost::AutomatRpa.Agent.Steps;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Catalog.Libraries;
using AutomatRpa.Protocol.Agent.V1;

namespace AutomatRpa.Hosts.Tests;

/// <summary>The homologated catalog on the agent (RF-024): the libraries of a step type travel from the core's
/// catalog to the agent over the agent channel, are checked against their hashes (CA-024.4), and make a
/// read-only environment the step imports from, without the interpreter's own site packages (CA-024.3).</summary>
public sealed partial class ProductEndToEndTests
{
    private const string CatalogStep = """
        {"manifest_version":1,"name":"test.catalog","version":"1.0.0","contract_version":1,
         "runtime":{"language":"python","version":"3.12"},"entry_point":{"path":"main.py"},
         "dependencies":[{"name":"fake-greeting","version":"1.0"}],
         "inputs":{"mode":{"type":"string","required":true},"name":{"type":"string"}},
         "outputs":{"greeting":{"type":"string"},"isolated":{"type":"bool"}}}
        """;

    private static readonly string CatalogFlow = """
        schema: automatrpa/flow/v1
        id: catalog_use
        steps:
          - id: run
            uses: test.catalog@1.0.0
            with: { mode: use, name: Ana }
        outputs:
          greeting: ${{ steps.run.outputs.greeting }}
          isolated: ${{ steps.run.outputs.isolated }}
        """.ReplaceLineEndings("\n");

    private static readonly string InstallFlow = """
        schema: automatrpa/flow/v1
        id: catalog_install
        steps:
          - id: run
            uses: test.catalog@1.0.0
            with: { mode: install }
        """.ReplaceLineEndings("\n");

    /// <summary>Catalogs a fake pure-Python wheel with one module, a script the agent must leave out and a
    /// <c>.data/purelib</c> file it must install, then publishes <c>test.catalog</c>, which depends on it.</summary>
    private void PublishCatalogStep()
    {
        var wheel = Path.Combine(directory, "fake_greeting-1.0-py3-none-any.whl");
        using (var archive = ZipFile.Open(wheel, ZipArchiveMode.Create))
        {
            void Add(string path, string text)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(text);
            }

            Add("fake_greeting/__init__.py", "from fake_greeting.extra import PREFIX\n\n\ndef greet(name):\n    return PREFIX + name\n");
            Add("fake_greeting-1.0.data/purelib/fake_greeting/extra.py", "PREFIX = 'hello, '\n");
            Add("fake_greeting-1.0.data/scripts/fake-greet", "#!python\nprint('never installed')\n");
            Add("fake_greeting-1.0.dist-info/METADATA", "Metadata-Version: 2.1\nName: fake-greeting\nVersion: 1.0\nLicense: MIT\n");
            Add("fake_greeting-1.0.dist-info/WHEEL", "Wheel-Version: 1.0\nRoot-Is-Purelib: true\nTag: py3-none-any\n");
        }

        core!.Libraries.Approve([new CatalogPackage("library", Path.GetFileName(wheel), wheel, "local_package", Path.GetFileName(wheel))], Tester);
        var step = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Steps", "catalog_step.py"));
        core.StepTypes!.Publish(environmentId, CatalogStep, new Dictionary<string, byte[]> { ["main.py"] = step }, "custom", Tester);
    }

    private string Outputs(string runId)
    {
        var storePath = Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();
        using var store = RunStore.Open(Path.Combine(directory, "core", storePath));
        return store.Result()!.Value.OutputsJson;
    }

    private string Environments => Path.Combine(AgentState, "step-types", "catalog", "environments");

    /// <summary>Every file of the environments, with its hash, to prove nothing changed.</summary>
    private Dictionary<string, string> Snapshot() =>
        Directory.EnumerateFiles(Environments, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(Environments, f), f => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f))), StringComparer.Ordinal);

    [Fact]
    public async Task RF_024_a_step_imports_the_cataloged_library_its_agent_installed_from_the_core()
    {
        await StartCore();
        PublishCatalogStep();
        await StartAgent();

        var runId = Enqueue("catalog.flow.yaml", CatalogFlow, []);

        Assert.Equal("succeeded", await Eventually(() => State(runId), s => s is "succeeded" or "failed"));
        Assert.Equal("""{"greeting":"hello, Ana","isolated":true}""", Outputs(runId));
        // One environment, complete, with the library's root and purelib files and without its scripts.
        var environment = Assert.Single(Directory.GetDirectories(Environments));
        Assert.True(File.Exists(Path.Combine(environment, ".complete")));
        Assert.True(File.Exists(Path.Combine(environment, "site", "fake_greeting", "extra.py")));
        Assert.Empty(Directory.EnumerateFiles(environment, "fake-greet", SearchOption.AllDirectories));
        Assert.True(File.Exists(Path.Combine(environment, "site", "fake_greeting-1.0.dist-info", "METADATA")));
    }

    [Fact]
    public async Task CA_024_3_a_step_that_tries_to_install_a_package_fails_without_changing_the_environment()
    {
        await StartCore();
        PublishCatalogStep();
        await StartAgent();
        var used = Enqueue("catalog.flow.yaml", CatalogFlow, []);
        Assert.Equal("succeeded", await Eventually(() => State(used), s => s is "succeeded" or "failed"));
        var before = Snapshot();

        var runId = Enqueue("install.flow.yaml", InstallFlow, []);

        Assert.Equal("failed", await Eventually(() => State(runId), s => s is "succeeded" or "failed"));
        var attempt = Query($"SELECT a.id, a.failure_category FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}';", r => (r.GetString(0), r.GetString(1))).Single();
        Assert.Equal("permanent", attempt.Item2);
        var storePath = Query($"SELECT store_path FROM runs WHERE id = '{runId}';", r => r.GetString(0)).Single();
        using (var store = RunStore.Open(Path.Combine(directory, "core", storePath)))
        {
            Assert.StartsWith("install refused", store.Error(attempt.Item1)!.Message, StringComparison.Ordinal);
        }

        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task CA_024_4_the_agent_refuses_a_catalog_file_that_does_not_match_its_hash()
    {
        await StartCore();
        PublishCatalogStep();
        var tampering = new TamperingCatalog(() => new CoreStepTypeSource(new AgentCredentialManager(AgentState, keys, TimeProvider.System)));
        await StartAgent(tampering);

        var runId = Enqueue("catalog.flow.yaml", CatalogFlow, []);

        await Eventually(() => tampering.Copies, copies => copies >= 1, 30);
        await Eventually(
            () => Query($"SELECT count(*) FROM attempts a JOIN step_runs s ON s.id = a.step_run_id WHERE s.run_id = '{runId}' AND a.state NOT IN ('dispatched', 'running');", r => r.GetInt64(0)).Single(),
            count => count >= 1, 30);
        Assert.True(tampering.Copies >= 1, "the agent never asked for the catalog file");
        Assert.NotEqual("succeeded", State(runId));
        // No environment was built from the changed bytes, and they are not kept.
        Assert.False(Directory.Exists(Environments) && Directory.GetDirectories(Environments).Any(d => File.Exists(Path.Combine(d, ".complete"))));
        var blobs = Path.Combine(AgentState, "step-types", "catalog", "blobs");
        // A retry of the dispatch may be fetching again at this moment: only its staging file can be there.
        Assert.DoesNotContain(Directory.Exists(blobs) ? Directory.GetFiles(blobs) : [], f => !f.EndsWith(".fetch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RF_024_the_agent_reads_only_the_catalog_files_of_a_version_of_its_environment()
    {
        await StartCore();
        PublishCatalogStep();
        await StartAgent();
        var source = new CoreStepTypeSource(new AgentCredentialManager(AgentState, keys, TimeProvider.System));
        var version = new StepTypeRef { Name = "test.catalog", Version = "1.0.0" };
        var cancellation = TestContext.Current.CancellationToken;

        var files = await source.LibrariesAsync(version, cancellation);
        var wheel = Assert.Single(files);
        Assert.Equal(("library", "fake-greeting", "1.0"), (wheel.Kind, wheel.Name, wheel.Version));
        using (var copy = new MemoryStream())
        {
            await source.CopyLibraryAsync(version, wheel.Sha256, copy, cancellation);
            Assert.Equal(wheel.Sha256, Convert.ToHexStringLower(SHA256.HashData(copy.ToArray())));
            Assert.Equal(wheel.SizeBytes, copy.Length);
        }

        // A version that does not use it, a hash it does not need, a version that does not exist: nothing.
        Assert.Empty(await source.LibrariesAsync(new StepTypeRef { Name = "test.echo", Version = "1.0.0" }, cancellation));
        await Assert.ThrowsAsync<CredentialException>(() => source.CopyLibraryAsync(new StepTypeRef { Name = "test.echo", Version = "1.0.0" }, wheel.Sha256, Stream.Null, cancellation));
        await Assert.ThrowsAsync<CredentialException>(() => source.CopyLibraryAsync(version, new string('0', 64), Stream.Null, cancellation));
        await Assert.ThrowsAsync<CredentialException>(() => source.LibrariesAsync(new StepTypeRef { Name = "test.unknown", Version = "1.0.0" }, cancellation));

        // Damaged on the core's disk: never served (CA-024.4).
        var blob = core!.Libraries.BlobPath(wheel.Sha256);
        var bytes = await File.ReadAllBytesAsync(blob, cancellation);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(blob, bytes, cancellation);
        await Assert.ThrowsAsync<CredentialException>(() => source.CopyLibraryAsync(version, wheel.Sha256, Stream.Null, cancellation));
    }

    /// <summary>Flips the last byte of every catalog file on its way to the agent; the step type files pass.</summary>
    private sealed class TamperingCatalog(Func<IStepTypeSource> inner) : IStepTypeSource
    {
        private int copies;

        public int Copies => Volatile.Read(ref copies);

        public Task<StepTypeFiles> ListAsync(StepTypeRef stepType, CancellationToken cancellation) => inner().ListAsync(stepType, cancellation);

        public Task<string> CopyAsync(StepTypeRef stepType, string path, Stream destination, CancellationToken cancellation) =>
            inner().CopyAsync(stepType, path, destination, cancellation);

        public Task<IReadOnlyList<CatalogFileEntry>> LibrariesAsync(StepTypeRef stepType, CancellationToken cancellation) => inner().LibrariesAsync(stepType, cancellation);

        public async Task CopyLibraryAsync(StepTypeRef stepType, string sha256, Stream destination, CancellationToken cancellation)
        {
            using var buffer = new MemoryStream();
            await inner().CopyLibraryAsync(stepType, sha256, buffer, cancellation);
            var bytes = buffer.ToArray();
            bytes[^1] ^= 1;
            await destination.WriteAsync(bytes, cancellation);
            Interlocked.Increment(ref copies);
        }
    }
}
