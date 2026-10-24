# PoC-01 Track C — Findings

> Status: **final round done (2026-10-24/25) on the Minimum profile (4 vCPU),
> Windows Server 2019, 2022 and 2025**, after the preliminary round of
> 2026-10-21 (sections 1 to 7, kept as history). Per DEC-66/DEC-67 the final
> round measures without the Track A isolation mechanism and only on the
> profile the Azure quota allows; other profiles are calculated. Disposable PoC
> (DEC-50). Decisions taken from these results: DEC-67 to DEC-71 (ADR-004
> accepted, ADR-007 Part 2 accepted, RNF-014 final values); see
> `docs/poc/poc-01-report.md` on `main`.

{{FINAL_SECTION}}

# Preliminary round (2026-10-21, history)

## 1. What was executed

| Activity | Where | Result |
| --- | --- | --- |
| Tooling checks | Linux container | Steps, ramp and burst work; not results |
| Smoke round (2026-10-21) | Azure WS 2022, `Standard_D4s_v4`, SQLite | Tooling works on Windows; see `results/azure-smoke-2026-10-21/` |
| **Preliminary round (2026-10-21)** | Azure, `Standard_D4s_v4` (4 vCPU, 16 GB, Premium SSD), one server per version: **WS 2022** (Belgium Central, Xeon Platinum 8370C 2.8 GHz) and **WS 2025** (Spain Central, Xeon Platinum 8272CL 2.6 GHz); support machine `Standard_B2as_v2` in the same VNet; Defender real-time protection on (no exclusions unless stated); Playwright 1.64.0, Chromium 1248; .NET 10.0.402; Python 3.13.16; PostgreSQL 16.15 | 16 runs (8 per version), see below |

Each server ran, one at a time: ramps of W1, W2, W3 and the mix with SQLite;
the mixed ramp with PostgreSQL; the 200-trigger burst with SQLite and with
PostgreSQL; and the mixed SQLite ramp with the Defender exclusion of `C:\poc`.
Ramp levels 1, 2, 4, 6, 8, 10, 15, 20 with 1 min warm-up and **10 min measured
per level (the plan asks for 15; shortened to fit the day — deviation)**, stopping
at the plan's saturation criteria. Every run ends with the Track B invariant
verification. The 24 h test was not run: on 4 vCPU, 20 concurrent runs only
measure saturation (inferred instead, section 4).

Raw data: `results/azure-prelim-2026-10-21/ws2022/` and `ws2025/` (CSV, JSON,
stdout, environment; raw core/agent logs summarised in `log-digest.md`).

## 2. Results (Minimum profile, 4 vCPU)

Ramps (closed loop: each concurrent "slot" always has one run in flight, with
no think time). Last healthy level = last level below every saturation criterion.

| Ramp | Version | Stopped at level (reason) | Last healthy level: runs/min, CPU | Dispatch p95, max over levels | API read p95, max over levels | Failed runs |
| --- | --- | --- | --- | --- | --- | --- |
| W1 browser | 2022 | 4 (CPU 85.7%) | 2: 55.9/min, 74.3% | 102 ms | 52 ms | 0 |
| W1 browser | 2025 | 4 (CPU 88.3%) | 2: 44.6/min, 74.8% | 104 ms | 50 ms | 0 |
| W2 API | 2022 | not reached at 20 (CPU 79.7%) | 20: 445/min | 271 ms | 56 ms | 0 |
| W2 API | 2025 | 8 (CPU 85.9%) | 6: 222/min, 80.1% | 118 ms | 46 ms | 0 |
| W3 data | 2022 | 8 (CPU 87.8%) | 6: 115.9/min, 81.1% | 165 ms | 194 ms | 0 |
| W3 data | 2025 | 6 (CPU 88.5%) | 4: 97.8/min, 78.2% | 102 ms | 36 ms | 0 |
| Mixed, SQLite | 2022 | 6 (CPU 85.3%) | 4: 89.1/min, 82.7% | 109 ms | 56 ms | 0 |
| Mixed, SQLite | 2025 | 4 (CPU 85.3%) | 2: 60.7/min, 68.6% | 103 ms | 33 ms | 0 |
| Mixed, PostgreSQL | 2022 | 8 (CPU 87.3%, 1 failed run) | 6: 87.4/min, 83.5% | 120 ms | 90 ms | 1 (at level 8) |
| Mixed, PostgreSQL | 2025 | 4 (CPU 87.0%) | 2: 59.6/min, 67.8% | 108 ms | 31 ms | 0 |
| Mixed, SQLite, Defender exclusion | 2022 | 6 (CPU 85.3%) | 4: 91.9/min, 81.9% | 136 ms | 57 ms | 0 |
| Mixed, SQLite, Defender exclusion | 2025 | 6 (CPU 87.2%) | 4: 76.6/min, 84.2% | 120 ms | 46 ms | 0 |

Bursts (200 triggers of the 200 published flows within 60 s, global limit 20 on 4 vCPU):

