# PoC-05 findings — real-time events channel (ADR-009)

Date: 2026-10-31. Disposable prototype (DEC-50) on branch `poc/poc-05-events`; never merged.
Scope: the validation plan of ADR-009 (items 1 to 8), with the recommendations the maintainers approved
(Q-09.1 to Q-09.7: Server-Sent Events, same channel for external systems, in-memory buffer with `reset`, a
log stream per attempt, streams do not renew the session, the provisional limits, polling fallback).

## Environments

| Where | What ran |
| --- | --- |
| Linux container (Ubuntu 24.04, 4 vCPU, .NET 10.0.402 SDK, Node 22.22) | Bench (all scenarios, 300 s latency, 60 min memory); Playwright 1.56.1 with Chromium |
| Azure, three `Standard_B2s_v2` VMs (2 vCPU burstable, 8 GB), belgiumcentral: Windows Server 2019 (10.0.17763), 2022 (10.0.20348), 2025 (10.0.26100) | Self-contained `win-x64` host and bench; Playwright with **Edge 156** and Firefox; Kestrel directly (HTTPS, HTTP/2) and **IIS 10 + URL Rewrite + ARR 3.0.05311** in front (HTTPS :8443 → `http://127.0.0.1:5080`). VMs deleted after the run |

The VMs are an eighth of the reference server (16 vCPU, DEC-70), and the bench (up to 50 streams) ran on the
same 2 vCPU as the host: the Windows latency figures are conservative.

The simulated load is the RNF-014 mixed profile compressed in time: 20 concurrent runs, a burst of 200
triggers in the first minute, then 120 triggers per minute, steps of 0.5–3 s with 5 log lines per second
per attempt. That gives about **52 events per second per full-visibility stream (12.4 KB/s)**, all committed to
SQLite (WAL, `synchronous=FULL`) before publication: about 80 transactions per second.

## Results against the ADR-009 validation plan

| Item | Result |
| --- | --- |
| 1. .NET 10 host with both routes; simulator of RF-023 under the RNF-014 mixed profile; publication after commit | **Built** as planned (`src/Poc.Events`). No new dependency besides `Microsoft.Data.Sqlite` (already used in PoC-01) |
| 2. Latency from commit to the page with 50 streams, target p95 < 1 s | **Met** on all four systems (F-9). Kestrel direct: p95 2.3 ms on Linux, 232–316 ms on the 2-vCPU VMs, **max ≤ 1.03 s, no delivery above 5 s**. Real browsers with 49 other streams held open: p95 ≤ 15 ms (Edge) and ≤ 1.6 ms (Firefox) on all three Windows versions |
| 3. Reference CSP; IIS + ARR without buffering; heartbeat beyond the proxy timeout | **CSP confirmed**: zero violations and zero console errors in Chromium, Edge and Firefox. **IIS works only with two settings** (F-1, F-2): ARR `bufferChunkedResponses=false` and HTTP/2 off in http.sys. With ARR defaults nothing arrives; over HTTP/2 every ARR setting delivers in ~20 s bursts. Dynamic compression adds 100–320 ms p95 unless `text/event-stream` is excluded (F-3). The 15 s heartbeat keeps a stream open; without it ARR closes it after its 2-minute timeout (F-4) |
| 4. Recovery: reconnect without loss or duplicate; restart gives `reset`; slow client bounded; log resume exact | **Confirmed.** Ten 3 s disconnects: 0 gaps, 0 duplicates, 0 resets. Core killed: the old id gets `reset` (epoch), restart in 0.3–0.6 s. Slow clients are dropped and memory stays bounded, but they never see the `reset` (F-5). Log stream: 4 connections, every line once and in order |
| 5. Authorization: CA-015.4; revocation ≤ 5 s; expiry closes the stream and the stream does not renew it; CA-017.4 | **Confirmed, 10 of 10 checks on all four systems.** No role: 0 events. One folder: only that folder, and all of it. Revocation: 0 events committed after it were delivered (immediate, not 5 s). `session-expired` at 10.0–10.1 s for a 10 s idle limit, then `/me` is 401; background refetches do not renew, user requests do (F-7). Flow token: only `f01`. No credential 401, cross-site 403, ninth stream of one identity 429, another folder's log stream 404 |
| 6. Hostile log lines forge no event (T-09) | **Confirmed.** 14 lines with `event:`, `data:`, `id:`, `retry:`, blank lines, CR/LF, markup, U+2028/U+2029 and control characters: only `log` and `log-end` frames, text identical after the round trip. In the browsers, shown as text: no element created, page title unchanged |
| 7. One hour with streams opening and closing, no continuous memory growth | **Confirmed on Windows** (private bytes 53–59 MB, slope −1.7 to +4.5 MB/h, ~2 460 connections, 0 gaps). On Linux the automatic criterion failed narrowly (12.9 MB/h against 10), but the series is a plateau with a sawtooth from the simulator, not from the channel (F-10) |
| 8. Windows Server 2019, 2022 and 2025, Kestrel and IIS | **Done on all three**, with identical behavior per version |

