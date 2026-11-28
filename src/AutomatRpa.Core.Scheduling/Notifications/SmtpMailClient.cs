using System.Buffers;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AutomatRpa.Abstractions.Notifications;

namespace AutomatRpa.Core.Scheduling.Notifications;

/// <summary>A mail to send: plain text, one recipient.</summary>
/// <param name="To">The recipient's address.</param>
/// <param name="Subject">The subject, one line.</param>
/// <param name="Body">The text.</param>
public sealed record OutgoingMail(string To, string Subject, string Body);

/// <summary>A send that did not complete. The message names the stage and the server's reply code, never the
/// server's text or a credential.</summary>
public sealed class MailTransportException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MailTransportException(string message, bool permanent, Exception? inner = null) : base(message, inner) => Permanent = permanent;

    /// <summary>Creates the exception.</summary>
    public MailTransportException() : this("the mail was not sent", false)
    {
    }

    /// <summary>Creates the exception.</summary>
    public MailTransportException(string message) : this(message, false)
    {
    }

    /// <summary>Creates the exception.</summary>
    public MailTransportException(string message, Exception inner) : this(message, false, inner)
    {
    }

    /// <summary>A 5xx reply or a server that cannot be reached over TLS: trying again will not help until the
    /// settings change.</summary>
    public bool Permanent { get; }
}

/// <summary>Options of <see cref="SmtpMailClient"/>.</summary>
public sealed class SmtpClientOptions
{
    /// <summary>How long a connection, a reply or a write may take.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Checks the server's certificate; null accepts only a certificate the system trusts for the host name.
    /// Tests pin their own certificate with it.</summary>
    public RemoteCertificateValidationCallback? ServerCertificateValidation { get; init; }

    /// <summary>The name the client gives in <c>EHLO</c>.</summary>
    public string ClientName { get; init; } = "automatrpa.localdomain";
}

/// <summary>A minimal SMTP client (RFC 5321) for the notifications of RF-015, with no dependency beyond .NET: TLS is
/// mandatory (RNF-002, T-13), from the first byte or through <c>STARTTLS</c>, which a server must offer, so nothing,
/// and certainly no credential, ever crosses the network in clear text. TLS 1.2 or 1.3 only, with the server
/// certificate checked against the host name. <c>AUTH PLAIN</c> or <c>AUTH LOGIN</c> runs only inside TLS. The body
/// travels in base64, so no line can end the data early. Nothing is logged here.</summary>
public sealed class SmtpMailClient(SmtpClientOptions? options = null)
{
    private const int MaxReplyLines = 100;
    private const int MaxLineBytes = 2048;

    private readonly SmtpClientOptions options = options ?? new SmtpClientOptions();

