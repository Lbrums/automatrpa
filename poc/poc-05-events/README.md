# PoC-05 — real-time events channel (ADR-009)

Disposable prototype (DEC-50) for ADR-009: Server-Sent Events over the public API. Never merged, never
referenced by product code. Results and conclusions are in [`FINDINGS.md`](FINDINGS.md).

## Contents

| Path | What it is |
| --- | --- |
| `src/Poc.Events` | Host (.NET 10, Kestrel): `GET /api/v1/events`, `GET /api/v1/attempts/{id}/logs/stream`, the REST snapshots, cookie sessions and flow tokens, and a simulator of the RF-023 state machine under the RNF-014 mixed profile that commits every change to SQLite before publishing it. `/poc/*` control routes exist only with `--control` and only on loopback |
| `src/Poc.Events.Bench` | Starts the host as a child process and runs the validation scenarios; the verdict comes from what the clients observed |
| `web/` | The page: the ADR-008 event layer in plain JavaScript (`EventSource`, version-checked cache, `reset`, `session-expired`, polling fallback), served with the ADR-008 reference CSP |
| `browser-tests/` | Playwright checks of the page (CSP, latency, reset, degraded mode, session, log injection) |
| `openapi/` | OpenAPI 3.2 excerpt describing the stream, used to check `openapi-typescript` |
| `scripts/azure/` | Provision three Windows Server VMs (2019, 2022, 2025), package, run the suite, collect, tear down |
| `results/` | Raw results: `linux/`, `azure-2026-10-31/<vm>/` (suite, `round2/`, `round3/`), `openapi/` |

All users, tokens and data are fake. The TLS certificates are generated at start (host) or on the VM (IIS)
and never stored.

## Scenarios (`bench --scenarios ...`)

| Scenario | ADR-009 validation item |
| --- | --- |
| `latency` | 2: commit-to-delivery latency with 50 streams; every stream must see every event once and in order |
| `reconnect` | 4: ten 3-second disconnects resumed with `Last-Event-ID`, no loss or duplicate |
| `restart` | 4: core killed and restarted; the old id gets `reset` (epoch) |
| `slow` | 4: five clients stop reading for 90 s; the core drops them and its memory stays bounded |
| `auth` | 5: CA-015.4, revocation within 5 s, Q-09.5 session rules, CA-017.4 token scope, refusals |
| `injection` | 6: hostile log lines forge no event (T-09) |
| `logs` | 4 and Q-09.4: log stream resumed by position; rate limit and truncation |
| `idle` | 3: a stream with no events stays open (heartbeat), also behind IIS |
| `memory` | 7: one hour with streams opening and closing |

## Run on Linux

```sh
dotnet build Poc5.slnx -c Release
dotnet src/Poc.Events.Bench/bin/Release/net10.0/bench.dll --host src/Poc.Events/bin/Release/net10.0/Poc.Events.dll \
  --web web --db /tmp/poc05.db --out results/raw --seconds 300
# Browser tests: hold 49 streams while Playwright runs against the same host.
dotnet src/Poc.Events.Bench/bin/Release/net10.0/bench.dll serve --host src/Poc.Events/bin/Release/net10.0/Poc.Events.dll \
  --web web --db /tmp/poc05.db --out results/raw --seconds 400 --hold 49 &
(cd browser-tests && npm ci && BROWSERS=chromium RESULTS=../results/raw npx playwright test)
```

## Run on Windows Server (Azure)

```sh
bash scripts/azure/provision.sh
DOTNET=~/.dotnet/dotnet bash scripts/azure/package.sh
for vm in ws2019 ws2022 ws2025; do bash scripts/azure/remote.sh $vm setup.ps1 & done; wait
for vm in ws2019 ws2022 ws2025; do bash scripts/azure/remote.sh $vm suite.ps1; done
bash scripts/azure/wait-collect.sh results/raw/azure ws2019 ws2022 ws2025
bash scripts/azure/teardown.sh
```