| Burst | Version | Final | Succeeded | Max queued | Dispatch p95 (queue wait) | All final after |
| --- | --- | --- | --- | --- | --- | --- |
| SQLite | 2022 | 200 | 196 | 137 | 98 s | 167 s |
| PostgreSQL | 2022 | 200 | 168 | 144 | 156 s | 239 s |
| SQLite | 2025 | 200 | 151 | 145 | 241 s | 332 s |
| PostgreSQL | 2025 | 200 | 150 | 154 | 214 s | 308 s |

Invariants: **15 of 16 runs verified clean**; the W1 ramp on 2022 found one
INV-1 violation (defect C-5, section 3). No run was lost or duplicated in any
run (INV-2, INV-3), including all four bursts. All failed runs failed with
category `interrupted` (sections 3 and 5).

Per-step resource figures reported by the steps themselves (Windows, process
tree including the browser): W1 peak memory p50 445–464 MB, p95 525–560 MB,
max 582 MB; W2 and W3 below 40 MB.

## 3. Defects

| # | Defect | Found by | Status |
| --- | --- | --- | --- |
| C-1 | `check-quota.sh` misread multi-line `az -o tsv` output | Quota check | Fixed (`e32203b`) |
| C-2 | `Standard_B2s` not offered in the allowed regions | Quota check | Support machine is `Standard_B2as_v2` |
| C-3 | First `dotnet` run writes a first-use notice to stderr; PowerShell 5.1 under `Stop` aborted the build. Confirms the cause of Track B D-6 | Smoke `prepare` | Fixed (`98199da`) |
| C-4 | Unquoted `-Levels 1,2,4` reached a `[string]` parameter as "1 2 4" | Review | Fixed |
| **C-5** | **False "unknown to agent" under CPU saturation → two attempts of the same step ran at once.** The core interrupts a running attempt when a heartbeat received more than `ReconcileGraceMs` (3 s) after the dispatch does not list it (`Engine.cs`, reconciliation; ADR-007 Part 1 rule 8). It does not check whether the agent had processed the dispatch when it built that heartbeat. On WS 2022 at 86% CPU the agent took 2.4 s to start attempt 1; a heartbeat built before that arrived after the grace; the core interrupted attempt 1 and dispatched attempt 2 to the same agent; both ran; attempt 2 completed the step and attempt 1 wrote its effect 60 ms later (INV-1). Its result was rejected (INV-5 held). In the bursts the same reason (`unknown_to_agent`, 168–179 per burst) interrupted many running attempts and consumed their attempt budget. | W1 ramp, WS 2022 (evidence in `ws2022/ws2022-ramp-w1-sqlite/`) | **Fixed in the final round** (`5ab545e`, ADR-007 rule 8 revised by DEC-62; section F.3) |
| C-6 | `wait-job.sh` inherited `set -euo pipefail` from `common.sh`; a run-command status call failing with `Conflict` (diagnostics running at the same time) ended the wait with exit 1, and the driver took a running PostgreSQL ramp for finished. The ramp was not disturbed and completed with exit 0. | Preliminary round | Fixed (`51837ec`) |

## 4. Inference for the profiles that do not fit the quota

Model, fitted per version on the mixed SQLite ramp (levels 1 and 2, where CPU
grows linearly): server CPU in cores = `b + c × N`, with `N` concurrent runs,
`c` the cores one busy run uses and `b` the fixed cost (core, agent, OS).

| | WS 2022 (8370C) | WS 2025 (8272CL) |
| --- | --- | --- |
| `c`, mixed run | (56.6% − 29.4%) × 4 = **1.09 cores** | (68.6% − 37.9%) × 4 = **1.23 cores** |
| `b` | 29.4% × 4 − 1.09 = **0.09 cores** | 37.9% × 4 − 1.23 = **0.29 cores** |
| Check: W1, W2, W3 at level 1 minus `b` | 1.60 / 0.63 / 0.76 → mix 0.5·W1 + 0.25·W2 + 0.25·W3 = 1.15 | 1.72 / 0.77 / 0.66 → mix 1.22 |

Maximum concurrent runs at 85% CPU: `N = (0.85 × vCPU − b) / c`.

| Profile | vCPU | Mixed, WS 2022 | Mixed, WS 2025 | W1 only (`c` ≈ 1.6–1.7) | Measured |
| --- | --- | --- | --- | --- | --- |
| Minimum | 4 | 3.0 | 2.5 | 1.8–2.1 | mixed: 4 (2022), 2 (2025; 4 with the Defender exclusion); W1: 2 |
| **Base** | 8 | **6.2** | **5.3** | **3.8–4.2** | not measured |
| High performance | 32 | **24.9** | **21.9** | **15.6–16.9** | not measured |