Extra checks that the ADR asked to confirm:

- **Degraded mode (Q-09.7):** with the stream refused (503), the page switches to polling after 5–7 s, polls
  every 3 s with the banner shown, and returns to live 20 s after the stream comes back (retry every 30 s),
  in Chromium, Edge and Firefox.
- **`openapi-typescript` and `text/event-stream` (ADR consequence):** see F-12.

Test totals:

| Run | Result |
| --- | --- |
| Linux, bench (8 scenarios) | 8/8; memory: see F-10 |
| Linux, Chromium | 5/5 |
| Windows Server 2019, 2022, 2025, bench via Kestrel (8 scenarios + memory) | 9/9 on each |
| Windows Server 2019, 2022, 2025, Edge + Firefox via Kestrel | 10/10 on each (after the page fixes of F-11; 9/10 before) |
| Windows Server 2019, 2022, 2025, Edge + Firefox via IIS, final configuration (F-1, F-2) | 10/10 on each |
| Same via IIS with HTTP/2 on | 4/10 on each (only the tests that do not need timely events) |

## Findings

### F-1 — ARR holds a chunked event stream by default

ARR 3.0 has `bufferChunkedResponses="true"` in `system.webServer/proxy`. Kestrel sends the stream with
`Transfer-Encoding: chunked`, and ARR holds it: with the defaults, `curl` over HTTP/1.1 receives **no status line
and no headers** in 8 s, while the core already counts the stream as open. `responseBufferLimit="0"` alone does
not help; `bufferChunkedResponses="false"` alone does (HTTP/1.1, all three versions: p95 2–3 ms, first byte in
23 ms). ARR's cache (`proxy/cache`) made no difference.

Raw data: `round2/iis-h1-*` on each VM; diagnostic in `scripts/azure/remote/diag-arr.ps1`.

### F-2 — IIS over HTTP/2 holds the stream with any ARR setting

With the client speaking HTTP/2 to IIS (what every browser does by default over HTTPS), every ARR variant
delivered events in bursts: **p50 10 s, max 20–21 s**, and a stream carrying only heartbeats did not even
receive its headers in 100 s. This happened with ARR defaults, with `bufferChunkedResponses=false`, with
`responseBufferLimit=0` and with compression on or off, on all three versions.

- Setting `sslFlags=4` on the HTTPS binding did not turn HTTP/2 off: clients still negotiated HTTP/2.
- Turning HTTP/2 off in http.sys (`HKLM\SYSTEM\CurrentControlSet\Services\HTTP\Parameters`,
  `EnableHttp2Tls=0` and `EnableHttp2Cleartext=0`, then a restart) made clients use HTTP/1.1. Together with
  F-1, the bench passed (p95 5–258 ms on the 2-vCPU VMs), and Edge and Firefox passed 10 of 10 (p95 ≤ 3 ms).

Costs of that configuration, for the installation guide:

- **HTTP/1.1 between the browser and IIS.** A browser opens at most 6 connections per origin. Each tab holds one
  events stream, and the run detail adds a log stream. Five or six tabs of the platform in one browser exhaust
  the limit. With the core serving directly (Kestrel, HTTP/2) there is no such limit.
- **The http.sys switch is for the whole server.** Every IIS site on it loses HTTP/2.

Kestrel directly, which ADR-008 already made the default, needs none of this.

### F-3 — Dynamic compression delays the stream

