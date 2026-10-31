using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poc.Events.Bench;

public static class Scenarios
{
    static string[] Users(int n) => Enumerable.Range(1, n).Select(i => $"u{i:00}").ToArray();
    static JsonArray Arr(IEnumerable<JsonNode?> xs) => new(xs.ToArray());

    /// <summary>Opens <paramref name="n"/> full-visibility streams (two per user, like two tabs) that reconnect on failure.</summary>
    static List<(SseStream S, Continuity C, List<double> Lat, Task T)> OpenStreams(Args a, int n, CancellationToken ct, int firstUser = 1)
    {
        var list = new List<(SseStream, Continuity, List<double>, Task)>();
        // Log every user in first, one at a time: blocking logins inside the stream tasks starved the thread
        // pool and TLS handshakes hit the server's handshake timeout.
        var clients = new Dictionary<string, Client>();
        for (var i = 0; i < n; i++) { var u = $"u{firstUser + i / 2:00}"; if (!clients.ContainsKey(u)) clients[u] = Client.Login(a.Base, u).GetAwaiter().GetResult(); }
        for (var i = 0; i < n; i++)
        {
            var user = $"u{firstUser + i / 2:00}";
            var s = new SseStream(); var c = new Continuity(); var lat = new List<double>();
            var t = Task.Run(async () =>
            {
                var cl = clients[user];
                while (!ct.IsCancellationRequested)
                {
                    await s.Run(cl, "/api/v1/events", s.LastId, e =>
                    {
                        c.See(e);
                        if (e.Id is not null && e.Type != "reset") lock (lat) lat.Add((e.ReceivedUs - e.Json.GetProperty("committedUs").GetInt64()) / 1000.0);
                        return Task.CompletedTask;
                    }, ct);
                    if (!ct.IsCancellationRequested) await Task.Delay(1000, ct).ContinueWith(_ => { });
                }
            });
            list.Add((s, c, lat, t));
        }
        return list;
    }

