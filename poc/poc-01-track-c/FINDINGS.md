# PoC-01 Track C — Findings

> Status: **final round done (2026-10-24/25) on the Minimum profile (4 vCPU),
> Windows Server 2019, 2022 and 2025**, after the preliminary round of
> 2026-10-21 (sections 1 to 7, kept as history). Per DEC-66/DEC-67 the final
> round measures without the Track A isolation mechanism and only on the
> profile the Azure quota allows; other profiles are calculated. Disposable PoC
> (DEC-50). Decisions taken from these results: DEC-67 to DEC-71 (ADR-004
> accepted, ADR-007 Part 2 accepted, RNF-014 final values); see
> `docs/poc/poc-01-report.md` on `main`.

# Final round (2026-10-24/25)

## F.1 What was executed

| Item | WS 2019 | WS 2022 | WS 2025 |
| --- | --- | --- | --- |
| Measured server | `Standard_D4s_v4` (4 vCPU, 16 GB, Premium SSD), Chile Central, Xeon Platinum 8370C 2.8 GHz, build 17763 | same size, Belgium Central, Xeon Platinum 8370C 2.8 GHz, build 20348 | same size, Spain Central, Xeon Platinum 8272CL 2.6 GHz, build 26100 |
| Support machine (non-burstable, DEC-65) | `Standard_D2ds_v4` | `Standard_D2as_v4` | `Standard_D2ds_v4` |
| Software | .NET 10.0.402, Python 3.13.16, Playwright 1.64.0 (Chromium), PostgreSQL 16.15; Defender real-time protection on, no exclusions | same | same |

`Standard_D2as_v4` was refused for capacity in France Central and North
Central US, and `Standard_D2d_v4`/`D2s_v3` too, so WS 2019 ran in Chile
Central and two support machines are `D2ds_v4` (all three are 2-vCPU,
non-burstable D-series). Orchestration: `scripts/azure/` (RUNBOOK section 3)
with the per-version drivers kept outside the repository; the code under
measurement is the commit named in each zip (`poc-<commit>.zip`).

Matrix, in order, per version (code `5ab545e`, C-5 fix):

1. Automated tests (prepare job).
2. W1 ramp, SQLite, levels 1, 2, 4, 6, 8, 10 × 10 min (C-5 check at saturation).
3. 200-trigger burst, SQLite, global limit 20.
4. WS 2022 only: long test, mixed load, SQLite, level 3 (73–79% CPU), planned for 24 h and stopped at 20 h by the job's scheduled-task limit (C-10).
5. Mixed ramp, SQLite and PostgreSQL, levels 1, 2, 3, 4, 6 × **15 min** (plan value).
6. 200-trigger burst, PostgreSQL, global limit 20.
7. Fault campaign, 300 injections per database (Track B regression).

Then, on the same VMs:

- Round "extra" (code `81b768f`): tests again; burst and W1 ramp with step processes at below-normal priority (O-C1).
- Round 2 (code `050a6c3`, ADR-007 rule 9 `DispatchRefused`): tests again; burst at limit 20; bursts at the **sized limit of 4** (DEC-63), SQLite and PostgreSQL; fault campaign.
- Round 3 (code `b866140`): tests again; the PostgreSQL campaign again with its own seeds (C-9).
- Round 4 (code `aef086e`, refusal instead of fencing for attempts not yet started, C-11): tests twice; bursts at limit 20 and 4, SQLite.
- Round 5, WS 2019 only (code `4947100`, C-8 test fix): tests three times.
- WS 2022, after its matrix (code `1550ae7`, test code identical to `4947100`): tests twice; bursts at limit 20 (SQLite) and 4 (SQLite and PostgreSQL); fault campaign with its own seeds.

Every load run ends with the Track B invariant verification after draining.
Raw data: `results/azure-final-2026-10-24/ws<version>/` (CSV, JSON, stdout,
environment, job logs; raw core/agent logs summarised in `log-digest.md`).

## F.2 Results

**Automated tests on Windows** (SQLite and PostgreSQL):

