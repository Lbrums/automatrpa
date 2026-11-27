using AutomatRpa.Agent.Credentials;
using AutomatRpa.Protocol.Agent.V1;
using Google.Protobuf;

namespace AutomatRpa.Agent.Attempts;

/// <summary>Uploads one file of an attempt to the core before its result (RF-010, <c>PutAttemptFile</c>).</summary>
public interface IAttemptFileUploader
{
    /// <summary>Sends the file at <paramref name="localPath"/> as <paramref name="file"/> of <paramref name="attempt"/>.</summary>
    /// <returns>ACCEPTED, or STALE when the core no longer gives the attempt to this agent.</returns>
    /// <exception cref="Grpc.Core.RpcException">The core refused the file or could not be reached.</exception>
    Task<AckStatus> UploadAsync(AttemptRef attempt, FileEntry file, string localPath, CancellationToken cancellation);
}

/// <summary><see cref="IAttemptFileUploader"/> over the agent channel, with the agent's credential (AP-03: the agent
/// calls, never the core).</summary>
public sealed class CoreAttemptFileUploader(AgentCredentialManager credentials) : IAttemptFileUploader
{
    /// <summary>Bytes per chunk: well under the 4 MiB message limit (DEC-88).</summary>
    public const int ChunkBytes = 256 * 1024;

    /// <inheritdoc />
    public Task<AckStatus> UploadAsync(AttemptRef attempt, FileEntry file, string localPath, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(file);
        return credentials.CallCoreAsync(async client =>
        {
            using var call = client.PutAttemptFile(cancellationToken: cancellation);
            await AttemptFileChunks.WriteAsync(call.RequestStream, attempt, file, localPath, cancellation).ConfigureAwait(false);
            await call.RequestStream.CompleteAsync().ConfigureAwait(false);
            return (await call.ResponseAsync.ConfigureAwait(false)).Status;
        });
    }
}

/// <summary>The chunks of one file: the first carries the attempt, the path, the size and the SHA-256.</summary>
public static class AttemptFileChunks
{
    /// <summary>Writes the file at <paramref name="localPath"/> to <paramref name="writer"/>.</summary>
    public static async Task WriteAsync(
        Grpc.Core.IAsyncStreamWriter<AttemptFileChunk> writer, AttemptRef attempt, FileEntry file, string localPath, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(file);
        var input = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, CoreAttemptFileUploader.ChunkBytes, useAsync: true);
        await using (input.ConfigureAwait(false))
        {
            var buffer = new byte[CoreAttemptFileUploader.ChunkBytes];
            long offset = 0;
            var first = true;
            while (true)
            {
                var read = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellation).ConfigureAwait(false);
                var last = read < buffer.Length;
                var chunk = new AttemptFileChunk { Offset = offset, Data = ByteString.CopyFrom(buffer, 0, read), Last = last };
                if (first)
                {
                    chunk.Attempt = attempt;
                    chunk.Path = file.Path;
                    chunk.SizeBytes = file.SizeBytes;
                    chunk.Sha256 = file.Sha256;
                    first = false;
                }

                await writer.WriteAsync(chunk, cancellation).ConfigureAwait(false);
                offset += read;
                if (last)
                {
                    return;
                }
            }
        }
    }
}