    // Item 2: latency from commit to delivery with 50 open streams, under the RNF-014 mixed profile.
    public static async Task<JsonObject> Latency(Args a, int streams, int seconds)
    {
        await using var host = new HostProcess(a); await host.Start();
        var ctl = new Control(a.Control); var sampler = new Sampler(); sampler.Start(ctl, TimeSpan.FromSeconds(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var startUs = SseStream.NowUs();
        var open = OpenStreams(a, streams, cts.Token);
        await Task.WhenAll(open.Select(o => o.T));
        var host1 = await sampler.Stop();
        var lat = open.SelectMany(o => o.Lat).ToList();
        var p95 = Stats.P(lat, 0.95);
        var gaps = open.Sum(o => o.C.Gaps); var dups = open.Sum(o => o.C.Duplicates); var resets = open.Sum(o => o.C.Resets);
        var perStreamBytes = open.Average(o => (double)o.S.Bytes) / seconds;
        var pass = lat.Count > 0 && p95 < 1000 && gaps == 0 && dups == 0 && resets == 0 && open.All(o => o.S.Status == 200);
        return new JsonObject
        {
            ["pass"] = pass,
            ["summary"] = $"{streams} streams, {lat.Count} deliveries, p50 {Stats.P(lat, 0.5)} ms, p95 {p95} ms, p99 {Stats.P(lat, 0.99)} ms, max {Math.Round(lat.DefaultIfEmpty().Max(), 1)} ms; gaps {gaps}, duplicates {dups}, resets {resets}",
            ["streams"] = streams, ["deliveries"] = lat.Count,
            ["p50Ms"] = Stats.P(lat, 0.5), ["p95Ms"] = p95, ["p99Ms"] = Stats.P(lat, 0.99), ["maxMs"] = Math.Round(lat.DefaultIfEmpty().Max(), 1),
            ["over5sCount"] = lat.Count(x => x > 5000),
            ["gaps"] = gaps, ["duplicates"] = dups, ["resets"] = resets,
            ["eventsPerStreamPerSecond"] = Math.Round(open.Average(o => (double)o.C.Events) / seconds, 1),
            ["firstDeliveryAfterMs"] = open.Where(o => o.Lat.Count > 0).Select(o => (double?)o.S.FirstUs).DefaultIfEmpty(null).Min() is { } fu ? Math.Round((fu - startUs) / 1000.0) : -1,
            ["bytesPerStreamPerSecond"] = Math.Round(perStreamBytes),
            ["httpVersions"] = Arr(open.Select(o => o.S.HttpVersion).Distinct().Select(v => (JsonNode?)v)),
            ["statuses"] = Arr(open.Select(o => o.S.Status).Distinct().Select(v => (JsonNode?)v)),
            ["host"] = host1,
        };
    }

    // Item 4: a dropped connection resumes with Last-Event-ID, without loss or duplication.
    public static async Task<JsonObject> Reconnect(Args a)
    {
        await using var host = new HostProcess(a); await host.Start();
        using var cl = await Client.Login(a.Base, "u01");
        var c = new Continuity(); string? last = null; var cycles = new JsonArray(); var rng = new Random(9);
        for (var i = 0; i < 10; i++)
        {
            var s = new SseStream();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(rng.Next(2000, 5000)));
            await s.Run(cl, "/api/v1/events", last, e => { c.See(e); return Task.CompletedTask; }, cts.Token);
            cycles.Add(new JsonObject { ["status"] = s.Status, ["events"] = s.RawFrames, ["lastId"] = s.LastId });
            last = s.LastId ?? last;
            await Task.Delay(3000);   // events keep flowing while disconnected
        }
        var pass = c.Gaps == 0 && c.Duplicates == 0 && c.Resets == 0 && c.Events > 100;
        return new JsonObject
        {
            ["pass"] = pass, ["summary"] = $"10 disconnects of 3 s; {c.Events} events, gaps {c.Gaps}, duplicates {c.Duplicates}, resets {c.Resets}",
            ["events"] = c.Events, ["gaps"] = c.Gaps, ["duplicates"] = c.Duplicates, ["resets"] = c.Resets, ["cycles"] = cycles,
        };
    }

    // Item 4: a killed and restarted core answers the old Last-Event-ID with a reset (epoch changed).
    public static async Task<JsonObject> Restart(Args a)
    {
        var host = new HostProcess(a); await host.Start();
        var cl = await Client.Login(a.Base, "u01");
        var s1 = new SseStream();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var t = s1.Run(cl, "/api/v1/events", null, _ => Task.CompletedTask, cts.Token);
            await Task.Delay(3000);
            host.Kill();   // crash while the stream is open
            await t;
        }
        var killedAt = SseStream.NowUs();
        host = new HostProcess(a); await host.Start();
        var restartedAt = SseStream.NowUs();
        cl.Dispose(); cl = await Client.Login(a.Base, "u01");   // sessions are in memory in the PoC, as the epoch is
        var events = new List<SseEvent>();
        var s2 = new SseStream();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            await s2.Run(cl, "/api/v1/events", s1.LastId, e => { events.Add(e); return Task.CompletedTask; }, cts.Token);
        await host.DisposeAsync(); cl.Dispose();
        var first = events.FirstOrDefault();
        var reason = first?.Type == "reset" ? first.Json.GetProperty("reason").GetString() : null;
        var pass = s1.Error is not null || s1.Ended;
        pass = pass && reason == "epoch" && events.Skip(1).Any(e => e.Epoch == first!.Epoch);
        return new JsonObject
        {
            ["pass"] = pass,
            ["summary"] = $"first stream ended by the crash ({(s1.Error is not null ? s1.Error.GetType().Name : "end of stream")}); after restart the old id {s1.LastId} got '{first?.Type}' ({reason}), then {events.Count - 1} live events",
            ["oldLastId"] = s1.LastId, ["firstEvent"] = first?.Type, ["resetReason"] = reason, ["restartMs"] = (restartedAt - killedAt) / 1000,
            ["firstStreamError"] = s1.Error?.GetType().Name, ["liveAfter"] = events.Count - 1,
        };
    }