| Code | WS 2019 | WS 2022 | WS 2025 |
| --- | --- | --- | --- |
| `5ab545e` (28 tests) | 26/28: 2 PostgreSQL tests failed, test races (C-8) | 28/28 | 28/28 |
| `81b768f` (28 tests) | 28/28 | not run | 27/28: `CA_008_7` failed, missing rule 9 (C-7) |
| `050a6c3` (30 tests) | 30/30 | not run | 30/30 |
| `b866140` (30 tests) | 29/30: rule 8 test (C-11) | not run | 29/30: rule 8 test (C-11) |
| `aef086e` (30 tests) | 29/30 (`CA_009_5`, PostgreSQL, test race C-8), then 30/30 | not run | 30/30 twice |
| `4947100` / `1550ae7` (30 tests, final) | **30/30 three times** | **30/30 twice** | – (`aef086e` differs only in `CA_009_5`) |

Each run of the suite is kept in `results/azure-final-2026-10-24/ws<version>/tests/`.

**W1 ramp to saturation (C-5 check):**

| Version | Stopped at (CPU) | Last healthy: runs/min, CPU | Dispatch p95 max | Attempts interrupted | Failed runs |
| --- | --- | --- | --- | --- | --- |
| WS 2019 | 4 (89.6%) | 2: 38.2/min, 70.0% | 100 ms | **0** | 0 |
| WS 2022 | 4 (87.1%) | 2: 50.5/min, 68.3% | 102 ms | **0** | 0 |
| WS 2025 | 4 (87.0%) | 2: 45.5/min, 73.7% | 107 ms | **0** | 0 |

In the preliminary round the same ramp on WS 2022 at 86% CPU produced the C-5
INV-1 violation; here the WS 2022 ramp ran 1,610 attempts, the saturated level
included, without one interruption.

**Mixed ramp, 15-minute levels:**

| Version | DB | Levels (CPU avg) | Last healthy: runs/min, CPU | Dispatch p95 max | API p95 max | Failed runs |
| --- | --- | --- | --- | --- | --- | --- |
| WS 2019 | SQLite | 1 (34.5), 2 (67.1), 3 (83.0), 4 (85.3) | 3: 62.1/min, 83.0% | 107 ms | 81 ms | 0 |
| WS 2019 | PostgreSQL | 1 (34.0), 2 (66.2), 3 (83.1), 4 (84.8), 6 (86.3) | 4: 60.7/min, 84.8% | 164 ms | 80 ms | 0 |
| WS 2022 | SQLite | 1 (29.6), 2 (57.7), 3 (73.1), 4 (81.9), 6 (84.6) | 6 (all levels): 88.1/min, 84.6% | 110 ms | 52 ms | 0 |
| WS 2022 | PostgreSQL | 1 (29.7), 2 (58.7), 3 (73.6), 4 (81.4), 6 (83.7) | 6 (all levels): 87.2/min, 83.7% | 111 ms | 55 ms | 0 |
| WS 2025 | SQLite | 1 (35.4), 2 (67.1), 3 (77.3), 4 (84.4), 6 (87.6) | 4: 74.0/min, 84.4% | 129 ms | 39 ms | 0 |
| WS 2025 | PostgreSQL | 1 (32.9), 2 (59.3), 3 (76.1), 4 (82.9), 6 (86.8) | 4: 73.0/min, 82.9% | 164 ms | 39 ms | 0 |

Memory peaked at 26% of 16 GB (WS 2025, PostgreSQL, level 6). Core private
bytes stayed at 25–31 MB at every level.

**200-trigger bursts** (200 published flows, triggered within 60 s):

