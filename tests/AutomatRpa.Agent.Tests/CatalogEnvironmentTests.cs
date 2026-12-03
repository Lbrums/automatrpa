using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AutomatRpa.Abstractions.StepTypes;
using AutomatRpa.Agent.Steps;
using AutomatRpa.Protocol.Agent.V1;
using Grpc.Core;

namespace AutomatRpa.Agent.Tests;

/// <summary>The environments the agent builds from the homologated catalog (RF-024, DEC-129): every file checked
/// against its hash on the agent's disk (CA-024.4), wheels installed into one folder that no archive entry
/// leaves, the cataloged interpreter found in its folder, and the step started with <c>-I -S</c> and the
/// bootstrap (CA-024.3).</summary>
public sealed class CatalogEnvironmentTests : IDisposable
{
    private static readonly StepTypeRef Version = new() { Name = "fake.step", Version = "1.0.0", ContentHash = "sha256:00" };
    private static readonly string[] PythonNames = ["python3", "python"];

    private readonly string root = Directory.CreateTempSubdirectory("arp-catalog-env-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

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

    private static (CatalogFileEntry Entry, byte[] Bytes) File(string kind, string name, byte[] bytes) =>
        (new CatalogFileEntry { Kind = kind, Name = name, Version = "1.0", Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), SizeBytes = bytes.Length }, bytes);

    private CatalogEnvironments Environments(Source source) => new(Path.Combine(root, "catalog"), source);

    [Fact]
    public async Task RF_024_wheels_are_installed_once_into_one_folder_shared_by_the_versions_that_use_them()
    {
        var first = File("library", "fake-a", Zip(("fake_a/__init__.py", "A = 1\n"), ("fake_a-1.0.data/platlib/fake_a/native.txt", "n\n"), ("fake_a-1.0.data/headers/x.h", "h\n")));
        var second = File("library", "fake-b", Zip(("fake_b/__init__.py", "B = 2\n"), ("fake_b-1.0.data/purelib", "odd but harmless\n")));
        var source = new Source(first, second);
        var environments = Environments(source);
        var cancellation = TestContext.Current.CancellationToken;

        var listed = await environments.ListAsync(Version, cancellation);
        await environments.EnsureAsync(Version, listed, cancellation);
        // In another order, for another version: the same folder, nothing fetched again.
        await environments.EnsureAsync(Version, [.. listed.Reverse()], cancellation);
        var resolved = environments.Resolve(listed);

        Assert.Null(resolved.Interpreter);
        Assert.Equal("A = 1\n", await System.IO.File.ReadAllTextAsync(Path.Combine(resolved.Site!, "fake_a", "__init__.py"), cancellation));
        Assert.True(System.IO.File.Exists(Path.Combine(resolved.Site!, "fake_a", "native.txt")));
        Assert.False(System.IO.File.Exists(Path.Combine(resolved.Site!, "x.h")));
        Assert.Equal(2, source.Copies);
        Assert.Single(Directory.GetDirectories(Path.Combine(root, "catalog", "environments")));
        Assert.Equal(CatalogEnvironments.BootstrapScript, await System.IO.File.ReadAllTextAsync(environments.Bootstrap, cancellation));
        Assert.Equal(listed.Select(f => f.Sha256), CatalogEnvironments.Deserialize(CatalogEnvironments.Serialize(listed)).Select(f => f.Sha256));
    }

    [Fact]
    public async Task RF_013_a_cataloged_browser_is_expanded_into_its_own_folder_and_named_for_the_start_context()
    {
        var shell = File("browser", "chromium-headless-shell", Zip(("chrome-headless-shell-win64/chrome-headless-shell.exe", "fake browser"), ("chrome-headless-shell-win64/resources.pak", "r")));
        var wheel = File("library", "fake-a", Zip(("fake_a/__init__.py", "A = 1\n")));
        var environments = Environments(new Source(shell, wheel));
        var cancellation = TestContext.Current.CancellationToken;

        var listed = await environments.ListAsync(Version, cancellation);
        Assert.Throws<StepTypeException>(() => environments.Resolve(listed));
        await environments.EnsureAsync(Version, listed, cancellation);
        var resolved = environments.Resolve(listed);

        var browser = Assert.Single(resolved.Browsers);
        Assert.Equal(("chromium-headless-shell", "1.0"), (browser.Name, browser.Version));
        Assert.Equal(Path.Combine(root, "catalog", "browsers", shell.Entry.Sha256), browser.Folder);
        Assert.Equal("fake browser", await System.IO.File.ReadAllTextAsync(Path.Combine(browser.Folder, "chrome-headless-shell-win64", "chrome-headless-shell.exe"), cancellation));
        Assert.NotNull(resolved.Site);
    }

