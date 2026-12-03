using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.StepTypes;
using AutomatRpa.Agent.Attempts;
using AutomatRpa.Agent.Credentials;
using AutomatRpa.Protocol.Agent.V1;
using Grpc.Core;

namespace AutomatRpa.Agent.Steps;

/// <summary>Where the agent gets the files of a step type version: the core, over the agent channel (Q-AG.3,
/// DEC-88), always asked by the agent (AP-03).</summary>
public interface IStepTypeSource
{
    /// <summary>The manifest and the file list of a version.</summary>
    Task<StepTypeFiles> ListAsync(StepTypeRef stepType, CancellationToken cancellation);

    /// <summary>Copies a file of a version to <paramref name="destination"/>.</summary>
    /// <returns>The SHA-256 the core announced on the last chunk.</returns>
    Task<string> CopyAsync(StepTypeRef stepType, string path, Stream destination, CancellationToken cancellation);

    /// <summary>The catalog files of a version (RF-024): none from a source without the catalog.</summary>
    Task<IReadOnlyList<CatalogFileEntry>> LibrariesAsync(StepTypeRef stepType, CancellationToken cancellation) =>
        Task.FromResult<IReadOnlyList<CatalogFileEntry>>([]);

    /// <summary>Copies a catalog file of a version to <paramref name="destination"/>.</summary>
    Task CopyLibraryAsync(StepTypeRef stepType, string sha256, Stream destination, CancellationToken cancellation) =>
        throw new NotSupportedException("this source has no catalog files");
}

/// <summary><see cref="IStepTypeSource"/> over the agent channel, with the agent's credential.</summary>
public sealed class CoreStepTypeSource(AgentCredentialManager credentials) : IStepTypeSource
{
    /// <inheritdoc />
    public Task<StepTypeFiles> ListAsync(StepTypeRef stepType, CancellationToken cancellation) =>
        credentials.CallCoreAsync(client => client.GetStepTypeFilesAsync(stepType, cancellationToken: cancellation).ResponseAsync);

    /// <inheritdoc />
    public Task<string> CopyAsync(StepTypeRef stepType, string path, Stream destination, CancellationToken cancellation) =>
        credentials.CallCoreAsync(async client =>
        {
            using var call = client.GetStepTypeFile(new StepTypeFileRequest { StepType = stepType, Path = path }, cancellationToken: cancellation);
            var sha256 = string.Empty;
            await foreach (var chunk in call.ResponseStream.ReadAllAsync(cancellation).ConfigureAwait(false))
            {
                await destination.WriteAsync(chunk.Data.Memory, cancellation).ConfigureAwait(false);
                if (chunk.Last)
                {
                    sha256 = chunk.Sha256;
                }
            }

            return sha256;
        });

    /// <inheritdoc />
    public Task<IReadOnlyList<CatalogFileEntry>> LibrariesAsync(StepTypeRef stepType, CancellationToken cancellation) =>
        credentials.CallCoreAsync<IReadOnlyList<CatalogFileEntry>>(async client =>
            [.. (await client.GetStepTypeLibrariesAsync(stepType, cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false)).Files]);

    /// <inheritdoc />
    public Task CopyLibraryAsync(StepTypeRef stepType, string sha256, Stream destination, CancellationToken cancellation) =>
        credentials.CallCoreAsync(async client =>
        {
            using var call = client.GetCatalogFile(new CatalogFileRequest { StepType = stepType, Sha256 = sha256 }, cancellationToken: cancellation);
            await foreach (var chunk in call.ResponseStream.ReadAllAsync(cancellation).ConfigureAwait(false))
            {
                await destination.WriteAsync(chunk.Data.Memory, cancellation).ConfigureAwait(false);
            }

            return true;
        });
}

