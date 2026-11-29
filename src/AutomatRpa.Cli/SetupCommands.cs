using System.Globalization;
using System.Text;
using AutomatRpa.Protocol.Admin.V1;
using Google.Protobuf;
using Grpc.Core;

namespace AutomatRpa.Cli;

/// <summary>The initial setup and the TLS certificate of the core (RF-018, UC-07): local administration commands
/// over the channel of ADR-013. Secrets are never arguments (CA-018.3): the administrator's password, the recovery
/// passphrase and the password of the certificate file are typed without echo, or come one per line on the
/// standard input when it is redirected.</summary>
public static class SetupCommands
{
    /// <summary>The help lines of these commands.</summary>
    public const string Help = """
          automatrpa setup --name <installation name> --mode production|development|mixed --admin <user name>
                           [--admin-name <display name>] (--tls-pfx <file> | --tls-self-signed <name>[,<name>...])
                           --recovery-key-out <new file>
            (asks for the administrator's password, the recovery passphrase and, with --tls-pfx, the file's
             password; they are not echoed. With the standard input redirected they are read from it, one per
             line, in that order)
          automatrpa tls set-certificate (--tls-pfx <file> | --tls-self-signed <name>[,<name>...])
        """;

    /// <summary>The command of <paramref name="args"/> when it is one of these, ready to run on the channel.</summary>
    /// <returns>Null when <paramref name="args"/> is not one of these commands; a command that returns
    /// <see cref="Program.Usage"/> when its options are wrong.</returns>
    public static Func<LocalAdmin.LocalAdminClient, Task<int>>? TryParse(string[] args, TextReader? input, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        var setup = args is ["setup", ..];
        if (!setup && args is not ["tls", "set-certificate", ..])
        {
            return null;
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] known = setup ? ["--name", "--mode", "--admin", "--admin-name", "--tls-pfx", "--tls-self-signed", "--recovery-key-out"] : ["--tls-pfx", "--tls-self-signed"];
        for (var i = setup ? 1 : 2; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || !known.Contains(args[i], StringComparer.Ordinal) || !options.TryAdd(args[i], args[i + 1]))
            {
                return _ => Task.FromResult(Program.Usage);
            }
        }

        var hasTls = options.ContainsKey("--tls-pfx") != options.ContainsKey("--tls-self-signed");
        if (!hasTls || (setup && !(options.ContainsKey("--name") && options.ContainsKey("--mode") && options.ContainsKey("--admin") && options.ContainsKey("--recovery-key-out"))))
        {
            return _ => Task.FromResult(Program.Usage);
        }