| Version | DB | Global limit | Code | Succeeded | Queue wait p50 / p95 | All final after | Attempts interrupted (attempts self-fenced by the agent / "agent lost" events) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| WS 2019 | SQLite | 20 | `5ab545e` | 157 | 102 s / 219 s | 324 s | 322 (272 / 96) |
| WS 2019 | PostgreSQL | 20 | `5ab545e` | 165 | 131 s / 246 s | 326 s | 302 (205 / 151) |
| WS 2019 | SQLite, below-normal steps | 20 | `81b768f` | 148 | 123 s / 250 s | 364 s | 362 (265 / 222) |
| WS 2019 | SQLite | 20 | `050a6c3` | 161 | 113 s / 213 s | 317 s | 258 (241 / 146), 18 refused |
| WS 2019 | SQLite | **4** | `050a6c3` | **200** | 50 s / 87 s | 155 s | **0** |
| WS 2019 | PostgreSQL | **4** | `050a6c3` | **200** | 50 s / 86 s | 156 s | **0** |
| WS 2019 | SQLite | 20 | `aef086e` | 168 | 96 s / 239 s | 327 s | 278 (203 / 154), 28 refused |
| WS 2019 | SQLite | **4** | `aef086e` | **200** | 49 s / 85 s | 153 s | **0** |
| WS 2022 | SQLite | 20 | `5ab545e` | 200 | 39 s / 66 s | 152 s | 107 (102 / 0) |
| WS 2022 | PostgreSQL | 20 | `5ab545e` | 191 | 28 s / 80 s | 156 s | 102 (92 / 20) |
| WS 2022 | SQLite | 20 | `1550ae7` | 187 | 77 s / 118 s | 191 s | 121 (111 / 20), 1 refused |
| WS 2022 | SQLite | **4** | `1550ae7` | **200** | 30 s / 50 s | 118 s | **0** |
| WS 2022 | PostgreSQL | **4** | `1550ae7` | **200** | 36 s / 64 s | 129 s | **0** |
| WS 2025 | SQLite | 20 | `5ab545e` | 200 | 54 s / 85 s | 164 s | 65 (65 / 0) |
| WS 2025 | PostgreSQL | 20 | `5ab545e` | 200 | 51 s / 72 s | 155 s | 67 (58 / 20) |
| WS 2025 | SQLite, below-normal steps | 20 | `81b768f` | 199 | 43 s / 93 s | 166 s | 115 (114 / 0) |
| WS 2025 | SQLite | 20 | `050a6c3` | 169 | 62 s / 205 s | 292 s | 236 (220 / 79), 16 refused |
| WS 2025 | SQLite | **4** | `050a6c3` | **200** | 40 s / 65 s | 131 s | **0** |
| WS 2025 | PostgreSQL | **4** | `050a6c3` | **200** | 39 s / 65 s | 132 s | **0** |
| WS 2025 | SQLite | 20 | `aef086e` | 194 | 57 s / 112 s | 210 s | 138 (102 / 75), 17 refused |
| WS 2025 | SQLite | **4** | `aef086e` | **200** | 39 s / 66 s | 134 s | **0** |

No burst lost or duplicated a run; every one verified clean after draining.

**Long test (WS 2022, mixed, SQLite, level 3; planned 24 h, 20 h measured):**

Task Scheduler ended the job at 20 h 00 min (result `0x41306`, task
terminated by its execution time limit, C-10): the harness, core, agent and
step processes were killed, so the harness never wrote its level summary. The
figures below come from the data written during the run
(`process-samples.csv`, `counters.csv`) and from the platform database
(`results/hourly-from-database.csv`).

| Measure | Hours 0–1 | Hours 2–19 | Trend |
| --- | --- | --- | --- |
| Runs per hour | 4,669 / 4,683 | 4,563 to 4,904 | flat; 94,882 runs in total |
| Dispatch p95 (target 2 s) | 100 ms | 100–101 ms every hour | flat; max 1,266 ms |
| Run duration p50 | 2.27 s | 2.10–2.30 s | flat |
| Core private bytes | 26 → 32 MB (warm-up) | 31–34 MB | +0.135 MB/h after warm-up (linear fit, hours 2–20) |
| Agent private bytes | 43–44 MB | 43–45 MB | −0.003 MB/h |
| Core / agent handles, threads | 534–648 / 1,171–1,297; 20–25 | same ranges | flat |
| Server memory | 18.3% | 18.6–19.5% | +0.2 GB in 20 h |
| Server CPU | 78% | 72–79% | – |

- 94,880 runs succeeded; one was running when the task was killed and one W3
  run failed at the same second (its step process was killed): no failure is
  attributable to the platform. No attempt was interrupted.
- Verifier on the database afterwards (not quiesced, the cluster was dead):
  INV-1, INV-2, INV-3 and INV-5 clean; the only INV-4 entry is the attempt
  that was running at the kill.
- The core grew about 2 MB between hours 2 and 20, which matches SQLite's
  default page cache (2 MB per connection) filling as the database grows to
  95k runs. This explanation is likely but not proven; the 24 h test on the
  reference server before 1.0 (DEC-67) settles it.

**Fault campaigns (Track B regression), 300 injections each, 0 violations in every one:**