/// <summary>The step type versions on the agent's disk (RF-024, CA-024.4): each version is fetched from the core
/// once, into a folder named after its content hash, and used only when the manifest and every file match that
/// hash. A version on disk is never changed: a dispatch names the hash, so another content is another folder.
/// It also finds the program of a dispatch (DEC-89): the interpreter and the entry file for <c>python</c>, the
/// entry file for <c>executable</c>; never a command line.</summary>
/// <param name="root">The cache folder. Step processes read it and must not write it.</param>
/// <param name="source">Where the files come from.</param>
/// <param name="python">The Python interpreter of <c>python</c> step types whose version has no cataloged
/// interpreter: the one the administrator names (P-12).</param>
public sealed class StepTypeCache(string root, IStepTypeSource source, string? python) : IStepProgramResolver
{
    private const string Complete = ".complete";
    private const string LibrariesFile = "libraries.json";
    private readonly CatalogEnvironments catalog = new(Path.Combine(root, "catalog"), source);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);

    /// <summary>The folder of a content hash.</summary>
    private string Folder(string contentHash) =>
        Path.Combine(root, Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(contentHash))));

    /// <summary>Makes the version of <paramref name="stepType"/> present on disk, fetching it when needed.</summary>
    /// <exception cref="StepTypeException">The core does not have it, or what it sent does not match the hash.</exception>
    public async Task EnsureAsync(StepTypeRef stepType, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(stepType);
        if (!stepType.ContentHash.StartsWith("sha256:", StringComparison.Ordinal))
        {
            throw new StepTypeException($"the dispatch names no content hash for {stepType.Name} {stepType.Version}");
        }

        var folder = Folder(stepType.ContentHash);
        if (!File.Exists(Path.Combine(folder, Complete)))
        {
            var gate = gates.GetOrAdd(stepType.ContentHash, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                if (!File.Exists(Path.Combine(folder, Complete)))
                {
                    await FetchAsync(stepType, folder, cancellation).ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        // Its environment from the catalog (RF-024): built once per set of files, checked before it is built.
        await catalog.EnsureAsync(stepType, Libraries(folder), cancellation).ConfigureAwait(false);
    }

    private static IReadOnlyList<CatalogFileEntry> Libraries(string folder)
    {
        var path = Path.Combine(folder, LibrariesFile);
        return File.Exists(path) ? CatalogEnvironments.Deserialize(File.ReadAllText(path)) : [];
    }

    private async Task FetchAsync(StepTypeRef stepType, string folder, CancellationToken cancellation)
    {
        StepTypeFiles listing;
        try
        {
            listing = await source.ListAsync(stepType, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CredentialException or RpcException)
        {
            throw new StepTypeException($"the core did not give the step type {stepType.Name} {stepType.Version}: {e.Message}", e);
        }

        var files = listing.Files.Select(f => new StepTypeFile(f.Path, f.Sha256, f.SizeBytes)).ToList();
        if (files.Any(f => StepTypeContent.PathProblem(f.Path) is not null || f.SizeBytes < 0)
            || files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count
            || StepTypeContent.Hash(listing.ManifestJson, files) != stepType.ContentHash)
        {
            throw new StepTypeException($"the files of {stepType.Name} {stepType.Version} do not match the content hash of the dispatch (CA-024.4)");
        }

        var libraries = await catalog.ListAsync(stepType, cancellation).ConfigureAwait(false);

        var staging = folder + "." + Guid.NewGuid().ToString("N") + ".fetch";
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(staging, "files")).FullName;
            foreach (var file in files)
            {
                var target = Path.GetFullPath(Path.Combine(content, file.Path.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(content + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new StepTypeException($"'{file.Path}' leaves the folder of the step type");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string hash;
                long size;
                await using (var stream = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    try
                    {
                        await source.CopyAsync(stepType, file.Path, new LimitedStream(stream, file.SizeBytes), cancellation).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is CredentialException or RpcException or IOException)
                    {
                        throw new StepTypeException($"the file '{file.Path}' of {stepType.Name} {stepType.Version} did not arrive: {e.Message}", e);
                    }

                    await stream.FlushAsync(cancellation).ConfigureAwait(false);
                    size = stream.Length;
                    stream.Position = 0;
                    hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false));
                }

                // The agent's own hash of what is on its disk, never the one a message says (CA-024.4).
                if (size != file.SizeBytes || hash != file.Sha256)
                {
                    throw new StepTypeException($"the file '{file.Path}' of {stepType.Name} {stepType.Version} does not match its hash (CA-024.4)");
                }
            }

            await File.WriteAllTextAsync(Path.Combine(staging, "manifest.json"), listing.ManifestJson, cancellation).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(staging, LibrariesFile), CatalogEnvironments.Serialize(libraries), cancellation).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(staging, Complete), stepType.ContentHash, cancellation).ConfigureAwait(false);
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
    }

    /// <inheritdoc />
    /// <exception cref="StepTypeException">The version is not on disk, or its manifest names no usable program.</exception>
    public StepProgram Resolve(Dispatch dispatch)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        var folder = Folder(dispatch.StepType.ContentHash);
        if (!File.Exists(Path.Combine(folder, Complete)))
        {
            throw new StepTypeException($"the step type {dispatch.StepType.Name} {dispatch.StepType.Version} is not on this agent");
        }

        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json"))) as JsonObject;
        var entry = (manifest?["entry_point"] as JsonObject)?["path"]?.GetValue<string>();
        var language = (manifest?["runtime"] as JsonObject)?["language"]?.GetValue<string>();
        if (entry is null || StepTypeContent.PathProblem(entry) is not null)
        {
            throw new StepTypeException($"the manifest of {dispatch.StepType.Name} {dispatch.StepType.Version} names no entry point");
        }

        var file = Path.Combine(folder, "files", entry.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(file))
        {
            throw new StepTypeException($"the entry point '{entry}' of {dispatch.StepType.Name} {dispatch.StepType.Version} is not among its files");
        }

        var outputs = (manifest?["outputs"] as JsonObject)?
            .Where(o => o.Value is JsonObject d && d["type"] is JsonValue)
            .ToDictionary(o => o.Key, o => (string?)o.Value!["type"] ?? string.Empty, StringComparer.Ordinal);
        var libraries = Libraries(folder);
        return language switch
        {
            // -I: the environment and the user's site packages stay out of the step (CA-024.3); the bootstrap puts the
            // entry's folder on the path after the standard library (DEC-160).
            "python" when libraries.Count == 0 => new StepProgram(python ?? throw new StepTypeException("this agent has no Python interpreter configured for python step types"), ["-I", catalog.Bootstrap, string.Empty, file], outputs),
            // With the catalog: -S also leaves out the interpreter's site packages; the step sees the standard library
            // and its own libraries only, from a folder it cannot write (CA-024.3).
            "python" => CatalogProgram(catalog.Resolve(libraries), file, outputs),
            "executable" => new StepProgram(file, [], outputs),
            _ => throw new StepTypeException($"the runtime '{language}' of {dispatch.StepType.Name} is not one this agent runs"),
        };
    }

    private StepProgram CatalogProgram(CatalogEnvironment environment, string file, IReadOnlyDictionary<string, string>? outputs) =>
        new(environment.Interpreter ?? python ?? throw new StepTypeException("this agent has no Python interpreter configured for python step types"),
            ["-I", "-S", catalog.Bootstrap, environment.Site ?? string.Empty, file], outputs, environment.Browsers);
}

/// <summary>A step type version cannot be used: the start of the attempt is refused (ADR-007, rule 9).</summary>
public sealed class StepTypeException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Makes the step type of a dispatch present before the inner launcher starts its process.</summary>
public sealed class StepTypeFetchingLauncher(StepTypeCache cache, IStepLauncher inner) : IStepLauncher
{
    /// <inheritdoc />
    public async Task<IStepProcess> StartAsync(Dispatch dispatch, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        await cache.EnsureAsync(dispatch.StepType, cancellation).ConfigureAwait(false);
        return await inner.StartAsync(dispatch, cancellation).ConfigureAwait(false);
    }
}
