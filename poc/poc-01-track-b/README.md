# PoC-01 Track B — durable core under injected failures

> **Disposable proof-of-concept code (DEC-50, R-19).** It lives on the branch
> `poc/poc-01-track-b`, which is never merged, and is never imported by product
> code. What is reused is the design, through ADRs. Licensed under Apache-2.0
> like the rest of the repository.

This prototype answers Track B of [`docs/poc/poc-01-plan.md`](../../docs/poc/poc-01-plan.md):
does a minimal in-house durable core in C# keep the RF-009 guarantees under
repeated forced failures, on SQLite and on PostgreSQL?

- Results and findings: [`FINDINGS.md`](FINDINGS.md)
- Step-by-step guide for the Windows Server rounds (pt-BR): [`RUNBOOK.md`](RUNBOOK.md)

## What is in it

| Path | Content | Requirements / decisions |
| --- | --- | --- |
| `src/Poc.Common/Protos/agent_core_v1.proto` | Versioned agent–core contract (gRPC bidirectional stream) | ADR-007 Part 1 (proposed) |
| `src/Poc.Core` | Core: single-writer engine, run and step state machines, strict-priority queue with global and per-flow limits, ownership token per attempt, lost-agent detection, restart reconciliation | AP-02, AP-04, AP-05, RF-008, RF-009, RF-023, DEC-22, DEC-24 |
| `src/Poc.Agent` | Agent: opens the mTLS connection, heartbeats, slots, step processes, durable result outbox, lease-based self-fencing | AP-03, RF-012, CA-009.4, CA-009.5 |
| `steps/work_step.py` | Test step speaking the minimal step contract (stdin/stdout JSON lines, per-attempt marker) | ADR-007 Part 2 (proposed), RF-004 |
| `src/Poc.Common/Database.cs` | SQLite and PostgreSQL behind one interface | DEC-52; ADR-004 **not decided** |
| `src/Poc.Verifier` | Invariant verifier (database + step ledgers + submission journal) | Track B invariants |
| `src/Poc.Harness` | Cluster control, workload, fault injection, CSV output, reboot series | Track B campaign |
| `tests/Poc.Tests` | xUnit tests named after CA-008.x, CA-009.1..5, CA-012.2 and the invariants | RNF-005 |
| `analysis/summarize.py` | Campaign CSV summary | — |
| `scripts/windows/*.ps1` | Windows Server rounds | DEC-51, superseded by DEC-55 |
| `scripts/azure/` | Azure CLI orchestration of the Windows Server rounds (provision, run, collect, teardown) | DEC-55 |
| `scripts/linux/*.sh` | Linux development runs — **not representative** | — |

The test flow (`a → parallel(b1, b2) → loop c0..c2 → d`) is defined in C#
(`TestFlows.cs`) because the flow format is undecided (ADR-005). It is **not** a
format proposal.

## Build, test and run (Linux, development only)

Commands below were run on Ubuntu 24.04 with .NET SDK 10.0.402, Python 3.13 and
PostgreSQL 16.15 (see `FINDINGS.md`). For Windows Server use `RUNBOOK.md`.

```sh
dotnet build Poc.sln
scripts/linux/build.sh                       # publishes to ./out (used by the harness)

# tests (PostgreSQL cases run only when POC_PG is set)
scripts/linux/pg-local.sh init /var/lib/postgresql/poc-data 55432
scripts/linux/pg-local.sh start /var/lib/postgresql/poc-data 55432
POC_PG="Host=127.0.0.1;Port=55432;Username=postgres" dotnet test tests/Poc.Tests

# campaigns
scripts/linux/run-campaign.sh sqlite   ./work/sqlite 1000 20261020
PGDATA_DIR=/var/lib/postgresql/poc-data PG_PORT=55432 \
  scripts/linux/run-campaign.sh postgres ./work/postgres 1000 20261021
python3 analysis/summarize.py ./work/*/campaign.csv
```

## Provisional values

Approved for Track B, not product defaults: heartbeat 2 s, agent declared lost
after 10 s, agent lease (self-fencing) 7 s, restart reconciliation grace 10 s,
at most 5 attempts for idempotent steps, an interrupted non-idempotent step
fails the run. Run states use the provisional English names `queued`,
`running`, `succeeded`, `failed`, `cancelled`, `expired`.