    /// <summary>Sends <paramref name="mail"/> through the server of <paramref name="settings"/>.</summary>
    /// <param name="settings">The server, its TLS mode and the sender.</param>
    /// <param name="credential">The <c>username_password</c> secret's value (UTF-8 JSON), or empty for a server without
    /// authentication. The caller owns and zeroes it.</param>
    /// <param name="mail">The mail.</param>
    /// <param name="cancellation">Stops the send.</param>
    /// <exception cref="MailTransportException">The mail was not accepted.</exception>
    public async Task SendAsync(MailSettings settings, ReadOnlyMemory<byte> credential, OutgoingMail mail, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(mail);
        CheckAddress(settings.Sender);
        CheckAddress(mail.To);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(options.Timeout);
        var token = timeout.Token;
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(settings.Host, settings.Port, token).ConfigureAwait(false);
            Stream stream = tcp.GetStream();
            SslStream? tls = null;
            try
            {
                if (settings.Tls == MailTlsMode.Implicit)
                {
                    tls = await StartTlsAsync(stream, settings.Host, token).ConfigureAwait(false);
                    stream = tls;
                }

                var session = new Session(stream);
                await session.ExpectAsync(220, "greeting", token).ConfigureAwait(false);
                var capabilities = await session.CommandAsync($"EHLO {options.ClientName}", 250, "ehlo", token).ConfigureAwait(false);
                if (tls is null)
                {
                    if (!capabilities.Any(c => c.Equals("STARTTLS", StringComparison.OrdinalIgnoreCase)))
                    {
                        // RNF-002: never in clear text. A server that does not offer STARTTLS is refused before the mail.
                        await session.QuietQuitAsync(token).ConfigureAwait(false);
                        throw new MailTransportException("the SMTP server does not offer STARTTLS", permanent: true);
                    }

                    await session.CommandAsync("STARTTLS", 220, "starttls", token).ConfigureAwait(false);
                    tls = await StartTlsAsync(stream, settings.Host, token).ConfigureAwait(false);
                    session = new Session(tls);
                    capabilities = await session.CommandAsync($"EHLO {options.ClientName}", 250, "ehlo", token).ConfigureAwait(false);
                }

                if (!credential.IsEmpty)
                {
                    await AuthenticateAsync(session, capabilities, credential, token).ConfigureAwait(false);
                }

                await session.CommandAsync($"MAIL FROM:<{settings.Sender}>", 250, "mail_from", token).ConfigureAwait(false);
                await session.CommandAsync($"RCPT TO:<{mail.To}>", 250, "rcpt_to", token, alsoAccepted: 251).ConfigureAwait(false);
                await session.CommandAsync("DATA", 354, "data", token).ConfigureAwait(false);
                await session.WriteAsync(Compose(settings, mail), token).ConfigureAwait(false);
                await session.ExpectAsync(250, "message", token).ConfigureAwait(false);
                await session.QuietQuitAsync(token).ConfigureAwait(false);
            }
            finally
            {
                if (tls is not null)
                {
                    await tls.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new MailTransportException("the SMTP server did not answer in time", permanent: false);
        }
        catch (AuthenticationException e)
        {
            throw new MailTransportException("the TLS handshake with the SMTP server failed", permanent: true, e);
        }
        catch (IOException e)
        {
            throw new MailTransportException("the connection to the SMTP server was lost", permanent: false, e);
        }
        catch (SocketException e)
        {
            throw new MailTransportException("the SMTP server could not be reached", permanent: false, e);
        }
    }

    /// <summary>The message as it goes after <c>DATA</c>, ended by the line with a single dot: headers in ASCII,
    /// the subject as an RFC 2047 word and the body in base64.</summary>
    public static byte[] Compose(MailSettings settings, OutgoingMail mail)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(mail);
        CheckAddress(settings.Sender);
        CheckAddress(mail.To);
        var text = new StringBuilder();
        text.Append("From: <").Append(settings.Sender).Append(">\r\n");
        text.Append("To: <").Append(mail.To).Append(">\r\n");
        text.Append("Subject: =?UTF-8?B?").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(OneLine(mail.Subject)))).Append("?=\r\n");
        text.Append("Date: ").Append(DateTimeOffset.UtcNow.ToString("r", CultureInfo.InvariantCulture).Replace("GMT", "+0000", StringComparison.Ordinal)).Append("\r\n");
        var domain = settings.Sender[(settings.Sender.IndexOf('@', StringComparison.Ordinal) + 1)..];
        text.Append("Message-ID: <").Append(Guid.CreateVersion7().ToString("N")).Append('@').Append(domain).Append(">\r\n");
        text.Append("MIME-Version: 1.0\r\n");
        text.Append("Content-Type: text/plain; charset=utf-8\r\n");
        text.Append("Content-Transfer-Encoding: base64\r\n");
        text.Append("Auto-Submitted: auto-generated\r\n\r\n");
        var body = Convert.ToBase64String(Encoding.UTF8.GetBytes(mail.Body.ReplaceLineEndings("\r\n")));
        for (var i = 0; i < body.Length; i += 76)
        {
            text.Append(body.AsSpan(i, Math.Min(76, body.Length - i))).Append("\r\n");
        }

        text.Append(".\r\n");
        return Encoding.ASCII.GetBytes(text.ToString());
    }

    private static string OneLine(string text) => new([.. text.Where(c => !char.IsControl(c))]);

    private static void CheckAddress(string address)
    {
        // A plain address only: no CR, LF, angle brackets or spaces can reach a command or a header.
        if (string.IsNullOrEmpty(address) || address.Length > 254 || address.Count(c => c == '@') != 1
            || address.Any(c => c <= ' ' || c >= 0x7f || c is '<' or '>' or '(' or ')' or ',' or ';' or ':' or '"' or '\\' or '[' or ']'))
        {
            throw new MailTransportException("a mail address is not a plain address", permanent: true);
        }
    }

    private async Task<SslStream> StartTlsAsync(Stream inner, string host, CancellationToken token)
    {
        var tls = new SslStream(inner, leaveInnerStreamOpen: true);
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = options.ServerCertificateValidation ?? ((_, _, _, errors) => errors == SslPolicyErrors.None),
            }, token).ConfigureAwait(false);
            return tls;
        }
        catch
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task AuthenticateAsync(Session session, IReadOnlyList<string> capabilities, ReadOnlyMemory<byte> credential, CancellationToken token)
    {
        var mechanisms = capabilities.Where(c => c.StartsWith("AUTH ", StringComparison.OrdinalIgnoreCase) || c.StartsWith("AUTH=", StringComparison.OrdinalIgnoreCase))
            .SelectMany(c => c[5..].Split(' ', StringSplitOptions.RemoveEmptyEntries)).Select(m => m.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        var (user, password) = Fields(credential.Span);
        try
        {
            if (mechanisms.Contains("PLAIN"))
            {
                // RFC 4616: NUL user NUL password, base64; the line exists only inside TLS and is zeroed after.
                var plain = new byte[user.Length + password.Length + 2];
                try
                {
                    user.CopyTo(plain, 1);
                    password.CopyTo(plain, user.Length + 2);
                    await session.SecretCommandAsync("AUTH PLAIN ", plain, 235, "auth", token).ConfigureAwait(false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }
            else if (mechanisms.Contains("LOGIN"))
            {
                await session.CommandAsync("AUTH LOGIN", 334, "auth", token).ConfigureAwait(false);
                await session.SecretCommandAsync(string.Empty, user, 334, "auth", token).ConfigureAwait(false);
                await session.SecretCommandAsync(string.Empty, password, 235, "auth", token).ConfigureAwait(false);
            }
            else
            {
                throw new MailTransportException("the SMTP server offers neither AUTH PLAIN nor AUTH LOGIN", permanent: true);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(user);
            CryptographicOperations.ZeroMemory(password);
        }
    }

    /// <summary>The user name and the password of a <c>username_password</c> value, as UTF-8 arrays the caller zeroes.</summary>
    private static (byte[] User, byte[] Password) Fields(ReadOnlySpan<byte> credential)
    {
        byte[]? user = null, password = null;
        try
        {
            var reader = new Utf8JsonReader(credential);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    continue;
                }

                var name = reader.ValueTextEquals("username"u8) ? 1 : reader.ValueTextEquals("password"u8) ? 2 : 0;
                reader.Read();
                if (name == 0 || reader.TokenType != JsonTokenType.String)
                {
                    continue;
                }

                var buffer = new byte[reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length];
                var length = reader.CopyString(buffer);
                var value = buffer[..length];
                CryptographicOperations.ZeroMemory(buffer);
                if (name == 1)
                {
                    user = value;
                }
                else
                {
                    password = value;
                }
            }
        }
        catch (JsonException e)
        {
            Zero(user, password);
            throw new MailTransportException("the SMTP credential is not a username_password value", permanent: true, e);
        }

        if (user is null || password is null)
        {
            Zero(user, password);
            throw new MailTransportException("the SMTP credential is not a username_password value", permanent: true);
        }

        return (user, password);

        static void Zero(byte[]? a, byte[]? b)
        {
            if (a is not null)
            {
                CryptographicOperations.ZeroMemory(a);
            }

            if (b is not null)
            {
                CryptographicOperations.ZeroMemory(b);
            }
        }
    }

    private sealed class Session(Stream stream)
    {
        private readonly byte[] buffer = new byte[4096];
        private int start;
        private int end;

        public async Task<IReadOnlyList<string>> CommandAsync(string line, int expected, string stage, CancellationToken token, int? alsoAccepted = null)
        {
            await WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), token).ConfigureAwait(false);
            return await ExpectAsync(expected, stage, token, alsoAccepted).ConfigureAwait(false);
        }

        /// <summary>Sends <paramref name="prefix"/> and the base64 of <paramref name="secret"/>, building the line in an
        /// array that is zeroed after the write.</summary>
        public async Task SecretCommandAsync(string prefix, byte[] secret, int expected, string stage, CancellationToken token)
        {
            var encodedLength = ((secret.Length + 2) / 3 * 4) + prefix.Length + 2;
            var line = ArrayPool<byte>.Shared.Rent(encodedLength);
            try
            {
                var written = Encoding.ASCII.GetBytes(prefix, line);
                System.Buffers.Text.Base64.EncodeToUtf8(secret, line.AsSpan(written), out _, out var encoded);
                written += encoded;
                line[written++] = (byte)'\r';
                line[written++] = (byte)'\n';
                await stream.WriteAsync(line.AsMemory(0, written), token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(line);
                ArrayPool<byte>.Shared.Return(line);
            }

            await ExpectAsync(expected, stage, token).ConfigureAwait(false);
        }

        public async Task WriteAsync(byte[] data, CancellationToken token)
        {
            await stream.WriteAsync(data, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        /// <summary>Reads one reply, which may span lines; returns the text of its lines after the code.</summary>
        public async Task<IReadOnlyList<string>> ExpectAsync(int expected, string stage, CancellationToken token, int? alsoAccepted = null)
        {
            var lines = new List<string>();
            while (true)
            {
                var line = await ReadLineAsync(token).ConfigureAwait(false);
                if (line.Length < 3 || !int.TryParse(line.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var code)
                    || (line.Length > 3 && line[3] is not (' ' or '-')))
                {
                    throw new MailTransportException($"the SMTP server sent a malformed reply at {stage}", permanent: false);
                }

                lines.Add(line.Length > 4 ? line[4..] : string.Empty);
                if (lines.Count > MaxReplyLines)
                {
                    throw new MailTransportException($"the SMTP server sent too long a reply at {stage}", permanent: false);
                }

                if (line.Length > 3 && line[3] == '-')
                {
                    continue;
                }

                if (code != expected && code != alsoAccepted)
                {
                    throw new MailTransportException(string.Create(CultureInfo.InvariantCulture, $"the SMTP server answered {code} at {stage}"), permanent: code >= 500);
                }

                return lines;
            }
        }

        public async Task QuietQuitAsync(CancellationToken token)
        {
            try
            {
                await CommandAsync("QUIT", 221, "quit", token).ConfigureAwait(false);
            }
            catch (MailTransportException)
            {
                // The mail is already accepted, or refused for another reason: the reply to QUIT changes nothing.
            }
            catch (IOException)
            {
            }
        }

        private async Task<string> ReadLineAsync(CancellationToken token)
        {
            while (true)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', start, end - start);
                if (newline >= 0)
                {
                    var length = newline - start;
                    var line = Encoding.ASCII.GetString(buffer, start, length > 0 && buffer[newline - 1] == '\r' ? length - 1 : length);
                    start = newline + 1;
                    return line;
                }

                if (end - start >= MaxLineBytes)
                {
                    throw new MailTransportException("the SMTP server sent too long a line", permanent: false);
                }

                if (start > 0)
                {
                    Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                    end -= start;
                    start = 0;
                }

                var read = await stream.ReadAsync(buffer.AsMemory(end), token).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new IOException("the SMTP server closed the connection");
                }

                end += read;
            }
        }
    }
}
