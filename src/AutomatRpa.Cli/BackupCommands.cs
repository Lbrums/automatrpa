using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Protocol.Admin.V1;
using Google.Protobuf;
using Grpc.Core;

namespace AutomatRpa.Cli;

/// <summary>Backup and restore of the installation (RF-018, RNF-015, CA-018.4; provisional DEC-145), local
/// administration commands over the channel of ADR-013. The core makes the backup and writes nothing outside its
/// data folder: the CLI receives the file and writes it where the administrator says. For a restore the CLI opens the
/// recovery key with its passphrase, which never leaves this process, recovers the backup's master key from the
/// recovery copy in its manifest and sends it to the core with the file (ADR-012, decision 6).</summary>
public static class BackupCommands
{
    /// <summary>The help lines of these commands.</summary>
    public const string Help = """
          automatrpa backup create --out <new file>
          automatrpa backup restore --from <backup file> --recovery-key <recovery key file> [--replace]
            (the core must run in maintenance mode: 'automatrpa maintenance on' on Windows; asks for the recovery
             passphrase without echo, or reads it from the standard input when it is redirected; the restore is
             applied at the core's next start)
        """;

    private const int ChunkBytes = 1024 * 1024;

    /// <summary>The command of <paramref name="args"/> when it is one of these.</summary>
    /// <returns>Null when <paramref name="args"/> is not one of these commands; a command that returns
    /// <see cref="Program.Usage"/> when its options are wrong.</returns>
    public static Func<LocalAdmin.LocalAdminClient, Task<int>>? TryParse(string[] args, TextReader? input, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        switch (args)
        {
            case ["backup", "create", "--out", var file]:
                return client => Create(client, file, output, error);
            case ["backup", "restore", .. var rest]:
                var options = new Dictionary<string, string>(StringComparer.Ordinal);
                var replace = false;
                for (var i = 0; i < rest.Length; i++)
                {
                    if (rest[i] == "--replace" && !replace)
                    {
                        replace = true;
                    }
                    else if (i + 1 < rest.Length && rest[i] is "--from" or "--recovery-key" && options.TryAdd(rest[i], rest[i + 1]))
                    {
                        i++;
                    }
                    else
                    {
                        return _ => Task.FromResult(Program.Usage);
                    }
                }

                if (!options.TryGetValue("--from", out var from) || !options.TryGetValue("--recovery-key", out var key))
                {
                    return _ => Task.FromResult(Program.Usage);
                }

                var secrets = new SetupCommands.SecretReader(input ?? Console.In, error);
                return client => Restore(client, from, key, replace, secrets, output, error);
            case ["backup", ..]:
                return _ => Task.FromResult(Program.Usage);
            default:
                return null;
        }
    }

