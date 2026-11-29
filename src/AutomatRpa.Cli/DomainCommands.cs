using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions;
using AutomatRpa.Platform.Windows;

namespace AutomatRpa.Cli;

/// <summary>Where the domain commands keep the server, its pinned key and the person token between calls.</summary>
/// <param name="Server">The API's base address, such as <c>https://core.example.internal:8443</c>.</param>
/// <param name="Pin">The fingerprint of the core's TLS key the CLI trusts, or null to trust the system's
/// certificate store.</param>
/// <param name="Token">Secret: the person token (API specification, section 2.3).</param>
/// <param name="ExpiresAt">When the token ends.</param>
/// <param name="TokenId">The token's id, so logout revokes it.</param>
public sealed record CliLogin(Uri Server, string? Pin, string Token, DateTimeOffset ExpiresAt, string TokenId);

/// <summary>The domain commands of the CLI (RF-018: "operações de domínio, que usam a API com as mesmas
/// permissões e auditoria da interface"): they speak only the public API (RF-017), over TLS 1.2 or later, with a
/// person token from <c>POST /tokens</c>. The password is read from the standard input or typed without echo,
/// never an argument (CA-018.3). The token is kept in the user's profile: under DPAPI in the user's scope on
/// Windows, in a file only the user reads elsewhere (proposal P-15).</summary>
public static class DomainCommands
{
    /// <summary>The help lines of these commands.</summary>
    public const string Help = """
          automatrpa login --server <https://host:port> --user <name> [--pin sha256:<hex>]
            (asks for the password without echo, or reads it from the standard input; --pin trusts the core's key
             as 'automatrpa admin status' shows it, otherwise the system's certificate store decides)
          automatrpa logout
          automatrpa whoami
        """;

    private const string Purpose = "automatrpa cli token v1";

    /// <summary>The file of the stored login, in the user's profile.</summary>
    public static string LoginFile(string? profile = null) =>
        Path.Combine(profile ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AutomatRpa", OperatingSystem.IsWindows() ? "cli-login.dpapi" : "cli-login.json");

    /// <summary>Runs <paramref name="args"/> when it is a domain command.</summary>
    /// <returns>The exit code, or null when it is not one of these commands.</returns>
    public static int? TryRun(string[] args, TextReader? input, TextWriter output, TextWriter error, string? profile = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            return args switch
            {
                ["login", .. var rest] => Login(rest, input ?? Console.In, output, error, profile).GetAwaiter().GetResult(),
                ["logout"] => Logout(output, error, profile).GetAwaiter().GetResult(),
                ["whoami"] => WhoAmI(output, error, profile).GetAwaiter().GetResult(),
                _ => null,
            };
        }
        catch (HttpRequestException e)
        {
            error.WriteLine($"the core cannot be reached: {e.Message}");
            return AdminCommands.Unavailable;
        }
    }

    private static async Task<int> Login(string[] args, TextReader input, TextWriter output, TextWriter error, string? profile)
    {
        string? server = null;
        string? user = null;
        string? pin = null;
        for (var i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--server":
                    server = args[i + 1];
                    break;
                case "--user":
                    user = args[i + 1];
                    break;
                case "--pin":
                    pin = args[i + 1];
                    break;
                default:
                    return Program.Usage;
            }
        }