- vCPU needed for **20 concurrent mixed runs**: `(20 × c + b) / 0.85` = **25.7 (2022) to 29.3 (2025)**, i.e. a 32 vCPU server. For 20 concurrent W1 (browser) runs: about 38–41 vCPU.
- The model is **conservative**: on 4 vCPU it predicts 2.5–3.0 mixed runs, while the measured last healthy level was 2 (2025) and 4 (2022). Per-run CPU falls a little under contention.
- **Memory is not the limit:** idle use is 2.6–3.0 GB; W1 peaks at about 0.56 GB per run (p95). Twenty concurrent W1 runs need about 14 GB, twenty mixed runs about 9 GB, so the Base profile's 32 GB is enough.
- **The RNF-014 latency targets hold up to CPU saturation:** dispatch p95 stayed at or below 271 ms (target 2 s) and API read p95 at or below 194 ms (target 500 ms) in every healthy level.
- **Main caveat:** the synthetic workloads are CPU-dense and have no think time. Real automations spend much of a run waiting for external systems, so the CPU per concurrent run is `c × duty cycle`. With a 25% duty cycle, for example, the Base profile would hold about 20 mixed runs. The sizing guide must state the duty cycle of the target automations; this PoC does not measure it (R-17).

## 5. Observations

**O-C1 — Liveness under CPU saturation (input for ADR-007 rule 4, DEC-56).**
Above saturation the agent's HTTP/2 ping times out (the agent reconnects), the
agent lease expires, and dispatches are refused or interrupted. In the bursts
(limit 20 on 4 vCPU) this, together with C-5, made 4 to 50 of the 200 runs fail
with category `interrupted` after exhausting five attempts; no run was lost or
duplicated. Lost/lease defaults and process priority must come from the final
Track C measurement.

**O-C3 — The global limit must stay within the server's capacity.**
All failures happened only when the configured concurrency exceeded what the
CPU could serve (bursts at 20 on 4 vCPU, the mixed PostgreSQL ramp at level 8).
Below saturation, no run failed. Proposal Q-C2.

**O-C4 — The support machine can bottleneck W2.** On WS 2022 the W2 ramp
reached level 20 without saturating the server, and server CPU even dropped
between levels 2 and 4: the burstable support machine (`B2as_v2`, CPU credits)
served the simulated API more slowly. W2 figures are a lower bound; the final
round needs a non-burstable support machine.

**O-C5 — Defender cost.** With `C:\poc` excluded, CPU at levels 1–2 fell by
up to 15% on WS 2025 (37.9% → 32.4%, 68.6% → 59.6%) and throughput at the last
healthy level rose by 10% (69.5 → 76.6 runs/min). On WS 2022 the effect was
small (+3% throughput at saturation). The benefit depends on the hardware.

**O-C6 — SQLite and PostgreSQL perform the same on this profile.** At the same
level the mixed ramps differ by under 2% in throughput and a few milliseconds in
dispatch p95. The workloads, not the database, saturate the CPU. Burst success
varied more between runs (SQLite 196 vs PostgreSQL 168 on 2022; 151 vs 150 on
2025) than between databases. Input for ADR-004.

O-C2 (process private bytes on Windows) from the smoke stage still applies.

## 6. Questions and proposals for the maintainers

| # | Type | Item |
| --- | --- | --- |
| Q-C1 | Proposal (changes accepted ADR-007 rule 8) | Mark an attempt "unknown to the agent" only when the agent's heartbeat proves it had **processed** that dispatch, for example by echoing the sequence number of the last dispatch it received. The agent registers an attempt when the dispatch arrives, not when the process starts. If a dispatch arrives for a newer attempt of a step the agent still runs, the agent stops the older attempt first. Fixes C-5. |
| Q-C2 | Proposal | Size the global concurrency limit from the server's capacity (installer default from the sizing guide) and alert when CPU stays above 85%. Optionally run the core and agent at higher process priority than step processes. |
| Q-C3 | Question | What duty cycle do the target automations have (share of a run spent computing vs waiting)? It decides whether the Base profile meets RNF-014 (section 4). |
| Q-C4 | Decision needed | Quota or another subscription for the final round (Base and high performance), with a non-burstable support machine. |

Answers (maintainers, 2026-10-22): Q-C1 approved as ADR-007 rule 8 (DEC-62);
Q-C2 approved (DEC-63; process priority goes to ADR-006); Q-C3 answered with an
initial duty-cycle assumption (browser 30%, API 10%, data 90%; mix about 40%) and
a provisional reference server of 16 vCPU / 32 GB (DEC-64); Q-C4: requirements
of the final round recorded in DEC-65. ADR-004 direction (SQLite) approved (DEC-61).

## 7. Open items

1. Final measurement with the Track A mechanism (DEC-60), on the Base profile, with 15-minute levels, the 24 h test and a non-burstable support machine.
2. Analysis script (summary per level and sizing guide): not written; the figures above were computed directly from `ramp.csv` and `burst-summary.json`.
3. Not measured by this prototype: real-time event latency (ADR-009) and schedule trigger delay (no scheduler).