        var secrets = new SecretReader(input ?? Console.In, error);
        return setup ? client => Setup(client, options, secrets, output, error) : client => SetCertificate(client, options, secrets, output, error);
    }

    private static async Task<int> Setup(LocalAdmin.LocalAdminClient client, Dictionary<string, string> options, SecretReader secrets, TextWriter output, TextWriter error)
    {
        var recoveryFile = Path.GetFullPath(options["--recovery-key-out"]);
        if (File.Exists(recoveryFile) || !Directory.Exists(Path.GetDirectoryName(recoveryFile)))
        {
            error.WriteLine($"'{recoveryFile}' already exists or its folder does not: the recovery key goes to a new file");
            return Program.NoInput;
        }

        var request = new InitialSetupRequest
        {
            InstallationName = options["--name"],
            Mode = options["--mode"],
            AdminUsername = options["--admin"],
            AdminDisplayName = options.GetValueOrDefault("--admin-name", options["--admin"]),
            AdminPassword = secrets.Read($"password of the administrator '{options["--admin"]}'", confirm: true),
            RecoveryPassphrase = secrets.Read("recovery passphrase of the vault (at least 16 characters; keep it apart from the recovery file)", confirm: true),
        };
        if (Tls(options, secrets, error) is not { } tls)
        {
            return Program.NoInput;
        }

        request.Tls = tls;
        if (secrets.Mismatch)
        {
            error.WriteLine("the two entries differ: nothing was sent");
            return Program.Usage;
        }

        // No deadline: the setup creates RSA-3072 keys and hashes the password, and once the core commits it, its
        // response holds the only copy of the recovery key; a deadline would throw it away.
        var response = await client.InitialSetupAsync(request).ConfigureAwait(false);
        var bytes = response.RecoveryKeyFile.ToByteArray();
        try
        {
            using var file = new FileStream(recoveryFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The key exists only in this process now: losing it would leave the vault without recovery.
            error.WriteLine($"cannot write '{recoveryFile}' ({e.Message}); the recovery key follows, save it as a file (base64):");
            error.WriteLine(Convert.ToBase64String(bytes));
        }

        output.WriteLine($"installation: {response.InstallationId} ({request.Mode})");
        output.WriteLine($"environments: {string.Join(", ", response.Environments)}");
        output.WriteLine($"administrator: {request.AdminUsername}");
        Describe(response.Tls, output);
        output.WriteLine($"vault: {response.VaultId}");
        output.WriteLine($"recovery key: {recoveryFile}");
        error.WriteLine("move the recovery key file off this server and keep it offline, apart from its passphrase: without both, a lost server loses every secret of the vault (ADR-012)");
        return Program.Ok;
    }

    private static async Task<int> SetCertificate(LocalAdmin.LocalAdminClient client, Dictionary<string, string> options, SecretReader secrets, TextWriter output, TextWriter error)
    {
        if (Tls(options, secrets, error) is not { } tls)
        {
            return Program.NoInput;
        }

        var certificate = await client.SetTlsCertificateAsync(new SetTlsCertificateRequest { Tls = tls }, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(60))).ConfigureAwait(false);
        Describe(certificate, output);
        error.WriteLine("the core serves the new certificate after its next restart; agents pin the key, so a new key needs their enrollment again (DEC-94)");
        return Program.Ok;
    }

    private static void Describe(TlsCertificate certificate, TextWriter output)
    {
        output.WriteLine($"tls certificate: {certificate.Subject}{(certificate.SelfSigned ? " (self-signed)" : string.Empty)}");
        output.WriteLine($"tls key fingerprint: {certificate.KeyFingerprint}");
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"tls valid until: {DateTimeOffset.FromUnixTimeMilliseconds(certificate.NotAfterUnixMs):yyyy-MM-ddTHH:mm:ssZ}"));
    }

    private static TlsCertificateSource? Tls(Dictionary<string, string> options, SecretReader secrets, TextWriter error)
    {
        if (options.TryGetValue("--tls-self-signed", out var names))
        {
            var selfSigned = new SelfSigned();
            selfSigned.Names.AddRange(names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            return new TlsCertificateSource { SelfSigned = selfSigned };
        }

        byte[] data;
        try
        {
            data = File.ReadAllBytes(options["--tls-pfx"]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"cannot read '{options["--tls-pfx"]}': {e.Message}");
            return null;
        }

        try
        {
            return new TlsCertificateSource
            {
                Pkcs12 = new Pkcs12 { Data = ByteString.CopyFrom(data), Password = secrets.Read($"password of '{options["--tls-pfx"]}' (empty when it has none)", confirm: false) },
            };
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(data);
        }
    }

    /// <summary>Reads secrets without echo from the terminal, or one per line from a redirected input.</summary>
    internal sealed class SecretReader(TextReader input, TextWriter prompt)
    {
        private readonly bool terminal = ReferenceEquals(input, Console.In) && !Console.IsInputRedirected;

        /// <summary>A confirmation typed at the terminal differed from the first entry.</summary>
        public bool Mismatch { get; private set; }

        public string Read(string what, bool confirm)
        {
            if (!terminal)
            {
                return input.ReadLine() ?? string.Empty;
            }

            prompt.Write($"{what}: ");
            var first = Hidden();
            if (confirm)
            {
                prompt.Write("again: ");
                Mismatch |= !string.Equals(first, Hidden(), StringComparison.Ordinal);
            }

            return first;
        }

        private string Hidden()
        {
            var text = new StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    prompt.WriteLine();
                    return text.ToString();
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    text.Length = Math.Max(0, text.Length - 1);
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    text.Append(key.KeyChar);
                }
            }
        }
    }
}