    private static async Task<int> Create(LocalAdmin.LocalAdminClient client, string file, TextWriter output, TextWriter error)
    {
        var path = Path.GetFullPath(file);
        if (File.Exists(path) || !Directory.Exists(Path.GetDirectoryName(path)))
        {
            error.WriteLine($"'{path}' already exists or its folder does not: the backup goes to a new file");
            return Program.NoInput;
        }

        BackupSummary? summary = null;
        long size = 0;
        string hash;
        try
        {
            // No deadline: the size of a backup is the size of the data folder.
            using var call = client.CreateBackup(new CreateBackupRequest());
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, ChunkBytes, useAsync: true))
            {
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await foreach (var part in call.ResponseStream.ReadAllAsync().ConfigureAwait(false))
                {
                    if (part.PartCase == BackupPart.PartOneofCase.Chunk)
                    {
                        digest.AppendData(part.Chunk.Span);
                        await target.WriteAsync(part.Chunk.Memory).ConfigureAwait(false);
                        size += part.Chunk.Length;
                    }
                    else if (part.PartCase == BackupPart.PartOneofCase.Summary)
                    {
                        summary = part.Summary;
                    }
                }

                await target.FlushAsync().ConfigureAwait(false);
                target.Flush(flushToDisk: true);
                hash = Convert.ToHexStringLower(digest.GetHashAndReset());
            }
        }
        catch
        {
            File.Delete(path);
            throw;
        }

        if (summary is null || summary.Size != size || !string.Equals(summary.Sha256, hash, StringComparison.Ordinal))
        {
            File.Delete(path);
            error.WriteLine("the backup did not arrive whole: nothing was kept");
            return AdminCommands.Failed;
        }

        output.WriteLine($"backup: {summary.BackupId}");
        output.WriteLine($"installation: {summary.InstallationName} ({summary.InstallationId})");
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"made at: {DateTimeOffset.FromUnixTimeMilliseconds(summary.CreatedAtUnixMs):yyyy-MM-ddTHH:mm:ssZ}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"files: {summary.Files}, {summary.Size} bytes"));
        output.WriteLine($"sha256: {summary.Sha256}");
        output.WriteLine($"file: {path}");
        error.WriteLine("the backup holds the run data and the installation's records as they are, and the vault's values encrypted: keep it in protected storage, apart from the recovery key; a restore needs that key file and its passphrase");
        return Program.Ok;
    }

    private static async Task<int> Restore(LocalAdmin.LocalAdminClient client, string from, string recoveryKey, bool replace, SetupCommands.SecretReader secrets,
        TextWriter output, TextWriter error)
    {
        JsonObject manifest;
        try
        {
            using var zip = ZipFile.OpenRead(from);
            var entry = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("no manifest");
            await using var stream = entry.Open();
            manifest = (await JsonNode.ParseAsync(stream).ConfigureAwait(false))!.AsObject();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException)
        {
            error.WriteLine($"'{from}' is not a backup of AutomatRPA that can be read: {e.Message}");
            return Program.NoInput;
        }

        byte[] copy;
        try
        {
            copy = Convert.FromBase64String((string)manifest["vault"]!["recoveryCopy"]!);
            output.WriteLine($"backup: {(string)manifest["backupId"]!}, made at {(string)manifest["createdAt"]!}");
            output.WriteLine($"installation: {(string)manifest["installation"]!["name"]!} ({(string)manifest["installation"]!["id"]!})");
        }
        catch (Exception e) when (e is NullReferenceException or InvalidOperationException or FormatException)
        {
            error.WriteLine($"'{from}' has a manifest without the vault's recovery copy");
            return Program.NoInput;
        }

        byte[] keyFile;
        try
        {
            keyFile = File.ReadAllBytes(recoveryKey);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"cannot read '{recoveryKey}': {e.Message}");
            return Program.NoInput;
        }

        byte[] recovered;
        using (var rsa = RSA.Create())
        {
            try
            {
                rsa.ImportEncryptedPkcs8PrivateKey(secrets.Read("recovery passphrase of the vault", confirm: false), keyFile, out _);
            }
            catch (CryptographicException)
            {
                error.WriteLine("the passphrase is wrong, or the file is not the vault's recovery key: nothing was sent");
                return AdminCommands.Failed;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(keyFile);
            }

            try
            {
                recovered = rsa.Decrypt(copy, RSAEncryptionPadding.OaepSHA256);
            }
            catch (CryptographicException)
            {
                error.WriteLine("this recovery key is not the one of the installation that made the backup: nothing was sent");
                return AdminCommands.Failed;
            }
        }

        try
        {
            // No deadline: the core checks every file and stages it.
            using var call = client.RestoreBackup();
            try
            {
                await call.RequestStream.WriteAsync(new RestoreUpload
                {
                    Header = new RestoreHeader { RecoveredMasterKey = ByteString.CopyFrom(recovered), Replace = replace },
                }).ConfigureAwait(false);
                await using (var file = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkBytes, useAsync: true))
                {
                    var buffer = new byte[ChunkBytes];
                    int read;
                    while ((read = await file.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                    {
                        await call.RequestStream.WriteAsync(new RestoreUpload { Chunk = ByteString.CopyFrom(buffer, 0, read) }).ConfigureAwait(false);
                    }
                }

                await call.RequestStream.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception ended) when (ended is RpcException or InvalidOperationException)
            {
                // The core may refuse the restore (maintenance mode, --replace) before the upload ends. The write then
                // fails without the core's reason, which the response below carries.
            }

            var restored = await call.ResponseAsync.ConfigureAwait(false);
            output.WriteLine($"staged: the backup {restored.BackupId} of {restored.InstallationName} ({restored.InstallationId})");
            error.WriteLine("'automatrpa maintenance off' applies it as the core starts. On another server, then set the TLS certificate ('automatrpa tls set-certificate'), restart the core ('automatrpa maintenance off' again), create a new promotion key and enroll the agents again (DEC-94)");
            return Program.Ok;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(recovered);
        }
    }
}