        if (args.Length % 2 != 0 || user is null || !Uri.TryCreate(server, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps
            || (pin is not null && !pin.StartsWith("sha256:", StringComparison.Ordinal)))
        {
            return Program.Usage;
        }

        var password = ReadSecret(input, error, $"password of '{user}'");
        using var client = Client(address, pin, null);
        var response = await client.PostAsJsonAsync("tokens", new { username = user, password, name = Environment.MachineName }).ConfigureAwait(false);
        try
        {
            // A person with a second factor gives the code of the moment, read like the password (DEC-144).
            // The body is buffered first, so that a refusal of another kind can still be read by Refused.
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                && await ProblemCode(response).ConfigureAwait(false) == "auth.second_factor_required")
            {
                var otp = ReadSecret(input, error, "verification code of the authenticator");
                response.Dispose();
                response = await client.PostAsJsonAsync("tokens", new { username = user, password, otp, name = Environment.MachineName }).ConfigureAwait(false);
            }

            if (!response.IsSuccessStatusCode)
            {
                return await Refused(response, error).ConfigureAwait(false);
            }

            var issued = await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
            var login = new CliLogin(address, pin, (string)issued!["token"]!, DateTimeOffset.Parse((string)issued["expiresAt"]!, System.Globalization.CultureInfo.InvariantCulture),
                (string)issued["id"]!);
            Save(login, profile);
            output.WriteLine($"logged in to {address} as {user}, until {login.ExpiresAt:yyyy-MM-ddTHH:mm:ssZ}");
            return Program.Ok;
        }
        finally
        {
            response.Dispose();
        }
    }

    private static async Task<int> Logout(TextWriter output, TextWriter error, string? profile)
    {
        if (Load(profile) is not { } login)
        {
            output.WriteLine("not logged in");
            return Program.Ok;
        }

        using var client = Client(login.Server, login.Pin, login.Token);
        // Revoked on the core first, so a copy of the file is worth nothing (CA-019.4).
        using var response = await client.DeleteAsync($"tokens/{Uri.EscapeDataString(login.TokenId)}").ConfigureAwait(false);
        File.Delete(LoginFile(profile));
        output.WriteLine(response.IsSuccessStatusCode ? $"logged out of {login.Server}; the token is revoked" : "the stored login had already ended; it was removed");
        return Program.Ok;
    }

    private static async Task<int> WhoAmI(TextWriter output, TextWriter error, string? profile)
    {
        if (Load(profile) is not { } login)
        {
            error.WriteLine("not logged in: run 'automatrpa login'");
            return AdminCommands.NoPermission;
        }

        using var client = Client(login.Server, login.Pin, login.Token);
        using var response = await client.GetAsync("session").ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return await Refused(response, error).ConfigureAwait(false);
        }

        var session = await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
        output.WriteLine($"user: {session!["user"]!["username"]} ({session["user"]!["displayName"]})");
        foreach (var role in session["roles"]!.AsArray())
        {
            output.WriteLine($"role: {role!["role"]} in {role["environment"]}{(role["folderId"] is { } folder ? $", folder {folder}" : string.Empty)}");
        }

        output.WriteLine($"server: {login.Server}");
        return Program.Ok;
    }

    /// <summary>A client for the API with the stored login: TLS 1.2 or later; the pinned key when one was given,
    /// otherwise the system's validation.</summary>
    public static HttpClient Client(Uri server, string? pin, string? token)
    {
        ArgumentNullException.ThrowIfNull(server);
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    if (pin is null)
                    {
                        return errors == SslPolicyErrors.None;
                    }

                    if (certificate is null)
                    {
                        return false;
                    }

                    using var presented = new X509Certificate2(certificate);
                    return CertificateFingerprints.Of(presented) == pin;
                },
            },
        };
        var client = new HttpClient(handler) { BaseAddress = new Uri(server, "/api/v1/"), Timeout = TimeSpan.FromSeconds(60) };
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    /// <summary>The stored login, or null.</summary>
    public static CliLogin? Load(string? profile = null)
    {
        var file = LoginFile(profile);
        if (!File.Exists(file))
        {
            return null;
        }

        var bytes = File.ReadAllBytes(file);
        if (OperatingSystem.IsWindows())
        {
            bytes = UserProtectedData.Unprotect(bytes, Purpose);
        }

        try
        {
            var json = JsonNode.Parse(bytes)!.AsObject();
            var login = new CliLogin(new Uri((string)json["server"]!), (string?)json["pin"], (string)json["token"]!,
                DateTimeOffset.Parse((string)json["expiresAt"]!, System.Globalization.CultureInfo.InvariantCulture), (string)json["tokenId"]!);
            return login.ExpiresAt > DateTimeOffset.UtcNow ? login : null;
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    private static void Save(CliLogin login, string? profile)
    {
        var file = LoginFile(profile);
        var bytes = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["server"] = login.Server.ToString(),
            ["pin"] = login.Pin,
            ["token"] = login.Token,
            ["tokenId"] = login.TokenId,
            ["expiresAt"] = login.ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        }.ToJsonString());
        try
        {
            var stored = OperatingSystem.IsWindows() ? UserProtectedData.Protect(bytes, Purpose) : bytes;
            var folder = Path.GetDirectoryName(file)!;
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(file, stored);
            }
            else
            {
                Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                using var stream = new FileStream(file, new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
                stream.Write(stored);
            }
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    internal static string ReadSecret(TextReader input, TextWriter prompt, string what)
    {
        if (!ReferenceEquals(input, Console.In) || Console.IsInputRedirected)
        {
            return input.ReadLine() ?? string.Empty;
        }

        prompt.Write($"{what}: ");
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

    private static async Task<string?> ProblemCode(HttpResponseMessage response)
    {
        await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false))?["code"] is JsonValue code
                && code.TryGetValue<string>(out var text) ? text : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Says what the API refused, from its problem body.</summary>
    internal static async Task<int> Refused(HttpResponseMessage response, TextWriter error)
    {
        string detail;
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false);
            detail = $"{problem?["code"]}: {problem?["title"]}";
        }
        catch (JsonException)
        {
            detail = response.ReasonPhrase ?? "refused";
        }

        error.WriteLine($"the core refused ({(int)response.StatusCode}) {detail}");
        return (int)response.StatusCode is 401 or 403 or 423 ? AdminCommands.NoPermission : AdminCommands.Failed;
    }
}