    [Fact]
    public async Task RF_024_the_cataloged_interpreter_is_expanded_and_found_in_its_folder()
    {
        var python = File("python", "cpython", Zip(("python.exe", "fake interpreter"), ("python312.zip", "fake stdlib")));
        var environments = Environments(new Source(python));
        var cancellation = TestContext.Current.CancellationToken;

        var listed = await environments.ListAsync(Version, cancellation);
        Assert.Throws<StepTypeException>(() => environments.Resolve(listed));
        await environments.EnsureAsync(Version, listed, cancellation);
        var resolved = environments.Resolve(listed);

        Assert.Equal("python.exe", Path.GetFileName(resolved.Interpreter));
        Assert.Null(resolved.Site);
    }

    [Fact]
    public async Task CA_024_4_a_catalog_file_whose_bytes_differ_from_its_hash_is_refused_and_a_damaged_copy_is_fetched_again()
    {
        var wheel = File("library", "fake-a", Zip(("fake_a/__init__.py", "A = 1\n")));
        var cancellation = TestContext.Current.CancellationToken;
        var tampered = new Source(wheel) { Tamper = true };
        await Assert.ThrowsAsync<StepTypeException>(() => Environments(tampered).EnsureAsync(Version, [wheel.Entry], cancellation));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "catalog", "blobs")));

        var longer = new Source(wheel) { Extra = true };
        await Assert.ThrowsAsync<StepTypeException>(() => Environments(longer).EnsureAsync(Version, [wheel.Entry], cancellation));

        // A copy damaged on the agent's disk before its environment exists is fetched again.
        var blob = Directory.CreateDirectory(Path.Combine(root, "catalog", "blobs")).FullName;
        await System.IO.File.WriteAllTextAsync(Path.Combine(blob, wheel.Entry.Sha256), "damaged", cancellation);
        var honest = new Source(wheel);
        await Environments(honest).EnsureAsync(Version, [wheel.Entry], cancellation);
        Assert.Equal(1, honest.Copies);
    }

    [Fact]
    public async Task RF_024_an_archive_that_is_not_usable_builds_no_environment()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var cases = new[]
        {
            new[] { File("library", "fake-escape", Zip(("../escape.py", "x\n"))) },
            new[] { File("library", "fake-a", Zip(("shared/x.py", "a\n"))), File("library", "fake-b", Zip(("shared/x.py", "b\n"))) },
            new[] { File("library", "fake-text", Encoding.UTF8.GetBytes("not a zip")) },
        };
        foreach (var files in cases)
        {
            var environments = Environments(new Source(files));
            await Assert.ThrowsAsync<StepTypeException>(() => environments.EnsureAsync(Version, [.. files.Select(f => f.Entry)], cancellation));
            Assert.Throws<StepTypeException>(() => environments.Resolve([.. files.Select(f => f.Entry)]));
        }

        var folder = Path.Combine(root, "catalog", "environments");
        Assert.DoesNotContain(Directory.GetDirectories(folder), d => System.IO.File.Exists(Path.Combine(d, ".complete")));
        Assert.False(System.IO.File.Exists(Path.Combine(root, "catalog", "escape.py")));
    }

    [Fact]
    public async Task RF_024_a_list_the_agent_cannot_use_is_refused_and_a_core_without_the_catalog_gives_none()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var bytes = Zip(("a.py", "x\n"));
        var good = File("library", "fake-a", bytes);
        var lists = new[]
        {
            new[] { (new CatalogFileEntry(good.Entry) { Kind = "font" }, bytes) },
            new[] { (new CatalogFileEntry(good.Entry) { Sha256 = "ABC" }, bytes) },
            new[] { (new CatalogFileEntry(good.Entry) { SizeBytes = -1 }, bytes) },
            new[] { good, good },
            new[] { File("python", "one", bytes), File("python", "two", Zip(("b.py", "y\n"))) },
        };
        foreach (var list in lists)
        {
            await Assert.ThrowsAsync<StepTypeException>(() => Environments(new Source(list)).ListAsync(Version, cancellation));
        }

        Assert.Empty(await Environments(new Source { Failure = StatusCode.Unimplemented }).ListAsync(Version, cancellation));
        await Assert.ThrowsAsync<StepTypeException>(() => Environments(new Source { Failure = StatusCode.NotFound }).ListAsync(Version, cancellation));
        await Environments(new Source()).EnsureAsync(Version, [], cancellation);
    }

    [Fact]
    public async Task CA_024_3_with_catalog_files_the_step_runs_isolated_with_the_bootstrap()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var manifest = """{"entry_point":{"path":"main.py"},"runtime":{"language":"python"}}""";
        var main = "print('fake')\n"u8.ToArray();
        var files = new[] { new StepTypeFile("main.py", Convert.ToHexStringLower(SHA256.HashData(main)), main.Length) };
        var version = new StepTypeRef { Name = "fake.step", Version = "1.0.0", ContentHash = StepTypeContent.Hash(manifest, files) };
        var wheel = File("library", "fake-a", Zip(("fake_a/__init__.py", "A = 1\n")));
        var source = new Source(wheel) { Manifest = manifest, Main = main };
        var cache = new StepTypeCache(Path.Combine(root, "step-types"), source, "/fake/python3");

        await cache.EnsureAsync(version, cancellation);
        var program = cache.Resolve(new Dispatch { StepType = version });

        Assert.Equal("/fake/python3", program.FileName);
        Assert.Equal(["-I", "-S"], program.Arguments.Take(2));
        Assert.EndsWith("bootstrap.py", program.Arguments[2], StringComparison.Ordinal);
        Assert.True(Directory.Exists(program.Arguments[3]));
        Assert.EndsWith("main.py", program.Arguments[4], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DEC_160_a_python_step_imports_its_own_modules_and_never_shadows_the_standard_library(bool withCatalog)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var manifest = """{"entry_point":{"path":"main.py"},"runtime":{"language":"python"}}""";
        var main = "import json\nimport helper\nprint(helper.VALUE, json.dumps([1]))\n"u8.ToArray();
        var others = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["helper.py"] = "VALUE = 'own module'\n"u8.ToArray(),
            // A step's file named as a standard module must not replace it.
            ["json.py"] = "raise RuntimeError('the standard library was shadowed')\n"u8.ToArray(),
        };
        var files = new[] { ("main.py", main) }.Concat(others.Select(o => (o.Key, o.Value)))
            .Select(f => new StepTypeFile(f.Item1, Convert.ToHexStringLower(SHA256.HashData(f.Item2)), f.Item2.Length)).ToArray();
        var version = new StepTypeRef { Name = "fake.step", Version = "1.0.0", ContentHash = StepTypeContent.Hash(manifest, files) };
        var wheels = withCatalog ? new[] { File("library", "fake-a", Zip(("fake_a/__init__.py", "A = 1\n"))) } : [];
        var source = new Source(wheels) { Manifest = manifest, Main = main, Others = others };
        var python = PythonNames.Select(TryFind).First(p => p is not null)!;
        var cache = new StepTypeCache(Path.Combine(root, "step-types"), source, python);

        await cache.EnsureAsync(version, cancellation);
        var program = cache.Resolve(new Dispatch { StepType = version });
        var start = new System.Diagnostics.ProcessStartInfo(program.FileName) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
        foreach (var argument in program.Arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(cancellation);
        var error = await process.StandardError.ReadToEndAsync(cancellation);
        await process.WaitForExitAsync(cancellation);

        Assert.True(process.ExitCode == 0, error);
        Assert.Equal("own module [1]", output.Trim());
        Assert.Equal(withCatalog ? ["-I", "-S"] : ["-I"], program.Arguments.TakeWhile(a => a.StartsWith('-')));
    }

    private static string? TryFind(string name)
    {
        try
        {
            return PythonFixture.Find(name);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The core's side: a list and its bytes, optionally changed on the way.</summary>
    private sealed class Source(params (CatalogFileEntry Entry, byte[] Bytes)[] files) : IStepTypeSource
    {
        private int copies;

        public int Copies => Volatile.Read(ref copies);

        public bool Tamper { get; init; }

        public bool Extra { get; init; }

        public StatusCode? Failure { get; init; }

        public string Manifest { get; init; } = "{}";

        public byte[] Main { get; init; } = [];

        public Dictionary<string, byte[]> Others { get; init; } = [];

        public Task<StepTypeFiles> ListAsync(StepTypeRef stepType, CancellationToken cancellation)
        {
            var listing = new StepTypeFiles { StepType = stepType, ManifestJson = Manifest };
            foreach (var (path, bytes) in Others.Prepend(new("main.py", Main)))
            {
                listing.Files.Add(new FileEntry { Path = path, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), SizeBytes = bytes.Length });
            }

            return Task.FromResult(listing);
        }

        public async Task<string> CopyAsync(StepTypeRef stepType, string path, Stream destination, CancellationToken cancellation)
        {
            var bytes = path == "main.py" ? Main : Others[path];
            await destination.WriteAsync(bytes, cancellation);
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }

        public Task<IReadOnlyList<CatalogFileEntry>> LibrariesAsync(StepTypeRef stepType, CancellationToken cancellation) =>
            Failure is { } status
                ? throw new RpcException(new Status(status, "fake"))
                : Task.FromResult<IReadOnlyList<CatalogFileEntry>>([.. files.Select(f => f.Entry)]);

        public async Task CopyLibraryAsync(StepTypeRef stepType, string sha256, Stream destination, CancellationToken cancellation)
        {
            var bytes = files.First(f => f.Entry.Sha256 == sha256).Bytes.ToArray();
            if (Tamper)
            {
                bytes[^1] ^= 1;
            }

            await destination.WriteAsync(bytes, cancellation);
            if (Extra)
            {
                await destination.WriteAsync("\0"u8.ToArray(), cancellation);
            }

            Interlocked.Increment(ref copies);
        }
    }
}
