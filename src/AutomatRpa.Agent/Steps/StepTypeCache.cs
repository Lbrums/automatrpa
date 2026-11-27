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
}

/// <summary>The step type versions on the agent's disk (RF-024, CA-024.4): each version is fetched from the core
/// once, into a folder named after its content hash, and used only when the manifest and every file match that
/// hash. A version on disk is never changed: a dispatch names the hash, so another content is another folder.
/// It also finds the program of a dispatch (DEC-89): the interpreter and the entry file for <c>python</c>, the
/// entry file for <c>executable</c>; never a command line.</summary>
/// <param name="root">The cache folder. Step processes read it and must not write it.</param>
/// <param name="source">Where the files come from.</param>
/// <param name="python">The Python interpreter of <c>python</c> step types. Until the library catalog reaches
/// the agent (RF-024, M6) it is the one the administrator names.</param>
public sealed class StepTypeCache(string root, IStepTypeSource source, string? python) : IStepProgramResolver
{
    private const string Complete = ".complete";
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
        if (File.Exists(Path.Combine(folder, Complete)))
        {
            return;
        }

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
                        await source.CopyAsync(stepType, file.Path, new Limited(stream, file.SizeBytes), cancellation).ConfigureAwait(false);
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
        return language switch
        {
            // -I: the environment and the user's site packages stay out of the step (CA-024.3).
            "python" => new StepProgram(python ?? throw new StepTypeException("this agent has no Python interpreter configured for python step types"), ["-I", file], outputs),
            "executable" => new StepProgram(file, [], outputs),
            _ => throw new StepTypeException($"the runtime '{language}' of {dispatch.StepType.Name} is not one this agent runs"),
        };
    }

    /// <summary>Refuses to write more than the size the listing announced.</summary>
    private sealed class Limited(Stream inner, long limit) : Stream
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
