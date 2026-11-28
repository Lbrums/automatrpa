using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace AutomatRpa.TestSupport;

/// <summary>An in-process SMTP server over TLS for the notification tests (RF-015, RNF-002), with a self-signed
/// certificate made in the test. It records what it received; nothing leaves the loopback interface. Values are
/// obviously fake.</summary>
internal sealed class FakeSmtpServer : IAsyncDisposable
{
    public enum Mode
    {
        /// <summary>TLS from the first byte.</summary>
        Implicit,

        /// <summary>Plain, then STARTTLS.</summary>
        StartTls,

        /// <summary>Plain only: STARTTLS is not offered, AUTH is (a server the client must refuse).</summary>
        PlainOnly,
    }

    public sealed record Mail(string From, string To, string Headers, string Body, string Subject);

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task accepting;
    private readonly Mode mode;
    private readonly string? user;
    private readonly string? password;
    private readonly object sync = new();

    public FakeSmtpServer(Mode mode, string? user = null, string? password = null)
    {
        this.mode = mode;
        this.user = user;
        this.password = password;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        Certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
        listener.Start();
        accepting = Task.Run(AcceptAsync);
    }

    public X509Certificate2 Certificate { get; }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    /// <summary>Accepts only this server's certificate: what a test gives the client instead of the system's trust.</summary>
    public RemoteCertificateValidationCallback Pinned => (_, certificate, _, _) =>
        certificate is not null && certificate.GetCertHashString(HashAlgorithmName.SHA256) == Certificate.GetCertHashString(HashAlgorithmName.SHA256);

    public List<Mail> Mails { get; } = [];

    /// <summary>Every command line received before TLS started.</summary>
    public List<string> PlainCommands { get; } = [];

    /// <summary>The user names that authenticated.</summary>
    public List<string> Authenticated { get; } = [];

    /// <summary>Recipients refused with a permanent (5xx) reply.</summary>
    public HashSet<string> Refuse { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Recipients refused with a transient (4xx) reply.</summary>
    public HashSet<string> Defer { get; } = new(StringComparer.OrdinalIgnoreCase);

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        try
        {
            await accepting;
        }
        catch (OperationCanceledException)
        {
        }

        Certificate.Dispose();
        stop.Dispose();
    }

    public async Task<Mail> WaitForMail(int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            lock (sync)
            {
                if (Mails.Count > 0)
                {
                    return Mails[0];
                }
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("no mail arrived");
    }

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        await SessionAsync(client.GetStream());
                    }
                    catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException or ObjectDisposedException)
                    {
                    }
                }
            });
        }
    }

    private async Task SessionAsync(Stream network)
    {
        Stream stream = network;
        var secure = false;
        if (mode == Mode.Implicit)
        {
            stream = await Secure(network);
            secure = true;
        }

        var reader = new LineReader(stream);
        await Write(stream, "220 fake.smtp.test ESMTP\r\n");
        string? from = null, to = null;
        while (await reader.ReadLine() is { } line)
        {
            if (!secure)
            {
                lock (sync)
                {
                    PlainCommands.Add(line);
                }
            }

            var verb = line.Split(' ', 2)[0].ToUpperInvariant();
            switch (verb)
            {
                case "EHLO":
                    var lines = new List<string> { "fake.smtp.test" };
                    if (!secure && mode == Mode.StartTls)
                    {
                        lines.Add("STARTTLS");
                    }

                    if (secure || mode == Mode.PlainOnly)
                    {
                        lines.Add("AUTH PLAIN LOGIN");
                    }

                    var reply = new StringBuilder();
                    for (var i = 0; i < lines.Count; i++)
                    {
                        reply.Append("250").Append(i == lines.Count - 1 ? ' ' : '-').Append(lines[i]).Append("\r\n");
                    }

                    await Write(stream, reply.ToString());
                    break;
                case "STARTTLS" when !secure && mode == Mode.StartTls:
                    await Write(stream, "220 go ahead\r\n");
                    stream = await Secure(network);
                    reader = new LineReader(stream);
                    secure = true;
                    break;
                case "AUTH":
                    var parts = line.Split(' ');
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(parts[2])).Split('\0');
                    if (decoded.Length == 3 && decoded[1] == user && decoded[2] == password)
                    {
                        lock (sync)
                        {
                            Authenticated.Add(decoded[1]);
                        }

                        await Write(stream, "235 ok\r\n");
                    }
                    else
                    {
                        await Write(stream, "535 authentication failed\r\n");
                    }

                    break;
                case "MAIL":
                    if (user is not null && Authenticated.Count == 0)
                    {
                        await Write(stream, "530 authentication required\r\n");
                        break;
                    }

                    from = Between(line);
                    await Write(stream, "250 ok\r\n");
                    break;
                case "RCPT":
                    to = Between(line);
                    await Write(stream, Refuse.Contains(to) ? "550 no such user\r\n" : Defer.Contains(to) ? "451 try later\r\n" : "250 ok\r\n");
                    break;
                case "DATA":
                    await Write(stream, "354 go\r\n");
                    var data = new StringBuilder();
                    while (await reader.ReadLine() is { } dataLine && dataLine != ".")
                    {
                        data.Append(dataLine).Append('\n');
                    }

                    var text = data.ToString();
                    var split = text.IndexOf("\n\n", StringComparison.Ordinal);
                    var headers = text[..split];
                    var body = Encoding.UTF8.GetString(Convert.FromBase64String(text[(split + 2)..].Replace("\n", string.Empty, StringComparison.Ordinal)));
                    var subjectLine = headers.Split('\n').Single(h => h.StartsWith("Subject: ", StringComparison.Ordinal));
                    var subject = Encoding.UTF8.GetString(Convert.FromBase64String(subjectLine["Subject: =?UTF-8?B?".Length..^2]));
                    lock (sync)
                    {
                        Mails.Add(new Mail(from!, to!, headers, body, subject));
                    }

                    await Write(stream, "250 queued\r\n");
                    break;
                case "QUIT":
                    await Write(stream, "221 bye\r\n");
                    return;
                default:
                    await Write(stream, "502 not implemented\r\n");
                    break;
            }
        }
    }

    private async Task<SslStream> Secure(Stream network)
    {
        var tls = new SslStream(network, leaveInnerStreamOpen: true);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = Certificate,
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
        }, stop.Token);
        return tls;
    }

    private static string Between(string line) => line[(line.IndexOf('<', StringComparison.Ordinal) + 1)..line.IndexOf('>', StringComparison.Ordinal)];

    private async Task Write(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text), stop.Token);
        await stream.FlushAsync(stop.Token);
    }

    private sealed class LineReader(Stream stream)
    {
        private readonly List<byte> pending = [];

        public async Task<string?> ReadLine()
        {
            var one = new byte[1];
            while (true)
            {
                var index = pending.IndexOf((byte)'\n');
                if (index >= 0)
                {
                    var line = Encoding.ASCII.GetString([.. pending.Take(index)]).TrimEnd('\r');
                    pending.RemoveRange(0, index + 1);
                    return line;
                }

                if (await stream.ReadAsync(one) == 0)
                {
                    return null;
                }

                pending.Add(one[0]);
            }
        }
    }
}
