# PoC-01 Track C — capacity and sizing (tooling)

> **Disposable proof-of-concept code (DEC-50, R-19).** It lives on the branch
> `poc/poc-01-track-c`, which is never merged, and is never imported by product
> code. Licensed under Apache-2.0 like the rest of the repository.

Track C of [`docs/poc/poc-01-plan.md`](../../docs/poc/poc-01-plan.md) measures
the cost per run of each reference workload, checks the reference server for
the RNF-014 target (200 flows, 20 concurrent runs, one server) and finds the
limit on a high-performance server. Final round done on 2026-10-24/25
(DEC-67): results in [`FINDINGS.md`](FINDINGS.md) and
`results/azure-final-2026-10-24/`; conclusions in `docs/poc/poc-01-report.md`.
The code also carries the ADR-007 rule 8 (C-5) and rule 9 fixes.

- Step-by-step guide (pt-BR): [`RUNBOOK.md`](RUNBOOK.md)

## What is in it

The core, agent, verifier and harness are copied from Track B
(`poc/poc-01-track-b`, ADR-007 Part 1 accepted, DEC-56) and extended:

| Path | Content |
| --- | --- |
| `src/Poc.Common/TestFlows.cs` | Load flows `flow-w1/w2/w3` and 200 "published" flows (`pub-001`…`pub-200`) |
| `src/Poc.Agent` | Picks `<step type>_step.py`; logs the outputs load steps report (size-limited, untrusted text) |
| `steps/browser_step.py`, `api_step.py`, `data_step.py` | W1 browser (Playwright), W2 API (50 × ~100 KB into SQLite), W3 data (100k-row CSV, SQL, XLSX) |
| `steps/step_contract.py` | ADR-007 Part 2 contract, ledger records, process-tree resource sampler |
| `steps/requirements.txt` | Hash-pinned: playwright (Apache-2.0), psutil (BSD-3-Clause), openpyxl (MIT) and their MIT/PSF dependencies |
| `support/test_server.py`, `generate_dataset.py` | Test web app and simulated API (stdlib only); deterministic fake dataset |
| `src/Poc.Harness/Load.cs` | `ramp` (closed-loop levels, plan saturation criteria) and `burst` (200 triggers in one minute) |
| `scripts/windows/*.ps1` | Prerequisites, support server, Defender exclusions, load runs, counters |
| `scripts/azure/` | Quota check, provisioning (measured server + support machine), jobs, results, teardown |
| `scripts/linux/collect_counters.py` | Counter collector for Linux development runs |

## Development run (Linux, tooling check only)

```sh
python3 -m venv .venv && .venv/bin/pip install --require-hashes -r steps/requirements.txt
.venv/bin/python -m playwright install --with-deps chromium
python3 support/test_server.py --host 127.0.0.1 --port 8099 &
python3 support/generate_dataset.py /tmp/sales-100k.csv
python3 scripts/linux/collect_counters.py /tmp/load/counters.csv --interval 2 &
dotnet build Poc.sln -c Release
dotnet src/Poc.Harness/bin/Release/net10.0/Poc.Harness.dll ramp --db sqlite --db-target /tmp/load/platform.db --work /tmp/load \
  --agents 1 --slots 4 --global-limit 4 --flow-limit 4 --python .venv/bin/python --support-url http://127.0.0.1:8099 \
  --dataset /tmp/sales-100k.csv --step-timeout-ms 300000 --levels 1,2,4 --warmup-minutes 0.25 --level-minutes 1 --counters /tmp/load/counters.csv
```

Linux figures check the tooling; they are **not** Track C results.