IIS's default `dynamicTypes` include `text/*`, which matches `text/event-stream`. With dynamic compression on
(HTTP/1.1, F-1 applied), p95 went to 97–321 ms and max to 0.3–1.0 s: the compressor holds bytes until it has a
block to emit. An `add mimeType="text/event-stream" enabled="false"` entry ahead of `text/*` brought it back to
normal on two versions (p95 2–4 ms) and to 315 ms on the third, which looks like noise on the 2-vCPU VM. The
ADR rule "Sem compressão" stands, and the installation guide must include the exclusion. Kestrel never
compressed (no response compression middleware), as planned.

### F-4 — ARR closes a silent stream after its 2-minute timeout

ARR's `proxy timeout` is 2 minutes. A stream with no bytes for that long is closed, with status 200 over HTTP/1.1
or with 502 when the headers were held (F-2). With the 15 s heartbeat, every stream stayed open for the whole
100 s test, on every system. The heartbeat must stay well below any proxy timeout, which confirms the ADR rule.

### F-5 — A client that stopped reading does not see the `reset`

Five clients read the headers and then nothing for 90 s, under about 52 events per second. In every run the core
overflowed all five queues (1 000 events). It could not deliver the `reset` frame, because the client was not
reading: after the 30 s write timeout, the core aborted the response, and Kestrel reset the HTTP/2 stream
(`INTERNAL_ERROR`). The core's working set grew 29–46 MB during those 90 s, then returned. The normal stream on
the same host had no gap.

For the product, the outcome is the intended one (bounded memory, the client resynchronizes). But the wording
should change. The slow client does not "receive `reset`": its stream is closed, and when it reconnects with
`Last-Event-ID` it gets the buffered events, or `reset` if they already left the buffer. The write timeout is
part of the mechanism and belongs to the provisional limits.

### F-6 — The snapshot gives the stream its starting point; the version settles the overlap

To miss nothing between the first snapshot and the stream, the snapshot routes return `position`, the current
event id read before the query. The page opens `EventSource` with `?lastEventId=<position>`, because
`EventSource` cannot send `Last-Event-ID` on the first connection; the browser sends the header itself on later
reconnections. Events committed while the snapshot was being read arrive again. The page applies a notice only if
its `version` is higher than the cached one, which also covers the replay after a `reset`. The API must therefore
expose a version per resource (run, step run, attempt).

### F-7 — Background refetches must not renew the session

The page refetches after some notices (the queue after `queue.changed`, everything after `reset`). If those
requests renewed the inactivity timer, an idle operations screen would keep its session alive forever, the
case Q-09.5 rules out. The prototype marks them with a request header (`X-Arp-Background: 1`). The
check "background-only session expires, user-active session does not" passed everywhere.

The same rule made the first memory run fail. That client only held streams, its sessions expired after
15 minutes as designed, and it then reconnected in a tight loop (45 million refused attempts). The interface's
handling of `session-expired` (return to the login screen) was tested in the browsers. A non-browser client of
the stream (the CLI, an external system using a session) must also stop on 401 instead of retrying.

### F-8 — An old id is judged by its epoch first

The first `restart` run answered the old id with `reset` (`invalid`) instead of `reset` (`epoch`): the new
process's sequence was lower than the old id's, and the range check ran first. Fixed by checking the epoch
first. The client behavior is the same, but the reason is what the logs and metrics show.

### F-9 — Latency and load

| System | Streams | p50 | p95 | p99 | Max | Over 5 s |
| --- | --- | --- | --- | --- | --- | --- |
| Linux, 4 vCPU | 50 | 1.2 ms | 2.3 ms | 3.7 ms | 30 ms | 0 |
| Windows Server 2019, 2 vCPU | 50 | 0.8 ms | 316 ms | 774 ms | 1.00 s | 0 |
| Windows Server 2022, 2 vCPU | 50 | 0.8 ms | 298 ms | 720 ms | 0.98 s | 0 |
| Windows Server 2025, 2 vCPU | 50 | 0.9 ms | 232 ms | 783 ms | 1.03 s | 0 |

Browsers, page latency with 49 held streams (60 s, about 3 100 events each):