    // Item 4: a client that stops reading gets a reset (or is aborted) and the core's memory stays bounded.
    public static async Task<JsonObject> Slow(Args a)
    {
        await using var host = new HostProcess(a, "--step-ms 100 400 --log-lines 0"); await host.Start();
        var ctl = new Control(a.Control); var sampler = new Sampler(); sampler.Start(ctl, TimeSpan.FromSeconds(2));
        var before = await ctl.Stats();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var normal = OpenStreams(a, 1, cts.Token, firstUser: 30);
        var slow = new List<(SseStream S, List<SseEvent> E)>();
        var tasks = new List<Task>();
        for (var i = 0; i < 5; i++)
        {
            var cl = await Client.Login(a.Base, $"u{10 + i:00}");
            var s = new SseStream(); var evs = new List<SseEvent>();
            slow.Add((s, evs));
            // Reads the headers, then nothing for 90 s, then drains whatever is left.
            tasks.Add(s.Run(cl, "/api/v1/events", null, e => { evs.Add(e); return Task.CompletedTask; }, cts.Token, () => Task.Delay(90_000)));
        }
        await Task.WhenAll(tasks);
        cts.Cancel();
        await Task.WhenAll(normal.Select(n => n.T));
        var after = await ctl.Stats();
        var host1 = await sampler.Stop();
        var resetsSeen = slow.Count(s => s.E.Any(e => e.Type == "reset" && e.Json.GetProperty("reason").GetString() == "overflow"));
        var aborted = slow.Count(s => s.S.Error is not null);
        var overflows = after.GetProperty("overflows").GetInt64();
        var growth = sampler.Samples.Max(s => s.GetProperty("workingSetMb").GetDouble()) - before.GetProperty("workingSetMb").GetDouble();
        var pass = overflows >= 5 && resetsSeen + aborted == 5 && normal[0].C.Gaps == 0 && growth < 150;
        return new JsonObject
        {
            ["pass"] = pass,
            ["summary"] = $"5 clients stopped reading for 90 s: core overflows {overflows}; clients saw reset {resetsSeen}, connection aborted {aborted}; normal stream gaps {normal[0].C.Gaps}; working set growth {Math.Round(growth, 1)} MB",
            ["overflows"] = overflows, ["resetsSeen"] = resetsSeen, ["aborted"] = aborted,
            ["slowEventsBeforeEnd"] = Arr(slow.Select(s => (JsonNode?)s.E.Count)),
            ["slowErrors"] = Arr(slow.Select(s => (JsonNode?)(s.S.Error?.GetType().Name + ": " + s.S.Error?.Message))),
            ["normalGaps"] = normal[0].C.Gaps, ["normalEvents"] = normal[0].C.Events,
            ["workingSetGrowthMb"] = Math.Round(growth, 1), ["host"] = host1,
        };
    }