| Version | DB | Code | Faults (core / agent / network / DB restart) | Core ready after crash p50 / max | First result p50 / max | Runs (all final) |
| --- | --- | --- | --- | --- | --- | --- |
| WS 2019 | SQLite | `5ab545e` | 93 / 100 / 107 / – | 660 / 3,009 ms | 730 / 3,428 ms | 1,825 |
| WS 2019 | PostgreSQL | `5ab545e` | 67 / 75 / 73 / 85 | 1,097 / 3,615 ms | 1,111 / 3,675 ms | 1,701 |
| WS 2019 | SQLite | `050a6c3` | 93 / 100 / 107 / – (same seed) | 659 / 1,768 ms | 724 / 1,844 ms | 1,904 new (3,729 in the database) |
| WS 2019 | PostgreSQL | `b866140` | 77 / 91 / 71 / 61 | 1,154 / 3,679 ms | 1,216 / 4,606 ms | 1,724 |
| WS 2022 | SQLite | `5ab545e` | 106 / 101 / 93 / – | 650 / 4,031 ms | 718 / 4,032 ms | 1,837 |
| WS 2022 | PostgreSQL | `5ab545e` | 79 / 79 / 68 / 74 | 664 / 3,053 ms | 734 / 4,652 ms | 1,794 |
| WS 2022 | SQLite | `1550ae7` | 84 / 115 / 101 / – | 651 / 2,648 ms | 718 / 2,845 ms | 1,905 |
| WS 2022 | PostgreSQL | `1550ae7` | 85 / 67 / 71 / 77 | 666 / 2,396 ms | 733 / 2,451 ms | 1,698 |
| WS 2025 | SQLite | `5ab545e` | 108 / 100 / 92 / – | 676 / 3,812 ms | 742 / 4,704 ms | 1,854 |
| WS 2025 | PostgreSQL | `5ab545e` | 73 / 76 / 78 / 73 | 1,174 / 4,235 ms | 1,237 / 4,293 ms | 1,665 |
| WS 2025 | SQLite | `050a6c3` | 108 / 100 / 92 / – (same seed) | 671 / 4,046 ms | 740 / 4,049 ms | 1,923 new (3,777 in the database) |
| WS 2025 | PostgreSQL | `b866140` | 71 / 75 / 85 / 69 | 1,171 / 3,367 ms | 1,233 / 3,368 ms | 1,752 |

In total **3,600 injected faults on Windows (12 campaigns), 0 invariant
violations**, every campaign ending with a clean verification after draining.

Linux development check of the C-5 fix (not representative): 276 of 300
injections, 0 violations; the run hit the container's time limit before its
final drained verification.

## F.3 Defects found in the final round

| # | Defect | Found by | Status |
| --- | --- | --- | --- |
| C-5 | (preliminary round) false "unknown to agent" under saturation | – | **Fixed** (`5ab545e`): Dispatch carries a per-session `dispatch_seq`; Heartbeat echoes the highest one processed before it built `in_flight`; the core marks an attempt unknown only on that proof; the agent registers an attempt when the dispatch arrives and starts the process on another thread; a newer attempt of a running step stops the older one first. Test `ADR_007_rule_8_slow_attempt_start_is_not_unknown_to_agent` (start delayed 4.5 s) fails on the old code (0/3 runs succeed) and passes on the new one |
| C-7 | ADR-007 rule 9 (`DispatchRefused`, accepted in DEC-56) was never implemented in the PoC. A refusal (lease expired right after connecting, no slot, start failure) was reconciled as "unknown to the agent" and failed a non-idempotent step; with the C-5 fix that happens on the next heartbeat. Seen as `CA_008_7` failing once on WS 2025 / PostgreSQL | Automated tests, WS 2025 | **Fixed** (`050a6c3`): `DispatchRefused` sent only when no process started and before any heartbeat that stops listing the attempt; the core reads the heartbeat report before the refusals, marks the attempt `refused`, returns the step to the queue after 500 ms and does not count refused attempts against `MaxAttempts`. Test `ADR_007_rule_9_refused_dispatch_returns_step_without_consuming_an_attempt` fails without the core handling (0/3) and passes with it |
| C-8 | Three recovery tests depended on timing: the INV-5 mutation test and `CA_009_5` cut the agent off when the database marked an attempt running, which happens at dispatch (the dispatches were still in the test proxy and never reached the agent); `CA_009_3` used the 2 s test lease and one heartbeat ack arrived 2.1 s late, so the agent correctly self-fenced the non-idempotent step | Automated tests, WS 2019 / PostgreSQL | **Fixed** (`58025c0`, `4947100`): the tests wait for the agent's own log and check only attempts the agent started; `CA_009_3` uses lease 6 s / lost 8 s |
| C-10 | `launch.ps1` registered every Azure job as a scheduled task with a 20 h execution limit; the 24 h test was terminated at 20 h without an exit file | Long test, WS 2022 | **Fixed** (`1550ae7`): 72 h limit. The long test is reported with 20 h |
| C-11 | When the lease expired, the agent self-fenced attempts whose process had not started yet; the core then reconciled them as "unknown to the agent" and retried them, spending attempts. Seen as the rule 8 test failing once on WS 2019 and WS 2025: the first Hello took about 2 s with the tests' 2 s lease | Automated tests, round 3 | **Fixed** (`aef086e`): such attempts are refused (rule 9) before they leave the heartbeat; `TryBeginStart` / `TryCancelBeforeStart` close the race with the start task, so a refused attempt can never start its process. The rule 8 test uses lease 6 s |
| C-9 | The repeated campaign reused the first round's seeds: the PostgreSQL database name already existed and the SQLite campaign continued in the first round's work directory (same database, CSV appended) | Round 2 | **Fixed** (`b866140`): `-SeedOffset` and `-Label` in the campaign job; PostgreSQL campaign rerun in round 3. The repeated SQLite campaign kept the first seeds (same fault schedule, different timing) and is reported as such |

