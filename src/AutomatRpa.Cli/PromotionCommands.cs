using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Platform.Windows;
using AutomatRpa.Protocol.Admin.V1;
using Google.Protobuf;

namespace AutomatRpa.Cli;

/// <summary>The local commands of promotion between separate installations (ADR-010, decisions 3 and 4; RF-018):
/// the installation's signing key, its public part for the productions, and the origins a production imports
/// from, each pinned only after the administrator confirms its fingerprint.</summary>
public static class PromotionCommands
{
    /// <summary>The format of the public key file one installation hands to another.</summary>
    public const string KeyFileFormat = "automatrpa-promotion-key/v1";

    /// <summary>The help lines.</summary>
    public const string Help = """
          automatrpa promotion key create [--provider cng | tpm]
          automatrpa promotion key export --out <new file>
          automatrpa promotion origin add --name <name> --key-file <file> --fingerprint <sha256:...>
          automatrpa promotion origin list
          automatrpa promotion origin remove-key <sha256:...>

        """;

    /// <summary>The command of <paramref name="args"/>, or null when it is not one of these.</summary>
    /// <param name="args">The command line without the channel options.</param>
    /// <param name="service">The core's service name, whose account gets the key on Windows.</param>
    /// <param name="output">The standard output.</param>
    /// <param name="error">The standard error.</param>
    public static Func<LocalAdmin.LocalAdminClient, Task<int>>? TryParse(string[] args, string service, TextWriter output, TextWriter error) => args switch
    {
        ["promotion", "key", "create"] => client => CreateKey(client, "cng", service, output),
        ["promotion", "key", "create", "--provider", var provider and ("cng" or "tpm")] =>
            client => CreateKey(client, provider, service, output),
        ["promotion", "key", "export", "--out", var file] => client => ExportKey(client, file, output, error),
        ["promotion", "origin", "add", .. var options] when Options(options, "--name", "--key-file", "--fingerprint") is { } o =>
            client => AddOrigin(client, o["--name"], o["--key-file"], o["--fingerprint"], output, error),
        ["promotion", "origin", "list"] => client => ListOrigins(client, output),
        ["promotion", "origin", "remove-key", var keyId] when !keyId.StartsWith("--", StringComparison.Ordinal) => client => RemoveKey(client, keyId, output),
        _ => null,
    };

    private static async Task<int> CreateKey(LocalAdmin.LocalAdminClient client, string provider, string service, TextWriter output)
    {
        var request = new CreatePromotionKeyRequest();
        string? created = null;
        if (OperatingSystem.IsWindows())
        {
            // The core's virtual service account may open a machine key but not create one (DEC-118): the elevated
            // CLI creates it for that account and the core checks it.
            created = "AutomatRPA-promotion-" + Guid.CreateVersion7().ToString("N");
            var publicKey = CngEcdsaKeys.Create(created, provider, ServiceInstaller.Sid(service));
            request = new CreatePromotionKeyRequest { Provider = provider, KeyName = created, PublicKey = ByteString.CopyFrom(publicKey) };
        }

        PromotionKeyInfo key;
        try
        {
            key = await client.CreatePromotionKeyAsync(request, AdminCommands.Deadline()).ConfigureAwait(false);
        }
        catch
        {
            if (created is not null && OperatingSystem.IsWindows())
            {
                CngEcdsaKeys.Delete(created, provider);
            }

            throw;
        }

        output.WriteLine($"promotion key {Spaced(key.KeyId)} ({key.Provider}) is active");
        if (key.RetiredKeyId.Length > 0)
        {
            output.WriteLine($"the key before, {Spaced(key.RetiredKeyId)}, is retired; remove it from each production once the new one is pinned there");
        }

        return Program.Ok;
    }

