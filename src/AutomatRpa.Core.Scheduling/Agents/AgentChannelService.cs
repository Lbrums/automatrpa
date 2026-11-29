using System.Collections.Concurrent;
using System.Threading.Channels;
using AutomatRpa.Abstractions.Attempts;
using AutomatRpa.Abstractions.StepTypes;
using AutomatRpa.Protocol.Agent.V1;
using Grpc.Core;

namespace AutomatRpa.Core.Scheduling.Agents;

/// <summary>The gRPC side of the agent channel (ADR-007 Part 1, DEC-56): one bidirectional stream per agent
/// session, opened by the agent (AP-03), over the transport the host configures with mutual TLS. Each stream is
/// handed to <see cref="AgentSessionHub"/>; replies, dispatches and cancels go back on the same stream, one write
/// at a time.</summary>
/// <param name="hub">The session logic.</param>
/// <param name="fingerprintOf">The fingerprint of the client certificate the transport authenticated, or null when
/// there is none. The host reads it from the TLS connection; a message never carries it (T-01).</param>
/// <param name="credentials">Enrollment, renewal and revocation of agent credentials (DEC-94); null refuses
/// <c>Enroll</c> and <c>RenewCredential</c> as unimplemented.</param>
/// <param name="stepTypes">The step type files of the catalog (RF-024, Q-AG.3); null refuses the two file calls
/// as unimplemented.</param>
/// <param name="files">Where the files of attempts wait for their results (RF-010); null refuses
/// <c>PutAttemptFile</c> as unimplemented.</param>
public sealed class AgentChannelService(
    AgentSessionHub hub, Func<ServerCallContext, string?> fingerprintOf, AgentCredentials? credentials = null, IStepTypeFiles? stepTypes = null,
    IAttemptFileStore? files = null)
    : AgentChannel.AgentChannelBase
{
    private readonly ConcurrentDictionary<string, Stream> streams = new(StringComparer.Ordinal);

    /// <summary>The agents with an open stream on this core.</summary>
    public IReadOnlyCollection<string> ConnectedAgents => [.. streams.Keys];

    /// <inheritdoc />
    public override async Task Connect(IAsyncStreamReader<AgentMessage> requestStream, IServerStreamWriter<CoreMessage> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var cancellation = context.CancellationToken;
        if (!await requestStream.MoveNext(cancellation).ConfigureAwait(false))
        {
            return;
        }

        var fingerprint = fingerprintOf(context);
        var outcome = hub.Open(fingerprint ?? string.Empty, requestStream.Current);
        var stream = new Stream(responseStream, CancellationTokenSource.CreateLinkedTokenSource(cancellation));
        if (outcome.Superseded is { } old && streams.TryGetValue(old.AgentId, out var previous))
        {
            // Q-AG.5: the old stream gets its Reject and ends; its attempts are covered by the new Hello.
            await previous.TrySendAsync([outcome.SupersededReply!]).ConfigureAwait(false);
            await previous.EndAsync().ConfigureAwait(false);
        }

        await stream.TrySendAsync(outcome.Replies).ConfigureAwait(false);
        if (outcome.Session is not { } session)
        {
            stream.Dispose();
            return;
        }

        stream.Session = session;
        streams[session.AgentId] = stream;
        // The messages are handled in order on a worker of their own; the reader answers each heartbeat as it
        // reads it, so a backlog of results and logs never delays the acknowledgement (rules 2 and 3, DEC-155).
        var queue = Channel.CreateBounded<AgentMessage>(new BoundedChannelOptions(WorkQueueLength) { SingleReader = true, SingleWriter = true });
        var worker = HandleAsync(queue.Reader, session, stream);
        try
        {
            while (session.IsOpen && await requestStream.MoveNext(stream.Ended.Token).ConfigureAwait(false))
            {
                var message = requestStream.Current;
                if (message.BodyCase == AgentMessage.BodyOneofCase.Heartbeat
                    && !await stream.TrySendAsync(hub.Acknowledge(session, message.Heartbeat)).ConfigureAwait(false))
                {
                    break;
                }

                await queue.Writer.WriteAsync(message, stream.Ended.Token).ConfigureAwait(false);
            }

            queue.Writer.TryComplete();
            await worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The stream ended: the call was cancelled, superseded or the agent was lost.
        }
        catch (IOException)
        {
            // The connection broke; the agent reconnects and reconciles (rule 8).
        }
        finally
        {
            queue.Writer.TryComplete();
            await stream.EndAsync().ConfigureAwait(false);
            await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            streams.TryRemove(new KeyValuePair<string, Stream>(session.AgentId, stream));
            hub.Close(session);
            stream.Dispose();
        }
    }

    /// <summary>How many messages of an agent may wait to be handled; a full queue pauses the read.</summary>
    private const int WorkQueueLength = 1024;

    /// <summary>Handles the agent's messages in the order they came and writes the answers. A failed write ends the
    /// stream.</summary>
    private async Task HandleAsync(ChannelReader<AgentMessage> queue, AgentSession session, Stream stream)
    {
        await Task.Yield();
        try
        {
            while (await queue.WaitToReadAsync(stream.Ended.Token).ConfigureAwait(false))
            {
                while (session.IsOpen && queue.TryRead(out var message))
                {
                    if (!await stream.TrySendAsync(hub.Receive(session, message)).ConfigureAwait(false))
                    {
                        await stream.EndAsync().ConfigureAwait(false);
                        return;
                    }
                }

                if (!session.IsOpen)
                {
                    await stream.EndAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The stream ended.
        }
        catch
        {
            await stream.EndAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>DEC-94, rule 3: the only call that accepts a client certificate the core does not know. Every
    /// refusal gets the same answer.</remarks>
    public override Task<EnrollResponse> Enroll(EnrollRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var service = credentials ?? throw new RpcException(new Status(StatusCode.Unimplemented, "enrollment is not available on this core"));
        var fingerprint = fingerprintOf(context) ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "enrollment needs the agent's client certificate"));
        var agent = service.Enroll(request.Code, fingerprint, request.Name, request.AgentVersion)
            ?? throw new RpcException(new Status(StatusCode.PermissionDenied, "the enrollment was refused: ask the administrator for a new code"));
        return Task.FromResult(new EnrollResponse { AgentId = agent.AgentId, Environment = agent.Environment, ExpiresAtUnixMs = agent.ExpiresAt.ToUnixTimeMilliseconds() });
    }

    /// <inheritdoc />
    /// <remarks>DEC-94, rule 5: the agent is the one of the connection's certificate, never a message field.</remarks>
    public override Task<RenewCredentialResponse> RenewCredential(RenewCredentialRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var service = credentials ?? throw new RpcException(new Status(StatusCode.Unimplemented, "renewal is not available on this core"));
        var fingerprint = fingerprintOf(context) ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "renewal needs the agent's client certificate"));
        var expires = service.Renew(fingerprint, request.Certificate.ToByteArray(), request.Proof.ToByteArray())
            ?? throw new RpcException(new Status(StatusCode.PermissionDenied, "the renewal was refused"));
        return Task.FromResult(new RenewCredentialResponse { ExpiresAtUnixMs = expires.ToUnixTimeMilliseconds() });
    }

    /// <summary>Chunk size of <c>GetStepTypeFile</c>: well under the 4 MiB message limit (DEC-88).</summary>
    public const int FileChunkBytes = 256 * 1024;

    /// <inheritdoc />
    /// <remarks>Q-AG.3: the agent asks, never the core (AP-03). The agent is the one of the connection's
    /// certificate, and it reads only the step types of its own environment (RF-026).</remarks>
    public override Task<StepTypeFiles> GetStepTypeFiles(StepTypeRef request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var (catalog, environmentId) = FileCaller(context);
        var listing = catalog.Listing(environmentId, request.Name, request.Version)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "the environment has no such step type version"));
        var files = new StepTypeFiles
        {
            StepType = new StepTypeRef { Name = listing.Name, Version = listing.Version, ContentHash = listing.ContentHash },
            ManifestJson = listing.ManifestJson,
        };
        files.Files.AddRange(listing.Files.Select(f => new FileEntry { Path = f.Path, Sha256 = f.Sha256, SizeBytes = f.SizeBytes }));
        return Task.FromResult(files);
    }

    /// <inheritdoc />
    public override async Task GetStepTypeFile(StepTypeFileRequest request, IServerStreamWriter<FileChunk> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var (catalog, environmentId) = FileCaller(context);
        var opened = catalog.Open(environmentId, request.StepType?.Name ?? string.Empty, request.StepType?.Version ?? string.Empty, request.Path)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "the step type version has no such file"));
        await WriteChunksAsync(opened.Content, opened.File.SizeBytes, opened.File.Sha256, responseStream, context.CancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>RF-024, CA-024.3: the catalog files of a version of the calling agent's environment, nothing else;
    /// a core whose catalog module does not offer them answers Unimplemented, as an older core does.</remarks>
    public override Task<StepTypeLibraries> GetStepTypeLibraries(StepTypeRef request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var (catalog, environmentId) = LibraryCaller(context);
        var found = catalog.Libraries(environmentId, request.Name, request.Version)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "the environment has no such step type version"));
        var reply = new StepTypeLibraries { StepType = request };
        reply.Files.AddRange(found.Select(l => new CatalogFileEntry { Kind = l.Kind, Name = l.Name, Version = l.Version, Sha256 = l.Sha256, SizeBytes = l.SizeBytes }));
        return Task.FromResult(reply);
    }

    /// <inheritdoc />
    /// <remarks>CA-024.4: the catalog checks the stored bytes against the entry's hash before it serves them, and a
    /// damaged file is refused with DataLoss; the agent checks them again on its side.</remarks>
    public override async Task GetCatalogFile(CatalogFileRequest request, IServerStreamWriter<FileChunk> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var (catalog, environmentId) = LibraryCaller(context);
        (System.IO.Stream Content, StepTypeLibrary Library)? opened;
        try
        {
            opened = catalog.OpenLibrary(environmentId, request.StepType?.Name ?? string.Empty, request.StepType?.Version ?? string.Empty, request.Sha256);
        }
        catch (InvalidDataException damaged)
        {
            throw new RpcException(new Status(StatusCode.DataLoss, damaged.Message));
        }

        if (opened is not { } file)
        {
            throw new RpcException(new Status(StatusCode.NotFound, "the step type version needs no such catalog file"));
        }

        await WriteChunksAsync(file.Content, file.Library.SizeBytes, file.Library.Sha256, responseStream, context.CancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteChunksAsync(System.IO.Stream source, long size, string sha256, IServerStreamWriter<FileChunk> responseStream, CancellationToken cancellation)
    {
        await using var content = source;
        var buffer = new byte[FileChunkBytes];
        long offset = 0;
        while (true)
        {
            var read = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellation).ConfigureAwait(false);
            var last = offset + read >= size || read == 0;
            await responseStream.WriteAsync(new FileChunk
            {
                Offset = offset,
                Data = Google.Protobuf.ByteString.CopyFrom(buffer, 0, read),
                Last = last,
                Sha256 = last ? sha256 : string.Empty,
                SizeBytes = offset == 0 ? size : 0,
            }, cancellation).ConfigureAwait(false);
            offset += read;
            if (last)
            {
                return;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>RF-010, CA-010.3: the agent is the one of the connection's certificate (T-01), and only the current
    /// attempt of that agent takes files (rule 6). The size and SHA-256 come on the first chunk; the offsets follow
    /// each other; the store checks the bytes against them before it keeps the file.</remarks>
    public override async Task<AttemptFileAck> PutAttemptFile(IAsyncStreamReader<AttemptFileChunk> requestStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(context);
        var store = files ?? throw new RpcException(new Status(StatusCode.Unimplemented, "attempt files are not available on this core"));
        var service = credentials ?? throw new RpcException(new Status(StatusCode.Unimplemented, "attempt files are not available on this core"));
        var fingerprint = fingerprintOf(context) ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "the call needs the agent's client certificate"));
        var agent = service.Authenticate(fingerprint) ?? throw new RpcException(new Status(StatusCode.PermissionDenied, "no agent credential in force has this certificate"));
        var cancellation = context.CancellationToken;
        if (!await requestStream.MoveNext(cancellation).ConfigureAwait(false) || requestStream.Current.Attempt is null)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "the first chunk names the attempt and the file"));
        }

        var first = requestStream.Current;
        var key = new AttemptKey(first.Attempt.AttemptId, first.Attempt.DispatchSeq);
        if (!hub.OwnsAttempt(agent.AgentId, key))
        {
            return new AttemptFileAck { Status = AckStatus.Stale };
        }

        var status = await store.PutAsync(key, first.Path, first.SizeBytes, first.Sha256, Chunks(first, requestStream, cancellation), cancellation).ConfigureAwait(false);
        return status switch
        {
            AttemptFileStatus.Accepted => new AttemptFileAck { Status = AckStatus.Accepted },
            AttemptFileStatus.Stale => new AttemptFileAck { Status = AckStatus.Stale },
            AttemptFileStatus.TooLarge => throw new RpcException(new Status(StatusCode.ResourceExhausted, "the file goes over the attempt file limits")),
            _ => throw new RpcException(new Status(StatusCode.InvalidArgument, "the file does not match its path rule, size or SHA-256")),
        };
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Chunks(
        AttemptFileChunk first, IAsyncStreamReader<AttemptFileChunk> rest, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation)
    {
        var chunk = first;
        long expected = 0;
        while (true)
        {
            if (chunk.Offset != expected)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "the chunks of a file follow each other without gaps"));
            }

            expected += chunk.Data.Length;
            yield return chunk.Data.Memory;
            if (chunk.Last)
            {
                yield break;
            }

            if (!await rest.MoveNext(cancellation).ConfigureAwait(false))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "the file ended without its last chunk"));
            }

            chunk = rest.Current;
        }
    }

    private (IStepTypeLibraries Catalog, string EnvironmentId) LibraryCaller(ServerCallContext context)
    {
        var (catalog, environmentId) = FileCaller(context);
        return catalog is IStepTypeLibraries libraries
            ? (libraries, environmentId)
            : throw new RpcException(new Status(StatusCode.Unimplemented, "catalog files are not available on this core"));
    }

    private (IStepTypeFiles Catalog, string EnvironmentId) FileCaller(ServerCallContext context)
    {
        var catalog = stepTypes ?? throw new RpcException(new Status(StatusCode.Unimplemented, "step type files are not available on this core"));
        var service = credentials ?? throw new RpcException(new Status(StatusCode.Unimplemented, "step type files are not available on this core"));
        var fingerprint = fingerprintOf(context) ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "the call needs the agent's client certificate"));
        var agent = service.Authenticate(fingerprint) ?? throw new RpcException(new Status(StatusCode.PermissionDenied, "no agent credential in force has this certificate"));
        return (catalog, agent.EnvironmentId);
    }

    /// <summary>Revokes the agent's credentials and ends its open session with <c>CREDENTIAL_REVOKED</c>, at once
    /// (CA-012.1, DEC-94 rule 6).</summary>
    /// <returns>False when the agent does not exist.</returns>
    public async Task<bool> RevokeAsync(string agentId, AutomatRpa.Abstractions.Audit.AuditActor actor)
    {
        var service = credentials ?? throw new InvalidOperationException("credentials are not available on this core");
        if (!service.Revoke(agentId, actor))
        {
            return false;
        }

        if (streams.TryGetValue(agentId, out var stream))
        {
            if (stream.Session is { } session)
            {
                // Closed first, so no dispatch goes out between the revocation and the end of the stream.
                hub.Close(session);
            }

            await stream.TrySendAsync([Rejected.Reject(RejectReason.CredentialRevoked, "the agent's credential was revoked")]).ConfigureAwait(false);
            await stream.EndAsync().ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Sends <paramref name="message"/> to the agent's open stream.</summary>
    /// <returns>False when the agent has no open stream or the write failed.</returns>
    public Task<bool> SendAsync(string agentId, CoreMessage message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(message);
        return streams.TryGetValue(agentId, out var stream) ? stream.TrySendAsync([message]) : Task.FromResult(false);
    }

    /// <summary>Records a new attempt of <paramref name="stepRunId"/> for <paramref name="agentId"/> and sends the
    /// dispatch on its stream (rule 6: recorded before it is sent).</summary>
    /// <returns>False when the agent has no open session or the write failed; the attempt then waits for the
    /// agent to come back (rule 8) or to be lost (rule 2).</returns>
    public Task<bool> DispatchAsync(string agentId, string stepRunId, AutomatRpa.Protocol.Agent.V1.Dispatch content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(content);
        if (!streams.TryGetValue(agentId, out var stream) || stream.Session is not { IsOpen: true } session)
        {
            return Task.FromResult(false);
        }

        return stream.TrySendAsync([hub.Dispatch(session, stepRunId, content)]);
    }

    /// <summary>Sends a cancel for the live attempt of <paramref name="stepRunId"/> to its agent, when that agent's
    /// stream is open.</summary>
    /// <returns>False when the step has no live attempt or its agent is not connected.</returns>
    public Task<bool> CancelAsync(string stepRunId, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepRunId);
        var code = reason switch
        {
            "cancel_requested" => CancelReason.Requested,
            "sibling_failed" => CancelReason.SiblingFailed,
            _ => CancelReason.RunTimeout,
        };
        if (hub.Cancel(stepRunId, code) is not { } cancel || !streams.TryGetValue(cancel.AgentId, out var stream) || stream.Session is not { IsOpen: true })
        {
            return Task.FromResult(false);
        }

        return stream.TrySendAsync([cancel.Message]);
    }

    /// <summary>Marks silent agents as lost (rule 2) and ends their streams.</summary>
    /// <returns>The agents marked lost.</returns>
    public async Task<IReadOnlyList<string>> CheckLostAsync()
    {
        var lost = hub.CheckLost();
        foreach (var agent in lost)
        {
            if (streams.TryRemove(agent, out var stream))
            {
                await stream.EndAsync().ConfigureAwait(false);
            }
        }

        return lost;
    }

    /// <summary>One open stream: the writer, its write lock and the token that ends the read loop.</summary>
    private sealed class Stream(IServerStreamWriter<CoreMessage> writer, CancellationTokenSource ended) : IDisposable
    {
        private readonly SemaphoreSlim writing = new(1, 1);

        public void Dispose()
        {
            writing.Dispose();
            Ended.Dispose();
        }

        public CancellationTokenSource Ended { get; } = ended;

        public AgentSession? Session { get; set; }

        /// <summary>Ends the read loop of the stream; nothing to do when it already ended.</summary>
        public async Task EndAsync()
        {
            try
            {
                await Ended.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The stream already ended and released its token.
            }
        }

        public async Task<bool> TrySendAsync(IReadOnlyList<CoreMessage> messages)
        {
            if (messages.Count == 0)
            {
                return true;
            }

            await writing.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var message in messages)
                {
                    await writer.WriteAsync(message).ConfigureAwait(false);
                }

                return true;
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or OperationCanceledException or RpcException)
            {
                return false;
            }
            finally
            {
                writing.Release();
            }
        }
    }
}