## F.4 Observations

**F-O1 — The global limit, not the lease, protects the server (DEC-63).**
With the limit sized to the server (4 on 4 vCPU), all 8 bursts at that limit
completed 200/200, on every version and database, with no attempt
interrupted, self-fenced or refused; the queue absorbed the burst and all runs
were final after 118–156 s. At limit 20 (five times the CPU capacity) the agent went
more than the 7 s lease without a heartbeat acknowledgement: it self-fenced
its attempts (ADR-007 rule 3) and the core declared it lost. Correctness held
(no loss, no duplicate, no INV violation), but 32 to 43 runs (52 with below-normal priority) exhausted their
five attempts on WS 2019, and the result varied from run to run on WS 2022
(187 to 200) and WS 2025 (169 to 200). Refusing not-yet-started attempts
(C-11) helped a little (WS 2019: 168 vs 157–161; WS 2025: 194 vs 169) without
changing the picture. The defaults heartbeat 2 s, lease 7 s, lost 10 s are therefore
kept (DEC-69); raising them would only delay the same outcome.

**F-O2 — Below-normal priority for step processes does not help.** Same burst,
same code otherwise: 148 vs 157 successes on WS 2019, 199 vs 200 on WS 2025,
more self-fenced attempts on both; W1 ramp throughput within 2%. Windows'
priority classes do not stop 20 browsers on 4 vCPU from starving the agent.
Not adopted (DEC-70); left to ADR-006 with the isolation mechanism.

**F-O3 — The non-burstable support machine matters.** WS 2025 (same CPU as
the preliminary round) went from 2 to 4 healthy mixed runs and from 60.7 to
74.0 runs/min. The preliminary W2 and mixed figures were limited by the
burstable support machine (O-C4).

**F-O4 — SQLite and PostgreSQL perform the same.** At equal levels the mixed
ramps differ by at most 2% in throughput; dispatch p95 is a few tens of
milliseconds higher with PostgreSQL at saturation (164 ms vs 107–129 ms).
Neither database was the bottleneck anywhere (ADR-004, DEC-68).

**F-O5 — Calculated profiles.** With the final-round fit (`c` = 1.12–1.30
cores per busy mixed run, `b` = 0.06–0.15 cores; the guide uses the worst case), 20 concurrent mixed runs at
the DEC-64 duty cycle of 40% need about 12.4 vCPU at 85% CPU: the provisional
16 vCPU / 32 GB reference server holds with about 25% headroom (DEC-70). The
sizing guide is in `docs/poc/poc-01-report.md`.

## F.5 Open items

1. Mixed ramp with 20 concurrent runs and a full 24 h test on the reference server (16 vCPU), with the ADR-006 mechanism, before 1.0 (DEC-67).
2. Real duty cycle of adopters' automations (R-17).
3. Not measured by this prototype: real-time event latency (ADR-009) and schedule trigger delay (no scheduler).
4. Analysis script for the nightly CI load test: not written; figures computed directly from `ramp.csv`, `burst-summary.json`, `campaign.csv` and `process-samples.csv`.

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

1. ~~Final measurement~~ — done in the final round on the Minimum profile without the Track A mechanism (DEC-66, DEC-67); see section F. The Base/reference-server measurement stays open for 1.0 (F.5).
2. Analysis script (summary per level and sizing guide): not written; the figures above were computed directly from `ramp.csv` and `burst-summary.json`.
3. Not measured by this prototype: real-time event latency (ADR-009) and schedule trigger delay (no scheduler).