    // Item 5: folder authorization per event (CA-015.4), revocation, session expiry, token scope (CA-017.4), limits.
    public static async Task<JsonObject> Authz(Args a)
    {
        await using var host = new HostProcess(a, "--session-idle 10"); await host.Start();
        var ctl = new Control(a.Control);
        var checks = new JsonObject();
        var ok = true;
        void Check(string name, bool pass, JsonNode? detail) { checks[name] = new JsonObject { ["pass"] = pass, ["detail"] = detail }; ok &= pass; }

        async Task<List<SseEvent>> Collect(Client c, string path, int seconds, SseStream? s = null)
        {
            s ??= new SseStream(); var evs = new List<SseEvent>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            await s.Run(c, path, null, e => { lock (evs) evs.Add(e); return Task.CompletedTask; }, cts.Token);
            return evs;
        }

        // Keep the sessions of the long checks alive with ordinary (user) requests.
        using var caio = await Client.Login(a.Base, "caio");
        using var bia = await Client.Login(a.Base, "bia");
        using var full = await Client.Login(a.Base, "u01");
        using var keep = new CancellationTokenSource();
        var keeper = Task.Run(async () => { while (!keep.IsCancellationRequested) { foreach (var c in new[] { caio, bia, full }) await c.Json("/api/v1/me"); await Task.Delay(3000, keep.Token).ContinueWith(_ => { }); } });

        // CA-015.4: no role, no events; one role, only that folder, and all of it.
        var tCaio = Collect(caio, "/api/v1/events", 30);
        var tBia = Collect(bia, "/api/v1/events", 30);
        var tFull = Collect(full, "/api/v1/events", 30);
        await Task.WhenAll(tCaio, tBia, tFull);
        var caioEvents = tCaio.Result.Count(e => e.Id is not null);
        Check("CA_015_4_user_without_folder_role_receives_no_events", caioEvents == 0, $"caio (no role) received {caioEvents} events in 30 s");
        var biaFolders = tBia.Result.Where(e => e.Id is not null).Select(e => e.Json.TryGetProperty("folder", out var f) ? f.GetString() : null).ToList();
        var biaIds = tBia.Result.Where(e => e.Id is not null && e.Json.TryGetProperty("folder", out _)).Select(e => e.Id).ToHashSet();
        var expectedOps = tFull.Result.Where(e => e.Id is not null && e.Json.TryGetProperty("folder", out var f) && f.GetString() == "ops").Select(e => e.Id).ToHashSet();
        var missing = expectedOps.Count(id => !biaIds.Contains(id));
        Check("CA_015_4_user_receives_only_and_all_of_own_folder", biaFolders.Count > 0 && biaFolders.All(f => f is null or "ops") && missing <= 5,
            $"bia (ops) received {biaFolders.Count} events, folders {string.Join(",", biaFolders.Distinct())}; ops events seen by u01 but not by bia: {missing} (stream start offset)");

        // Revocation while the stream is open.
        using var ana = await Client.Login(a.Base, "ana");
        var sAna = new SseStream(); var anaEvents = new List<SseEvent>();
        using var anaCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var tAna = sAna.Run(ana, "/api/v1/events", null, e => { lock (anaEvents) anaEvents.Add(e); return Task.CompletedTask; }, anaCts.Token);
        await Task.Delay(10_000);
        var revoked = await ctl.Post("/poc/roles", new { user = "ana", folders = Array.Empty<string>() });
        var revokeUs = revoked.GetProperty("atUs").GetInt64();
        await tAna;
        List<SseEvent> anaAll; lock (anaEvents) anaAll = anaEvents.Where(e => e.Id is not null).ToList();
        var afterRevokeCommitted = anaAll.Count(e => e.Json.GetProperty("committedUs").GetInt64() > revokeUs);
        var afterRevokeDelivered = anaAll.Where(e => e.ReceivedUs > revokeUs).ToList();
        var lastDeliveryMs = afterRevokeDelivered.Count == 0 ? 0 : (afterRevokeDelivered.Max(e => e.ReceivedUs) - revokeUs) / 1000.0;
        Check("revoked_role_stops_delivery_within_5_s", anaAll.Count(e => e.ReceivedUs <= revokeUs) > 0 && afterRevokeCommitted == 0 && lastDeliveryMs <= 5000,
            $"before revoke {anaAll.Count(e => e.ReceivedUs <= revokeUs)} events; committed after revoke and delivered: {afterRevokeCommitted}; delivered after revoke: {afterRevokeDelivered.Count}, last at +{Math.Round(lastDeliveryMs, 1)} ms");
        await ctl.Post("/poc/roles", new { user = "ana", folders = new[] { "fin", "ops" } });

        // Q-09.5: an open stream does not renew the session; background refetches do not either; user requests do.
        using var idle = await Client.Login(a.Base, "bia");
        var loginUs = SseStream.NowUs();
        var idleEvents = await Collect(idle, "/api/v1/events", 25);
        var expired = idleEvents.FirstOrDefault(e => e.Type == "session-expired");
        var expiredAfterS = expired is null ? -1 : (expired.ReceivedUs - loginUs) / 1e6;
        using var meIdle = await idle.Http.GetAsync("/api/v1/me");
        Check("Q_09_5_stream_does_not_renew_session", expired is not null && expiredAfterS is >= 9.5 and <= 12 && (int)meIdle.StatusCode == 401,
            $"session-expired after {Math.Round(expiredAfterS, 1)} s (idle limit 10 s); /me afterwards: {(int)meIdle.StatusCode}");

        using var bg = await Client.Login(a.Base, "bia");
        using var user = await Client.Login(a.Base, "bia");
        for (var i = 0; i < 6; i++) { await Task.Delay(3000); try { await bg.Json("/api/v1/runs?limit=5", background: true); } catch (HttpRequestException) { } await user.Json("/api/v1/me"); }
        using var meBg = await bg.Http.GetAsync("/api/v1/me");
        using var meUser = await user.Http.GetAsync("/api/v1/me");
        Check("Q_09_5_background_refetch_does_not_renew_but_user_request_does", (int)meBg.StatusCode == 401 && (int)meUser.StatusCode == 200,
            $"after 18 s: background-only session {(int)meBg.StatusCode}, user-active session {(int)meUser.StatusCode}");

        // CA-017.4: a token restricted to one flow only sees that flow.
        using var tok = new Client(a.Base) { Bearer = "poc-fake-token-flow-f01" };
        var tokEvents = (await Collect(tok, "/api/v1/events", 30)).Where(e => e.Id is not null).ToList();
        var flows = tokEvents.Select(e => e.Json.TryGetProperty("flow", out var f) ? f.GetString() : null).Distinct().ToList();
        Check("CA_017_4_flow_token_receives_only_that_flow", tokEvents.Count > 0 && flows.All(f => f == "f01"), $"{tokEvents.Count} events, flows {string.Join(",", flows)}");

        // Refusals: no credential, cross-site, over the per-identity limit, another folder's attempt log.
        using var anon = new Client(a.Base);
        var sAnon = new SseStream(); await sAnon.Run(anon, "/api/v1/events", null, _ => Task.CompletedTask, CancellationToken.None);
        var cross = new HttpRequestMessage(HttpMethod.Get, "/api/v1/events"); cross.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var crossResp = await full.Http.SendAsync(cross, HttpCompletionOption.ResponseHeadersRead);
        Check("stream_without_credential_is_refused", sAnon.Status == 401, $"status {sAnon.Status}");
        Check("cross_site_stream_is_refused", (int)crossResp.StatusCode == 403, $"status {(int)crossResp.StatusCode}");

        using var many = await Client.Login(a.Base, "u02");
        using var limitCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var nine = Enumerable.Range(0, 9).Select(_ => new SseStream()).ToList();
        var nineTasks = new List<Task>();
        foreach (var s in nine) { nineTasks.Add(s.Run(many, "/api/v1/events", null, _ => Task.CompletedTask, limitCts.Token)); await Task.Delay(150); }
        await Task.WhenAll(nineTasks);
        var refusedLimit = nine.Count(s => s.Status == 429);
        Check("ninth_stream_of_one_identity_is_refused", refusedLimit == 1 && nine.Count(s => s.Status == 200) == 8, $"200: {nine.Count(s => s.Status == 200)}, 429: {refusedLimit}");

        var finAttempt = tFull.Result.Where(e => e.Type == "attempt.state").Select(e => e.Json).First(j => j.GetProperty("folder").GetString() == "fin").GetProperty("attempt").GetInt64();
        var sLog = new SseStream(); await sLog.Run(bia, $"/api/v1/attempts/{finAttempt}/logs/stream", null, _ => Task.CompletedTask, CancellationToken.None);
        var sTokLog = new SseStream(); await sTokLog.Run(tok, $"/api/v1/attempts/{finAttempt}/logs/stream", null, _ => Task.CompletedTask, CancellationToken.None);
        Check("log_stream_of_other_folder_looks_not_found", sLog.Status == 404 && sTokLog.Status == 404, $"bia: {sLog.Status}, token f01: {sTokLog.Status}");

        keep.Cancel(); await keeper;
        return new JsonObject { ["pass"] = ok, ["summary"] = $"{checks.Count(c => c.Value!["pass"]!.GetValue<bool>())} of {checks.Count} checks", ["checks"] = checks };
    }

