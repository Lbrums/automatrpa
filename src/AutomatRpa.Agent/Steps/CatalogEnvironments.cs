using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.StepTypes;
using AutomatRpa.Agent.Credentials;
using AutomatRpa.Protocol.Agent.V1;
using Grpc.Core;

namespace AutomatRpa.Agent.Steps;

/// <summary>The environment of a Python step type version on the agent (RF-024, CA-024.3): the cataloged
/// interpreter, or null for the one the agent is given (P-12), and the folder of its libraries, or null when it
/// has none.</summary>
/// <param name="Interpreter">The interpreter's executable.</param>
/// <param name="Site">The folder the libraries are installed in.</param>
/// <param name="Browsers">The cataloged browsers of the version, expanded (RF-013).</param>
public sealed record CatalogEnvironment(string? Interpreter, string? Site, IReadOnlyList<CatalogBrowser> Browsers);

/// <summary>A browser of the homologated catalog, expanded on the agent from its archive (RF-013, CA-013.4): a
/// folder the step processes read and run, and never write.</summary>
/// <param name="Name">Its catalog name, for example <c>chromium-headless-shell</c>.</param>
/// <param name="Version">Its catalog version.</param>
/// <param name="Folder">The folder the archive was expanded into.</param>
public sealed record CatalogBrowser(string Name, string Version, string Folder);

/// <summary>Builds the environments of step type versions from the files of the homologated catalog (RF-024),
/// under the step type cache, which step processes read and never write (the slot accounts get read access only,
/// ADR-006): a step that tries to install a package fails, and the environment stays as it was (CA-024.3).
/// Every catalog file is checked against its SHA-256 on the agent's disk before use (CA-024.4). The same set of
/// libraries is one folder, shared by the versions that use it, and is never changed once complete.</summary>
/// <param name="root">The catalog folder, inside the step type cache.</param>
/// <param name="source">Where the files come from.</param>
public sealed class CatalogEnvironments(string root, IStepTypeSource source)
{
    /// <summary>The largest total size a wheel may expand to: well above any library of the catalog, and a bound
    /// against an archive that expands without end.</summary>
    public const long MaxExpandedBytes = 4L * 1024 * 1024 * 1024;

