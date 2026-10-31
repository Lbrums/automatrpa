using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Poc.Events.Bench;

public sealed record SseEvent(string Type, string? Id, string Data, long ReceivedUs)
{
    public JsonElement Json => JsonDocument.Parse(Data).RootElement;
    public long Seq => Id is null ? -1 : long.Parse(Id[(Id.LastIndexOf('-') + 1)..]);
    public string? Epoch => Id?[..Id.LastIndexOf('-')];
}

/// <summary>One client identity: its own connection pool (so users do not share an HTTP/2 connection) and cookies.</summary>
public sealed class Client : IDisposable
{
    public HttpClient Http { get; }
    /// <summary>Forces HTTP/1.1, to tell the HTTP/2 behavior of a proxy apart.</summary>
    public static bool Http1Only;
    public string? Bearer { get; init; }

    public Client(Uri baseUri)
    {
        var handler = new SocketsHttpHandler
        {
            CookieContainer = new CookieContainer(),
            // The PoC host uses a throwaway self-signed certificate for localhost.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
            EnableMultipleHttp2Connections = true,
            UseProxy = false,   // loopback only; no proxy in the middle
            // Browsers always ask for compression; so does the bench, to see whether IIS compresses (and buffers) the stream.
            AutomaticDecompression = DecompressionMethods.All,
        };
        Http = new HttpClient(handler) { BaseAddress = baseUri, Timeout = Timeout.InfiniteTimeSpan, DefaultRequestVersion = Http1Only ? HttpVersion.Version11 : HttpVersion.Version20, DefaultVersionPolicy = Http1Only ? HttpVersionPolicy.RequestVersionExact : HttpVersionPolicy.RequestVersionOrLower };
    }

    public static async Task<Client> Login(Uri baseUri, string user)
    {
        var c = new Client(baseUri);
        var r = await c.Http.PostAsync("/api/v1/session", new StringContent(JsonSerializer.Serialize(new { user }), Encoding.UTF8, "application/json"));
        r.EnsureSuccessStatusCode();
        return c;
    }

    public HttpRequestMessage Get(string path, string? lastEventId = null, bool background = false)
    {
        var m = new HttpRequestMessage(HttpMethod.Get, path) { Version = Http1Only ? System.Net.HttpVersion.Version11 : System.Net.HttpVersion.Version20, VersionPolicy = Http1Only ? HttpVersionPolicy.RequestVersionExact : HttpVersionPolicy.RequestVersionOrLower };
        if (Bearer is not null) m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Bearer);
        if (lastEventId is not null) m.Headers.Add("Last-Event-ID", lastEventId);
        if (background) m.Headers.Add("X-Arp-Background", "1");
        m.Headers.Accept.ParseAdd("text/event-stream");
        return m;
    }

    public async Task<JsonElement> Json(string path, bool background = false)
    {
        using var r = await Http.SendAsync(Get(path, background: background));
        r.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    }

    public void Dispose() => Http.Dispose();
}

/// <summary>Reads one text/event-stream response and reports every event (comments are counted apart).</summary>
public sealed class SseStream
{
    public int Status;
    public string? HttpVersion;
    public long Comments, Bytes, RawFrames;
    public string? Retry;
    public bool Ended;           // the server ended the response
    public Exception? Error;     // the connection failed
    public string? LastId;
    public long FirstUs;         // when the first event arrived

    public static long NowUs() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10;

    /// <summary>Opens the stream and calls <paramref name="onEvent"/> for each event until cancelled or ended.</summary>
    public async Task Run(Client c, string path, string? lastEventId, Func<SseEvent, Task> onEvent, CancellationToken ct, Func<Task>? beforeRead = null)
    {
        try
        {
            using var resp = await c.Http.SendAsync(c.Get(path, lastEventId), HttpCompletionOption.ResponseHeadersRead, ct);
            Status = (int)resp.StatusCode;
            HttpVersion = resp.Version.ToString();
            if (!resp.IsSuccessStatusCode) return;
            await using var body = await resp.Content.ReadAsStreamAsync(ct);
            if (beforeRead is not null) await beforeRead();
            using var reader = new StreamReader(body, Encoding.UTF8);
            string? type = null, id = null;
            var data = new StringBuilder();
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) { Ended = true; return; }
                Bytes += Encoding.UTF8.GetByteCount(line) + 1;
                if (line.Length == 0)
                {
                    if (type is not null || data.Length > 0)
                    {
                        RawFrames++;
                        if (id is not null) LastId = id;
                        if (FirstUs == 0) FirstUs = NowUs();
                        await onEvent(new SseEvent(type ?? "message", id, data.ToString(), NowUs()));
                    }
                    type = null; id = null; data.Clear();
                    continue;
                }
                if (line[0] == ':') { Comments++; continue; }
                var colon = line.IndexOf(':');
                var field = colon < 0 ? line : line[..colon];
                var value = colon < 0 ? "" : line[(colon + 1)..].TrimStart(' ');
                switch (field)
                {
                    case "event": type = value; break;
                    case "id": id = value; break;
                    case "data": if (data.Length > 0) data.Append('\n'); data.Append(value); break;
                    case "retry": Retry = value; break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { Error = e; }
    }
}
