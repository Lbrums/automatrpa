# PoC-03 — Web UI and IDE editor (ADR-008)

Disposable prototype (DEC-50): never merged, never imported by product code. It checks the stack accepted in
ADR-008 (React + TypeScript, CodeMirror 6, validation through the core API, same-origin hosting) against the
validation plan of the ADR. Results: [`FINDINGS.md`](FINDINGS.md).

## Layout

| Path | Content |
| --- | --- |
| `src/Poc.WebHost` | .NET 10 host: static UI, security headers (CSP with style nonce), fake session, anti-forgery header, rate limit, and an API slice that calls the PoC-02 validator (`../poc-02-flow-format`) |
| `web/` | React app (Vite), CodeMirror editor extensions (`src/editor`), i18n (`src/i18n`), tests (`tests/e2e` Playwright, `tests/unit` Vitest) |
| `fixtures/` | A PNG "screenshot" and a file that pretends to be a PNG |
| `scripts/azure/` | Windows Server check on Azure (DEC-55): provision, package, run, fetch, teardown |
| `results/` | Measurements and axe summaries per browser and platform |

## Run on Linux

```bash
dotnet build src/Poc.WebHost -c Release
dotnet build ../poc-02-flow-format/src/Poc.FlowCli -c Release   # the tests compare against the CLI
(cd web && npm ci && npm run build)
./host.sh start                                                 # http://127.0.0.1:5080
cd web
npm run lint && npm run typecheck && npm test                  # ESLint, tsc, Vitest
DOTNET=$(command -v dotnet) npx playwright test                 # all end-to-end tests, Chromium
THROTTLE=1 npx playwright test perf                             # slow internal-network profile
cd .. && ./host.sh stop
```

`BROWSERS=msedge,firefox` selects other Playwright projects; `BASE_URL` points the tests at another host
(for example IIS in front of the host).

## Run on Windows Server (Azure)

```bash
cd scripts/azure
./provision.sh                 # resource group, storage, one WS 2025 VM without inbound ports
./package.sh                   # self-contained host and flowc for win-x64, UI, tests, samples
./remote.sh setup.ps1          # Node, Playwright Firefox, host as a scheduled task
./remote.sh iis.ps1            # IIS + URL Rewrite + ARR on :8080 in front of the host
./remote.sh run-tests.ps1 BASE_URL=http://127.0.0.1:5080 BROWSERS=msedge,firefox LABEL=kestrel
./remote.sh run-tests.ps1 BASE_URL=http://localhost:8080 BROWSERS=msedge,firefox LABEL=iis
./remote.sh run-tests.ps1 BASE_URL=http://127.0.0.1:5080 BROWSERS=msedge LABEL=kestrel-throttled THROTTLE=1 SPECS=perf
./fetch-results.sh /tmp/poc03-results
./teardown.sh
```

`run-tests.ps1` runs Playwright as a standard local user through a scheduled task, because Edge does not start
as SYSTEM (the account `run-command` uses). The 2026-10-30 results are in `results/windows-2026-10-30/`.