    private static async Task<int> ExportKey(LocalAdmin.LocalAdminClient client, string file, TextWriter output, TextWriter error)
    {
        var key = await client.GetPromotionKeyAsync(new GetPromotionKeyRequest(), AdminCommands.Deadline()).ConfigureAwait(false);
        var json = new JsonObject
        {
            ["format"] = KeyFileFormat,
            ["installationId"] = key.InstallationId,
            ["installationName"] = key.InstallationName,
            ["keyId"] = key.KeyId,
            ["publicKey"] = Convert.ToBase64String(key.PublicKey.ToByteArray()),
        };
        try
        {
            using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(stream);
            writer.Write(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (IOException e)
        {
            error.WriteLine($"cannot write '{file}': {e.Message}");
            return AdminCommands.Failed;
        }

        output.WriteLine($"public key of '{key.InstallationName}' written to {file}");
        output.WriteLine($"fingerprint: {Spaced(key.KeyId)}");
        output.WriteLine("give the file to each production and read the fingerprint to its administrator over another channel");
        return Program.Ok;
    }

    private static async Task<int> AddOrigin(LocalAdmin.LocalAdminClient client, string name, string file, string fingerprint, TextWriter output, TextWriter error)
    {
        JsonObject json;
        byte[] publicKey;
        try
        {
            json = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new JsonException("not an object");
            publicKey = Convert.FromBase64String((string?)json["publicKey"] ?? string.Empty);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException)
        {
            error.WriteLine($"'{file}' is not a promotion key file: {e.Message}");
            return Program.NoInput;
        }

        if ((string?)json["format"] != KeyFileFormat || (string?)json["installationId"] is not { Length: > 0 } installation)
        {
            error.WriteLine($"'{file}' is not a promotion key file of format {KeyFileFormat}");
            return Program.NoInput;
        }

        // The fingerprint the administrator typed, compared with the one computed here from the key itself.
        var computed = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(publicKey));
        if (Normalize(fingerprint) != Normalize(computed))
        {
            error.WriteLine($"the fingerprint does not match: the key in the file is {Spaced(computed)}; nothing was pinned");
            return Program.Invalid;
        }

        var origin = await client.PinPromotionOriginAsync(new PinPromotionOriginRequest
        {
            Name = name,
            InstallationId = installation,
            PublicKey = ByteString.CopyFrom(publicKey),
            ConfirmedKeyId = fingerprint,
        }, AdminCommands.Deadline()).ConfigureAwait(false);
        output.WriteLine($"origin '{origin.Name}' ({origin.InstallationId}) trusts {Spaced(computed)}");
        return Program.Ok;
    }

    private static async Task<int> ListOrigins(LocalAdmin.LocalAdminClient client, TextWriter output)
    {
        var origins = await client.ListPromotionOriginsAsync(new ListPromotionOriginsRequest(), AdminCommands.Deadline()).ConfigureAwait(false);
        if (origins.Origins.Count == 0)
        {
            output.WriteLine("no origin is pinned");
        }

        foreach (var origin in origins.Origins)
        {
            output.WriteLine($"{origin.Name} ({origin.InstallationId})");
            foreach (var key in origin.Keys)
            {
                output.WriteLine($"  {Spaced(key.KeyId)} {(key.Active ? "active" : "removed")}");
            }
        }

        return Program.Ok;
    }

    private static async Task<int> RemoveKey(LocalAdmin.LocalAdminClient client, string keyId, TextWriter output)
    {
        await client.UnpinPromotionKeyAsync(new UnpinPromotionKeyRequest { KeyId = keyId }, AdminCommands.Deadline()).ConfigureAwait(false);
        output.WriteLine($"key {keyId} removed: its packages are refused from now on");
        return Program.Ok;
    }

    /// <summary>The value of each option, each given once, and no other; null otherwise.</summary>
    private static Dictionary<string, string>? Options(string[] options, params string[] names)
    {
        if (options.Length != names.Length * 2)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < options.Length; i += 2)
        {
            if (!names.Contains(options[i]) || !values.TryAdd(options[i], options[i + 1]))
            {
                return null;
            }
        }

        return values;
    }

    private static string Normalize(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[7..];
        }

        return new string([.. trimmed.Where(c => !char.IsWhiteSpace(c) && c != ':').Select(char.ToLowerInvariant)]);
    }

    /// <summary>A fingerprint in groups of eight, easier to read aloud (ADR-010).</summary>
    private static string Spaced(string keyId)
    {
        var hex = Normalize(keyId);
        return "sha256:" + string.Join(' ', Enumerable.Range(0, (hex.Length + 7) / 8).Select(i => hex.Substring(i * 8, Math.Min(8, hex.Length - (i * 8)))));
    }
}
