# PoC-01 Track C — Findings (tooling stage)

> Status: **tooling ready; Windows smoke run done; no Track C measurement yet.**
> Per DEC-60 the final measurement waits for the Track A isolation mechanism,
> and the reference ("Base", 8 vCPU) profile does not fit the current Azure
> subscription's quota. Disposable PoC (DEC-50). This report does **not**
> decide ADR-004 or the RNF-014 values.

## 1. What was executed

| Activity | Where | Result |
| --- | --- | --- |
| Each workload step alone (W1, W2, W3) | Linux container | W1 3.7 s, W2 0.4 s, W3 0.6 s; contract, outputs and resource figures ok |
| Ramp 1/2/4, 1 min per level; burst of 30 in 10 s | Linux container | No failed run; all invariants ok |
| Smoke round: prepare (prerequisites, build, 26 tests), ramp 1/2/4 with 2 min per level, 200-trigger burst | Azure, Windows Server 2022, `Standard_D4s_v4` (Minimum profile) + support `Standard_B2as_v2`, Belgium Central, Defender on, SQLite | 26/26 tests; ramp ok and stopped at level 4 by the CPU criterion (87.0% > 85%); burst: 200/200 final, 198 succeeded, 2 failed (see O-C1); final invariant verification ok in both |

The smoke round used a 4 vCPU server, two-minute levels and SQLite only: its
numbers check the tooling and are **not** capacity results. Raw data:
`results/azure-smoke-2026-10-21/ws2022/`.

Smoke figures, for orientation only:

| Run | Level | Runs | Failed | Dispatch p95 | API read p95 | CPU avg |
| --- | --- | --- | --- | --- | --- | --- |
| Ramp, mixed | 1 | 84 | 0 | 102 ms | 2 ms (1 probe error) | 35.4% |
| Ramp, mixed | 2 | 140 | 0 | 101 ms | 11 ms | 65.5% |
| Ramp, mixed | 4 | 175 | 0 | 103 ms | 26 ms | 87.0% (stop) |
| Burst, 200 published flows, limit 20 | — | 200 | 2 | 104 s (queue wait; 152 queued at peak) | — | ~94–100% |

## 2. Defects found and fixed while preparing

| # | Defect | Found by | Fix |
| --- | --- | --- | --- |
| C-1 | `check-quota.sh` read multi-line `az ... -o tsv` output with one `read`: it reported `Standard_D4s_v4` as restricted and printed empty limits. | First quota check | Lines joined; only `Location` restrictions count (`e32203b`) |
| C-2 | `Standard_B2s` (planned support size) is not offered in the subscription's allowed regions. | Quota check | Support machine is `Standard_B2as_v2` (2 vCPU, 8 GB, the plan's "Apoio" profile) |
| C-3 | **First `dotnet` run on a machine writes a first-use notice to stderr**; Windows PowerShell 5.1 under `Stop` with redirected output turned it into a terminating error at `dotnet restore`. This is the cause left unconfirmed in Track B FINDINGS D-6. | Smoke `prepare` job (captured by the Track B D-6 wrapper fix) | `Build.ps1` sets `DOTNET_NOLOGO` / `DOTNET_SKIP_FIRST_TIME_EXPERIENCE`, runs native commands under `Continue` and checks every exit code (`98199da`) |
| C-4 | `-Levels 1,2,4` passed without quotes reaches a `[string]` parameter as "1 2 4". | Review before the smoke run | `load.ps1` joins an array back to "1,2,4" |

## 3. Observations

**O-C1 — Agent declared lost under CPU saturation (input for ADR-007 rule 4, DEC-56).**
During the burst, 20 concurrent runs (about a third with a browser) kept the
4 vCPU server at 94–100% CPU. The agent's HTTP/2 keepalive ping timed out five
times in two minutes (`session_ended: ... didn't respond to ping`), the agent
lease expired (`dispatch_refused_lease_expired`, lease age 7.1–9.4 s against a
7 s lease) and the core interrupted the refused attempts. Each refusal consumed
an attempt (Track B D-5), and two runs exhausted their five attempts and
failed. No invariant was violated.

- This is the risk recorded as R-B2 / Q-B6 in Track B, now observed under load.
- It supports two accepted ADR-007 rules: `DispatchRefused` without consuming an attempt (rule 9) and lost/lease defaults chosen from Track C measurements (rule 4).
- Track C should record, per profile, the CPU level at which liveness starts failing, and test whether higher priority for the core and agent processes, or longer timeouts, removes it.

**O-C2 — Process memory figures on Windows.** `Process.PrivateMemorySize64`
reports about 20–25 MB for the core on Windows against 60–90 MB of working set
(on Linux both were 150–170 MB). The guide should use the working set for
memory sizing and keep private bytes only as a trend signal for the 24 h test.

## 4. Open items

1. **Quota or another subscription** for the Base (8 vCPU) and high-performance (32 vCPU) profiles; `check-quota.sh` reports what is missing.
2. **Analysis script** (summary per level and sizing guide): not written in this stage; the raw outputs are plain CSV/JSON (`ramp.csv`, `runs.csv`, `process-samples.csv`, `counters.csv`, `burst-summary.json`, agent log `attempt_finished` outputs).
3. **Track A mechanism** (DEC-60) before the final measurement.
4. Not measured by this prototype: real-time event latency (ADR-009) and schedule trigger delay (no scheduler).