    private const string Complete = ".complete";
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);

    /// <summary>The script that starts a Python step in its environment: the entry file's folder, then the
    /// libraries, go after the standard library on <c>sys.path</c>, so none of them shadows it, and the entry file
    /// runs as <c>__main__</c>. The entry's folder is there as it is for <c>python main.py</c> on the developer's
    /// workstation, so a step imports its own modules and the SDK it carries (DEC-160). The interpreter runs with
    /// <c>-I</c>, and with <c>-S</c> when the version has catalog files: no environment variable, no user or system
    /// site packages.</summary>
    public const string BootstrapScript = """
        # AutomatRPA step bootstrap (RF-024, CA-024.3, DEC-160). Written by the agent; do not edit.
        import os
        import runpy
        import sys


        def _main() -> None:
            site, entry = sys.argv[1], sys.argv[2]
            sys.argv = [entry, *sys.argv[3:]]
            sys.path.append(os.path.dirname(os.path.abspath(entry)))
            if site:
                sys.path.append(site)
            runpy.run_path(entry, run_name="__main__")


        _main()

        """;

    /// <summary>The bootstrap script's path; it is written on first use.</summary>
    public string Bootstrap
    {
        get
        {
            var path = Path.Combine(root, "bootstrap.py");
            if (!File.Exists(path) || File.ReadAllText(path) != BootstrapScript)
            {
                Directory.CreateDirectory(root);
                var staging = path + "." + Guid.NewGuid().ToString("N");
                File.WriteAllText(staging, BootstrapScript, new UTF8Encoding(false));
                File.Move(staging, path, overwrite: true);
            }

            return path;
        }
    }

    /// <summary>The catalog files of a version, checked: what the core lists, in its order.</summary>
    /// <exception cref="StepTypeException">The core's answer is not usable.</exception>
    public async Task<IReadOnlyList<CatalogFileEntry>> ListAsync(StepTypeRef stepType, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(stepType);
        IReadOnlyList<CatalogFileEntry> files;
        try
        {
            files = await source.LibrariesAsync(stepType, cancellation).ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.Unimplemented)
        {
            // A core without the catalog (P-12): no library, the interpreter the agent is given.
            return [];
        }
        catch (Exception e) when (e is CredentialException or RpcException)
        {
            throw new StepTypeException($"the core did not give the catalog files of {stepType.Name} {stepType.Version}: {e.Message}", e);
        }

        if (files.Any(f => f.Kind is not ("library" or "python" or "browser") || !IsSha256(f.Sha256) || f.SizeBytes < 0)
            || files.Count(f => f.Kind == "python") > 1
            || files.Select(f => f.Sha256).Distinct(StringComparer.Ordinal).Count() != files.Count)
        {
            throw new StepTypeException($"the catalog files of {stepType.Name} {stepType.Version} are not a usable list");
        }

        return files;
    }

    /// <summary>The list as the step type cache keeps it next to the version.</summary>
    public static string Serialize(IReadOnlyList<CatalogFileEntry> files) =>
        new JsonArray([.. files.Select(f => (JsonNode)new JsonObject
        {
            ["kind"] = f.Kind,
            ["name"] = f.Name,
            ["version"] = f.Version,
            ["sha256"] = f.Sha256,
            ["size_bytes"] = f.SizeBytes,
        })]).ToJsonString();

    /// <summary>Reads what <see cref="Serialize"/> wrote.</summary>
    public static IReadOnlyList<CatalogFileEntry> Deserialize(string json) =>
        [.. (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>().Select(f => new CatalogFileEntry
        {
            Kind = (string?)f["kind"] ?? string.Empty,
            Name = (string?)f["name"] ?? string.Empty,
            Version = (string?)f["version"] ?? string.Empty,
            Sha256 = (string?)f["sha256"] ?? string.Empty,
            SizeBytes = (long?)f["size_bytes"] ?? 0,
        })];

    /// <summary>Makes the interpreter and the libraries of a version present, fetching and checking what is not.
    /// </summary>
    /// <exception cref="StepTypeException">A file did not arrive, does not match its hash, or is not a usable
    /// archive.</exception>
    public async Task EnsureAsync(StepTypeRef stepType, IReadOnlyList<CatalogFileEntry> files, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(stepType);
        ArgumentNullException.ThrowIfNull(files);
        var python = files.FirstOrDefault(f => f.Kind == "python");
        var libraries = files.Where(f => f.Kind == "library").ToList();
        var browsers = files.Where(f => f.Kind == "browser").ToList();
        if ((python is null || File.Exists(Path.Combine(InterpreterFolder(python.Sha256), Complete)))
            && (libraries.Count == 0 || File.Exists(Path.Combine(LibraryFolder(libraries), Complete)))
            && browsers.All(b => File.Exists(Path.Combine(BrowserFolder(b.Sha256), Complete))))
        {
            return;
        }

        foreach (var file in files)
        {
            await BlobAsync(stepType, file, cancellation).ConfigureAwait(false);
        }

        if (python is not null)
        {
            await OnceAsync(InterpreterFolder(python.Sha256), folder => Expand([python], folder, wheels: false), cancellation).ConfigureAwait(false);
        }

        foreach (var browser in browsers)
        {
            await OnceAsync(BrowserFolder(browser.Sha256), folder => Expand([browser], folder, wheels: false), cancellation).ConfigureAwait(false);
        }

        if (libraries.Count > 0)
        {
            await OnceAsync(LibraryFolder(libraries), folder => Expand(libraries, Directory.CreateDirectory(Path.Combine(folder, "site")).FullName, wheels: true), cancellation)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The environment of a version whose files are present.</summary>
    /// <exception cref="StepTypeException">A part of it is not on this agent.</exception>
    public CatalogEnvironment Resolve(IReadOnlyList<CatalogFileEntry> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        string? interpreter = null;
        if (files.FirstOrDefault(f => f.Kind == "python") is { } python)
        {
            var folder = InterpreterFolder(python.Sha256);
            // The Windows embeddable distribution has python.exe at its root; a development build keeps bin/python3.
            interpreter = new[] { Path.Combine(folder, "python.exe"), Path.Combine(folder, "bin", "python3") }.FirstOrDefault(File.Exists);
            if (!File.Exists(Path.Combine(folder, Complete)) || interpreter is null)
            {
                throw new StepTypeException($"the cataloged interpreter {python.Name} {python.Version} is not on this agent");
            }
        }

        string? site = null;
        var libraries = files.Where(f => f.Kind == "library").ToList();
        if (libraries.Count > 0)
        {
            var folder = LibraryFolder(libraries);
            if (!File.Exists(Path.Combine(folder, Complete)))
            {
                throw new StepTypeException("the libraries of the step type are not on this agent");
            }

            site = Path.Combine(folder, "site");
        }

        var browsers = new List<CatalogBrowser>();
        foreach (var browser in files.Where(f => f.Kind == "browser"))
        {
            var folder = BrowserFolder(browser.Sha256);
            if (!File.Exists(Path.Combine(folder, Complete)))
            {
                throw new StepTypeException($"the cataloged browser {browser.Name} {browser.Version} is not on this agent");
            }

            browsers.Add(new CatalogBrowser(browser.Name, browser.Version, folder));
        }

        return new CatalogEnvironment(interpreter, site, browsers);
    }

    private string BlobPath(string sha256) => Path.Combine(root, "blobs", sha256);

    private string InterpreterFolder(string sha256) => Path.Combine(root, "python", sha256);

    private string BrowserFolder(string sha256) => Path.Combine(root, "browsers", sha256);

    /// <summary>One folder per set of libraries, named after their hashes in ordinal order.</summary>
    private string LibraryFolder(IEnumerable<CatalogFileEntry> libraries) =>
        Path.Combine(root, "environments", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', libraries.Select(l => l.Sha256).Order(StringComparer.Ordinal))))));

    private async Task BlobAsync(StepTypeRef stepType, CatalogFileEntry file, CancellationToken cancellation)
    {
        var path = BlobPath(file.Sha256);
        await Gated(path, async () =>
        {
            if (File.Exists(path))
            {
                // Checked again at each use of a new version: a file changed on the agent's disk is fetched again.
                await using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (existing.Length == file.SizeBytes && Convert.ToHexStringLower(await SHA256.HashDataAsync(existing, cancellation).ConfigureAwait(false)) == file.Sha256)
                {
                    return;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".fetch";
            try
            {
                long size;
                string hash;
                await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    try
                    {
                        await source.CopyLibraryAsync(stepType, file.Sha256, new LimitedStream(stream, file.SizeBytes), cancellation).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is CredentialException or RpcException or IOException)
                    {
                        throw new StepTypeException($"the catalog file {file.Name} {file.Version} did not arrive: {e.Message}", e);
                    }

                    await stream.FlushAsync(cancellation).ConfigureAwait(false);
                    size = stream.Length;
                    stream.Position = 0;
                    hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false));
                }

                // The agent's own hash of what is on its disk, never the one a message says (CA-024.4).
                if (size != file.SizeBytes || hash != file.Sha256)
                {
                    throw new StepTypeException($"the catalog file {file.Name} {file.Version} does not match its hash (CA-024.4)");
                }

                File.Move(staging, path, overwrite: true);
            }
            finally
            {
                File.Delete(staging);
            }
        }, cancellation).ConfigureAwait(false);
    }

    /// <summary>Builds <paramref name="folder"/> once: in a staging folder, then moved in place with its marker.
    /// </summary>
    private Task OnceAsync(string folder, Action<string> build, CancellationToken cancellation) =>
        Gated(folder, () =>
        {
            if (File.Exists(Path.Combine(folder, Complete)))
            {
                return Task.CompletedTask;
            }

            var staging = folder + "." + Guid.NewGuid().ToString("N") + ".build";
            try
            {
                Directory.CreateDirectory(staging);
                build(staging);
                File.WriteAllText(Path.Combine(staging, Complete), string.Empty);
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }

                Directory.Move(staging, folder);
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }

            return Task.CompletedTask;
        }, cancellation);

    private async Task Gated(string key, Func<Task> work, CancellationToken cancellation)
    {
        var gate = gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Expands archives into <paramref name="target"/>. A wheel is installed as its specification says
    /// for a plain library: its root and its <c>.data/purelib</c> and <c>.data/platlib</c> folders go to the site
    /// folder; scripts, headers and data are left out, since a step runs no console script. No entry may leave the
    /// folder, and two libraries never write the same file.</summary>
    private void Expand(IEnumerable<CatalogFileEntry> archives, string target, bool wheels)
    {
        var full = Path.GetFullPath(target);
        long total = 0;
        foreach (var archive in archives)
        {
            using var zip = OpenArchive(archive);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/'))
                {
                    continue;
                }

                if (StepTypeContent.PathProblem(entry.FullName) is { } problem)
                {
                    throw new StepTypeException($"the catalog file {archive.Name} {archive.Version} has an entry the agent refuses: {problem}");
                }

                var relative = entry.FullName;
                var parts = relative.Split('/');
                if (wheels && parts[0].EndsWith(".data", StringComparison.Ordinal))
                {
                    if (parts.Length < 3 || parts[1] is not ("purelib" or "platlib"))
                    {
                        continue;
                    }

                    relative = string.Join('/', parts[2..]);
                }

                total += entry.Length;
                if (total > MaxExpandedBytes)
                {
                    throw new StepTypeException($"the catalog files expand to more than {MaxExpandedBytes} bytes");
                }

                var destination = Path.GetFullPath(Path.Combine(full, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!destination.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new StepTypeException($"an entry of {archive.Name} {archive.Version} leaves its folder");
                }

                if (File.Exists(destination))
                {
                    throw new StepTypeException($"two catalog files install '{relative}'");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using (var from = entry.Open())
                using (var to = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    // The entry's own size is the limit: an archive that says less than it holds is cut off, and refused.
                    var copied = CopyLimited(from, to, entry.Length);
                    if (copied != entry.Length)
                    {
                        throw new StepTypeException($"an entry of {archive.Name} {archive.Version} is not the size it says");
                    }
                }

                if (!OperatingSystem.IsWindows() && (entry.ExternalAttributes >> 16 & 0x40) != 0)
                {
                    // A development interpreter or browser keeps its executable bit (Unix mode in the archive).
                    File.SetUnixFileMode(destination, File.GetUnixFileMode(destination) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
            }
        }
    }

    private ZipArchive OpenArchive(CatalogFileEntry archive)
    {
        try
        {
            return ZipFile.OpenRead(BlobPath(archive.Sha256));
        }
        catch (InvalidDataException e)
        {
            throw new StepTypeException($"the catalog file {archive.Name} {archive.Version} is not a ZIP archive", e);
        }
    }

    private static long CopyLimited(Stream from, Stream to, long limit)
    {
        var buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = from.Read(buffer, 0, (int)Math.Min(buffer.Length, limit - copied + 1))) > 0)
        {
            copied += read;
            if (copied > limit)
            {
                return copied;
            }

            to.Write(buffer, 0, read);
        }

        return copied;
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
}

/// <summary>Refuses to write more than the size a listing announced.</summary>
internal sealed class LimitedStream(Stream inner, long limit) : Stream
{
    private long written;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => written;

    public override long Position { get => written; set => throw new NotSupportedException(); }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        Count(count);
        inner.Write(buffer, offset, count);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Count(buffer.Length);
        return inner.WriteAsync(buffer, cancellationToken);
    }

    private void Count(int count)
    {
        written += count;
        if (written > limit)
        {
            throw new IOException("the file is larger than its listing says");
        }
    }
}