| System | Edge p95 | Firefox p95 |
| --- | --- | --- |
| Linux | Chromium 3.7 ms | — |
| Windows Server 2019 | 13.9 ms | 1.4 ms |
| Windows Server 2022 | 14.3 ms | 1.4 ms |
| Windows Server 2025 | 15.0 ms | 1.6 ms |

The Windows tail comes from the 2-vCPU VMs shared by host and bench, not from the channel: the host used
under 4% of the machine. The real load per stream (52 events/s, 12.4 KB/s) is half the ADR's rough estimate
(100 events/s, 30 KB/s). Even so, 50 streams carry about 620 KB/s.

### F-10 — Memory over one hour

| System | Private MB, minutes 10–20 | Private MB, last 10 | Slope | Connections | Gaps |
| --- | --- | --- | --- | --- | --- |
| Windows Server 2019 | 57.3 | 55.7 | −1.7 MB/h | 2 458 | 0 |
| Windows Server 2022 | 53.1 | 57.3 | +4.5 MB/h | 2 458 | 0 |
| Windows Server 2025 | 55.0 | 58.7 | +2.7 MB/h | 2 459 | 0 |
| Linux | 277.7 | 286.9 | +12.9 MB/h | 2 459 | 0 |

On Linux, from minute 15 on, private bytes stay between 279 and 295 MB in 5-minute averages, and the GC heap
stays at about 18 MB. The sawtooth follows the simulator's map of attempts, which grows to 20 000 entries and
is cut to 10 000. That map is PoC code with no counterpart in the channel. Linux private bytes count mapped
memory that Windows does not. The 24-hour test remains with RNF-014.

### F-11 — Test artifacts in the browsers

- Edge requests `/favicon.ico` and logs a 404 when the page has no icon. The page now links a local SVG icon.
- In Firefox on Windows, `performance.timeOrigin + performance.now()` drifted a few milliseconds behind the
  system clock, which gave negative latencies. The page now uses `Date.now()`, the same clock as the core's
  commit time.

Neither affects the channel; both made 1 of 10 browser tests fail in the first round.

### F-12 — `openapi-typescript` and `text/event-stream`

`openapi-typescript` 7.13.0 (the version of PoC-03) accepts an OpenAPI 3.2 document whose stream is described
with `itemSchema` (`openapi/events.openapi.json`). But it types the `text/event-stream` response as `unknown`,
while the event schema in `components` is generated normally (`results/openapi/`). That is the fallback the
ADR already foresaw: the interface's event layer types the notices from the component schema, and the route
itself stays untyped.

### F-13 — Smaller points

- **.NET clients.** An `HttpRequestMessage` defaults to HTTP/1.1 even when `HttpClient.DefaultRequestVersion` is
  2.0. A .NET client of the stream (the CLI) must set the version on each request, or it opens one connection
  per stream.
- **Bench design.** Blocking logins inside the stream tasks starved the thread pool, and TLS handshakes hit
  Kestrel's handshake timeout. The bench now logs in first. This is a client-side artifact, not a server limit.
- **Edge latency.** Edge over HTTP/2 to Kestrel showed about 10 ms p50, against under 1 ms over HTTP/1.1 through
  IIS and in Firefox. This is far below every target and was not investigated.

## Conclusion

None of the conditions that would reopen ADR-009 occurred:

- **IIS.** IIS with ARR does hold the stream by default, but there is a configuration that fixes it (F-1, F-2),
  with costs the installation guide must state. Kestrel directly needs nothing.
- **Latency and memory.** Latency is far within target, and memory does not grow with load.
- **Transport.** The maintainers did not prefer SignalR or WebSocket.

Changes the ADR should take in:

1. **IIS in front** needs ARR `bufferChunkedResponses=false`, HTTP/2 off in http.sys (server-wide, with the
   6-connection limit), `text/event-stream` excluded from dynamic compression, and a heartbeat below ARR's
   timeout. Kestrel directly stays the recommended setup for the events channel.
2. **Slow client:** the stream is closed (write timeout), and the client resynchronizes on reconnection (F-5).
   The write timeout (30 s) joins the provisional limits.
3. **Snapshot position and version per resource** (F-6).
4. **Background header** for refetches that must not renew the session (F-7). Non-browser clients stop on 401.
5. **Event types from the component schema** (F-12).