    // Item 6: hostile log text cannot forge events or fields (T-09).
    public static async Task<JsonObject> Injection(Args a)
    {
        await using var host = new HostProcess(a); await host.Start();
        var ctl = new Control(a.Control);
        var inj = await ctl.Post("/poc/inject-log", new { flow = "f02" });
        var attempt = inj.GetProperty("attempt").GetInt64();
        var expected = inj.GetProperty("lines").EnumerateArray().Select(l => l.GetString()!).ToList();
        using var cl = await Client.Login(a.Base, "u01");
        var events = new List<SseEvent>();
        var s = new SseStream();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await s.Run(cl, $"/api/v1/attempts/{attempt}/logs/stream", null, e => { events.Add(e); return Task.CompletedTask; }, cts.Token);
        var types = events.Select(e => e.Type).Distinct().ToList();
        var received = events.Where(e => e.Type == "log").SelectMany(e => e.Json.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("text").GetString()!)).ToList();
        var identical = received.SequenceEqual(expected);
        var unexpectedFields = s.Retry != null && s.Retry.Length > 5;
        var pass = types.All(t => t is "log" or "log-end") && events.Count(e => e.Type == "log-end") == 1 && identical && s.Ended && !unexpectedFields;
        return new JsonObject
        {
            ["pass"] = pass,
            ["summary"] = $"{expected.Count} hostile lines; event types seen: {string.Join(",", types)}; lines identical after the round trip: {identical}; frames {s.RawFrames}",
            ["eventTypes"] = Arr(types.Select(t => (JsonNode?)t)), ["frames"] = s.RawFrames, ["identical"] = identical,
            ["retryField"] = s.Retry, ["expectedLines"] = expected.Count, ["receivedLines"] = received.Count,
        };
    }

    // Item 4 (log resume) and Q-09.4 (rate limit, truncation).
    public static async Task<JsonObject> Logs(Args a)
    {
        await using var host = new HostProcess(a, "--step-ms 20000 30000 --log-lines 20"); await host.Start();
        var ctl = new Control(a.Control);
        using var cl = await Client.Login(a.Base, "u01");
        // Find a running attempt.
        long attempt = 0;
        var find = new SseStream();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await find.Run(cl, "/api/v1/events", null, e => { if (attempt == 0 && e.Type == "attempt.state" && e.Json.GetProperty("state").GetString() == "running") { attempt = e.Json.GetProperty("attempt").GetInt64(); cts.Cancel(); } return Task.CompletedTask; }, cts.Token);

        var lines = new List<long>(); string? last = null; var cycles = 0;
        while (true)
        {
            var s = new SseStream(); var ended = false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(cycles < 3 ? 3 : 60));
            await s.Run(cl, $"/api/v1/attempts/{attempt}/logs/stream", last, e =>
            {
                if (e.Type == "log") lines.AddRange(e.Json.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("n").GetInt64()));
                if (e.Type == "log-end") ended = true;
                return Task.CompletedTask;
            }, cts.Token);
            last = s.LastId ?? last; cycles++;
            if (ended || cycles > 10) break;
            await Task.Delay(2000);
        }
        var stored = (await cl.Json($"/api/v1/attempts/{attempt}/logs")).GetProperty("lines").GetArrayLength();
        var contiguous = lines.Count == stored && lines.Select((n, i) => n == i + 1).All(x => x);

        // Rate limit and truncation: 2 000 lines/s for 10 s, every tenth line 20 000 characters long.
        var flood = (await ctl.Post("/poc/flood", new { flow = "f03", linesPerSecond = 2000, seconds = 10, longLineChars = 20000 })).GetProperty("attempt").GetInt64();
        var fs = new SseStream(); long delivered = 0, skipped = 0, truncatedOk = 0, truncatedBad = 0; var firstUs = 0L; var lastUs = 0L;
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            await fs.Run(cl, $"/api/v1/attempts/{flood}/logs/stream", null, e =>
            {
                if (e.Type == "log")
                {
                    if (firstUs == 0) firstUs = e.ReceivedUs; lastUs = e.ReceivedUs;
                    foreach (var l in e.Json.GetProperty("lines").EnumerateArray())
                    {
                        delivered++;
                        if (l.GetProperty("truncated").GetBoolean()) { if (l.GetProperty("text").GetString()!.Length == 8192) truncatedOk++; else truncatedBad++; }
                    }
                }
                if (e.Type == "log-skipped") skipped += e.Json.GetProperty("to").GetInt64() - e.Json.GetProperty("from").GetInt64() + 1;
                if (e.Type == "log-end") cts.Cancel();
                return Task.CompletedTask;
            }, cts.Token);
        var floodStored = (await cl.Json($"/api/v1/attempts/{flood}/logs")).GetProperty("lines").GetArrayLength();
        var rate = delivered / Math.Max(1, (lastUs - firstUs) / 1e6);
        var pass = contiguous && cycles >= 4 && delivered + skipped == floodStored && skipped > 0 && rate <= 550 && truncatedOk > 0 && truncatedBad == 0;
        return new JsonObject
        {
            ["pass"] = pass,
            ["summary"] = $"resume: {cycles} connections, {lines.Count} of {stored} lines, contiguous {contiguous}; flood: {floodStored} lines stored, {delivered} delivered at {Math.Round(rate)} lines/s, {skipped} skipped, {truncatedOk} truncated to 8192",
            ["resume"] = new JsonObject { ["attempt"] = attempt, ["connections"] = cycles, ["delivered"] = lines.Count, ["stored"] = stored, ["contiguous"] = contiguous },
            ["flood"] = new JsonObject { ["stored"] = floodStored, ["delivered"] = delivered, ["skipped"] = skipped, ["linesPerSecond"] = Math.Round(rate), ["truncated"] = truncatedOk, ["badTruncation"] = truncatedBad },
        };
    }

    // Item 3: a stream with no events stays open behind a proxy thanks to the heartbeat.
    public static async Task<JsonObject> Idle(Args a)
    {
        await using var host = new HostProcess(a, $"--heartbeat {a.Heartbeat}"); await host.Start();
        using var caio = await Client.Login(a.Base, "caio");
        using var keep = new CancellationTokenSource();
        var keeper = Task.Run(async () => { while (!keep.IsCancellationRequested) { await caio.Json("/api/v1/me"); await Task.Delay(5000, keep.Token).ContinueWith(_ => { }); } });
        var s = new SseStream();
        var start = SseStream.NowUs();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(a.IdleSeconds)))
            await s.Run(caio, "/api/v1/events", null, _ => Task.CompletedTask, cts.Token);
        var lived = (SseStream.NowUs() - start) / 1e6;
        keep.Cancel(); await keeper;
        var open = s.Status == 200 && s.Error is null && !s.Ended && lived >= a.IdleSeconds - 1;
        return new JsonObject
        {
            ["pass"] = open,
            ["summary"] = $"heartbeat {a.Heartbeat} s: status {s.Status}, stream {(open ? "still open" : "closed or never opened")} after {Math.Round(lived)} s, {s.Comments} heartbeats, {s.HttpVersion}{(s.Error is null ? "" : ", error " + s.Error.GetType().Name)}",
            ["status"] = s.Status, ["heartbeatSeconds"] = a.Heartbeat, ["livedSeconds"] = Math.Round(lived, 1), ["heartbeats"] = s.Comments, ["error"] = s.Error?.Message, ["ended"] = s.Ended,
        };
    }

    // Item 7: an hour of load with streams opening and closing, without continuous memory growth.
    public static async Task<JsonObject> Memory(Args a)
    {
        await using var host = new HostProcess(a); await host.Start();
        var ctl = new Control(a.Control); var sampler = new Sampler(); sampler.Start(ctl, TimeSpan.FromSeconds(10));
        var duration = TimeSpan.FromMinutes(a.Minutes);
        using var cts = new CancellationTokenSource(duration);
        var conts = new List<Continuity>(); var opened = 0L; var refused = 0L;
        var tasks = Enumerable.Range(0, a.Streams).Select(i => Task.Run(async () =>
        {
            var rng = new Random(i);
            using var cl = await Client.Login(a.Base, $"u{1 + i / 2:00}");
            var c = new Continuity(); lock (conts) conts.Add(c);
            string? last = null;
            // Someone uses the tab now and then: streams do not renew the session (Q-09.5), user requests do.
            var nextActivity = DateTime.UtcNow.AddMinutes(1);
            while (!cts.IsCancellationRequested)
            {
                if (DateTime.UtcNow >= nextActivity) { try { await cl.Json("/api/v1/me"); } catch (HttpRequestException) { Interlocked.Increment(ref refused); } nextActivity = DateTime.UtcNow.AddMinutes(1); }
                var s = new SseStream();
                using var life = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                life.CancelAfter(TimeSpan.FromSeconds(rng.Next(30, 121)));
                Interlocked.Increment(ref opened);
                await s.Run(cl, "/api/v1/events", last, e => { c.See(e); return Task.CompletedTask; }, life.Token);
                last = s.LastId ?? last;
                if (s.Status != 200) { Interlocked.Increment(ref refused); await Task.Delay(1000, cts.Token).ContinueWith(_ => { }); }
                // A tab also opens the detail screen now and then: one snapshot and a log stream.
                if (!cts.IsCancellationRequested && rng.Next(4) == 0)
                {
                    try
                    {
                        var runs = await cl.Json("/api/v1/runs?limit=20");
                        _ = runs;
                    }
                    catch (HttpRequestException) { }
                }
            }
        })).ToList();
        await Task.WhenAll(tasks);
        var host1 = await sampler.Stop();
        var samples = sampler.Samples;
        var t0 = samples[0].GetProperty("atUs").GetInt64();
        double Min(JsonElement s) => (s.GetProperty("atUs").GetInt64() - t0) / 6e7;
        var warm = samples.Where(s => Min(s) >= 10).ToList();
        double Mean(IEnumerable<JsonElement> xs, string p) => xs.Select(x => x.GetProperty(p).GetDouble()).DefaultIfEmpty().Average();
        var first10 = warm.Where(s => Min(s) < 20).ToList(); var last10 = warm.Where(s => Min(s) >= a.Minutes - 10).ToList();
        // Least-squares slope of the private bytes after warm-up, in MB per hour.
        var xs = warm.Select(Min).ToList(); var ys = warm.Select(s => s.GetProperty("privateMb").GetDouble()).ToList();
        var mx = xs.Average(); var my = ys.Average();
        var slope = xs.Zip(ys).Sum(p => (p.First - mx) * (p.Second - my)) / Math.Max(1e-9, xs.Sum(x => (x - mx) * (x - mx))) * 60;
        var gaps = conts.Sum(c => c.Gaps); var dups = conts.Sum(c => c.Duplicates); var resets = conts.Sum(c => c.Resets);
        var pass = refused == 0 && gaps == 0 && dups == 0 && resets == 0 && slope < 10 && Mean(last10, "privateMb") <= Mean(first10, "privateMb") * 1.25;
        File.WriteAllText(Path.Combine(a.Out, "memory-samples.json"), JsonSerializer.Serialize(samples));
        return new JsonObject
        {
            ["pass"] = pass,
            ["summary"] = $"{a.Minutes} min, {a.Streams} streams, {opened} connections ({refused} refused); private MB 10-20 min {Math.Round(Mean(first10, "privateMb"), 1)}, last 10 min {Math.Round(Mean(last10, "privateMb"), 1)}, slope {Math.Round(slope, 1)} MB/h; gaps {gaps}, duplicates {dups}, resets {resets}",
            ["minutes"] = a.Minutes, ["connections"] = opened, ["refused"] = refused, ["privateMbFirst"] = Math.Round(Mean(first10, "privateMb"), 1), ["privateMbLast"] = Math.Round(Mean(last10, "privateMb"), 1),
            ["workingSetMbFirst"] = Math.Round(Mean(first10, "workingSetMb"), 1), ["workingSetMbLast"] = Math.Round(Mean(last10, "workingSetMb"), 1),
            ["gcHeapMbLast"] = Math.Round(Mean(last10, "gcHeapMb"), 1), ["slopeMbPerHour"] = Math.Round(slope, 2),
            ["gaps"] = gaps, ["duplicates"] = dups, ["resets"] = resets, ["host"] = host1,
        };
    }

    /// <summary>Starts the host and holds streams open while the browser tests run elsewhere.</summary>
    public static async Task Serve(Args a)
    {
        await using var host = new HostProcess(a); await host.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(a.Seconds));
        var open = OpenStreams(a, a.Hold, cts.Token, firstUser: 15);
        Console.WriteLine($"serving for {a.Seconds} s with {a.Hold} held streams");
        await Task.WhenAll(open.Select(o => o.T));
        var lat = open.SelectMany(o => o.Lat).ToList();
        File.WriteAllText(Path.Combine(a.Out, "serve.json"), new JsonObject
        {
            ["held"] = a.Hold, ["deliveries"] = lat.Count, ["p95Ms"] = Stats.P(lat, 0.95), ["resets"] = open.Sum(o => o.C.Resets),
        }.ToJsonString());
    }
}
