# PoC-01 Track B — Findings

> Status: **Linux development run complete (0 violations in 2 × 1,000 injections); Windows Server rounds pending.**
> Disposable PoC (DEC-50). This report feeds ADR-007 (proposed) and ADR-004
> (pending). It does **not** decide either of them.

## 1. What was executed, and where

Everything below ran in a **Linux cloud container** (no Windows available to the
authors). Linux results show that the design holds; they are **not** a
substitute for the Windows Server rounds required by the plan (DEC-45, DEC-51).

| Item | Value |
| --- | --- |
| Machine | Cloud container, 4 vCPU (Intel Xeon @ 2.80 GHz), 15 GB RAM, no antivirus |
| OS | Ubuntu 24.04.5 LTS, kernel 6.18.44 |
| .NET | SDK 10.0.402, runtimes Microsoft.NETCore.App / AspNetCore.App 10.0.13 |
| Python | 3.13.16 |
| PostgreSQL | 16.15 (Ubuntu package), local cluster, `fsync=on`, `synchronous_commit=on` |
| SQLite | e_sqlite3 bundled with Microsoft.Data.Sqlite 10.0.12 (SQLitePCLRaw 2.1.12), WAL, `synchronous=FULL` |
| Code under test | commit `4efda07` (branch `poc/poc-01-track-b`), Release build; SHA-256 of the published DLLs in `results/linux-dev-2026-10-20/build-hashes.txt` |

| Activity | Where | Result |
| --- | --- | --- |
| Automated tests (26 = 13 scenarios × SQLite/PostgreSQL) | Linux | **26/26 passed** in 7.6 min (`results/linux-dev-2026-10-20/test-results.txt`) |
| Campaign, 1,000 injections, SQLite | Linux | 1,000 injections (seed 20261020): **0 invariant violations**, final quiesced verification ok |
| Campaign, 1,000 injections, PostgreSQL | Linux | 1,000 injections (seed 20261021): **0 invariant violations**, final quiesced verification ok |
| Server reboot series | Linux, **simulated only** (2 cycles: forced kill of every component + database restart) | 0 violations; logic exercised, not a real reboot |
| Windows Server 2019 / 2022 / 2025: tests, campaigns, 20-reboot series | — | **Pending — run on Windows** (`RUNBOOK.md`) |
| Network loss via Windows Firewall rule | — | **Pending — run on Windows**; Linux used the harness TCP proxy (not representative) |
| Windows Job Object (step processes die with the agent) | — | **Pending — run on Windows**; code compiled, never executed |
| HTTP/2 + TLS on Windows Server 2019 (ADR-007 open point) | — | **Pending — run on Windows** |

Raw data: `results/linux-dev-2026-10-20/` (CSV per injection, summary, test
output, environment). Reproduce a campaign with the same seed
(`scripts/linux/run-campaign.sh <db> <dir> 1000 <seed>`).

## 2. Campaign results (Linux)

Both campaigns ran in parallel on the same container (2026-10-20 21:15 to 2026-10-21 00:18 UTC), each with one core, two agents of 4 slots, global limit 6 runs, per-flow limit 3, continuous workload.

| | SQLite | PostgreSQL |
| --- | --- | --- |
| Injections | 1,000 | 1,000 |
| — core crash | 326 | 233 |
| — agent crash (down 0.5–15 s) | 322 | 266 |
| — network loss (0.5–15 s, TCP proxy) | 352 | 246 |
| — database restart (`pg_ctl stop -m immediate` + start) | n/a | 255 |
| **Invariant violations (after each injection + final)** | **0** | **0** |
| Runs submitted / final after drain | 7,919 / 7,919 | 6,674 / 6,674 |
| Runs succeeded / failed | 7,358 / 561 | 6,240 / 434 |
| Attempts / interrupted | 55,218 / 1,732 | 46,504 / 1,334 |
| Stale results rejected by the ownership token | 530 | 336 |
| Drain time at the end | 14 s | 18 s |

**Recovery time after a core crash** (from the forced kill to the event, ms; Linux, not representative of Windows):

| | SQLite (n=326) | PostgreSQL (n=233) |
| --- | --- | --- |
| Core ready (state restored, accepting agents): p50 / p95 / max | 1,194 / 1,271 / 1,459 | 1,200 / 1,266 / 2,796 |
| First step result accepted after restart: p50 / p95 / max | 1,256 / 1,355 / 1,493 | 1,294 / 1,367 / 2,804 |

Most of that time is .NET process start-up; the core itself reported 200–250 ms from process start to ready (`core_start_to_ready_ms` in the CSV details).

Failed runs are expected: they are runs whose non-idempotent step (`b2` or `d`) was interrupted and therefore failed with category `interrupted` (DEC-22), the default error policy then failed the run. No run was lost or left unfinished.

Full per-injection data: `results/linux-dev-2026-10-20/campaign-*.csv`; summary: `summary.md`.

### How the invariants were checked

After every injection the verifier reads, in this order: the harness submission
journal, one consistent database snapshot, then the step ledgers (each test step
appends `start` and `effect` records, fsynced, before reporting). At the end the
workload is drained and a full "quiesced" verification runs.

| Invariant | Main checks |
| --- | --- |
| INV-1 no completed step executed again | one accepted success per succeeded step; no attempt dispatched and no ledger `start`/`effect` after the success; no step reaching `succeeded` twice in the transition log |
| INV-2 no run lost | every acknowledged submission exists with the same run id; after draining, every run is final |
| INV-3 no queue request duplicated | one run per idempotency key; same key always answered with the same run (5% of submissions deliberately repeat a key, and failed submissions are retried with the same key) |
| INV-4 interrupted steps handled by idempotency | interrupted idempotent steps are retried (or exhaust attempts); non-idempotent ones fail with category `interrupted`, never get a second attempt and never produce two effects; no attempt stays `running` past the step timeout + lost timeout |
| INV-5 no result accepted without ownership | every accepted result belongs to the attempt that owned the step, on the agent it was dispatched to, with ledger evidence that it ran there; no attempt reaches a final status twice |

The verifier itself was tested: with the ownership check disabled in the core
(`--unsafe-skip-ownership-check`, test `INV_verifier_detects_violations_when_ownership_check_is_disabled`)
it reports INV-1 and INV-5 violations.

## 3. Defects found during the PoC

The campaign only counts on the final code; these were found by the tests and
smoke runs before it and are the most useful output of the PoC so far.

| # | Defect | Found by | Fix | Relevance |
| --- | --- | --- | --- | --- |
| D-1 | **Stale dispatch after a partition.** A `Dispatch` sent just before a network partition stayed in the TCP buffers. The core declared the agent lost, re-dispatched the idempotent step to the other agent, which completed it. When the partition healed, the *same* TCP connection delivered the old dispatch and the agent executed the already completed step (INV-1 violation; the result itself was rejected by the ownership token, INV-5 held). Self-fencing did not help because the agent renewed its lease when an acknowledgement *arrived*, and old acknowledgements were buffered too. | Mini-campaign test on PostgreSQL | The agent anchors its lease on the **send time** of the heartbeat the core acknowledged (echoed in `HeartbeatAck`) and refuses any dispatch outside the lease. With lease < lost timeout, an agent can only start or keep running an attempt before the moment the core may reassign it. | Protocol semantics for ADR-007 (see 4.1) |
| D-2 | Verifier read tables in separate statements and saw a half-applied commit (false INV-5). | PostgreSQL smoke run | Single snapshot (`REPEATABLE READ` / SQLite read transaction). | Verifier only |
| D-3 | Verifier read the ledger before the database snapshot (could miss evidence) and could not see violations a defective core had overwritten in the current rows. | Code review / mutation test flakiness | Ledger read after the snapshot; history checks on the append-only `transitions` table. | Verifier only; argues for keeping an append-only transition log in the product |
| D-5 | **Refused dispatches are reported as interruptions.** When an agent cannot start a dispatch (all slots still busy because a cancelled process had not exited yet — 16 cases — or the lease had expired, D-1 fix — 9 cases), it simply does not start it; the core notices through the in-flight list and marks the attempt `interrupted`. Safe (no invariant affected), but pessimistic: a non-idempotent step that never ran fails the run (3 such cases in the SQLite campaign). | Log review after the campaigns | **Not fixed** (would change the code the campaigns validated). Proposal: an explicit `DispatchRefused` message so the core returns the step to `pending` without consuming an attempt, and the agent counts a slot free only after the cancelled process exits. | ADR-007 Part 1 |
| D-4 | First version of the CA-009.3 test interrupted `b1` (idempotent) and `b2` (not idempotent) together; `b2` failed the run and the default policy cancelled `b1`'s retry, so the test expected the wrong thing. | Test run | Test now interrupts each kind of step while it runs alone. | Spec question, see 6 |

## 4. Findings for ADR-007 (agent–core protocol and step contract)

### 4.1 Part 1 — agent ↔ core (gRPC bidirectional stream, mTLS, protobuf)

1. **The proposal worked on Linux** for everything Track B needs: the agent-initiated stream carried Hello/Welcome, heartbeats, dispatch, cancel, results and acknowledgements, with mutual TLS (TLS 1.2/1.3, test CA generated at run time). Protocol version negotiation works (`Reject` on mismatch; CA-012.2 test). **HTTP/2 + TLS on Windows Server 2019 is still unverified.**
2. **Liveness needs explicit HTTP/2 keepalive on both ends.** Without it a silent partition leaves both ends believing the stream is alive. The PoC uses ping every 2 s with a 3–4 s timeout.
3. **A healed connection can deliver stale messages.** TCP does not lose the bytes buffered during a partition (D-1). The protocol must therefore define *lease semantics*, not only transport:
   - the core declares an agent lost `lost` ms after its last heartbeat and only then reassigns its attempts;
   - the agent holds a lease of `lease < lost` ms anchored on the **send time** of its latest acknowledged heartbeat (`HeartbeatAck.echo_sent_at_agent_ms`); outside it, the agent stops its attempts and refuses new dispatches;
   - this relies on both clocks measuring durations at roughly the same rate (monotonic clocks), not on synchronised wall clocks.
   Suggest adding these rules to ADR-007 Part 1 explicitly.
4. **Ownership token is necessary and sufficient on the core side.** Accepting a result only via a compare-and-set on `(current_attempt, status = running, agent)` rejected every stale result in all runs; rejected results are recorded (`rejected_results`) for audit.
5. **Results need stable ids and a durable agent-side outbox.** Results are fsynced to an agent-local outbox before sending and resent until acknowledged; the core answers `ACCEPTED`, `DUPLICATE` or `STALE` by `result_id`. This gave CA-009.5 (recorded once) without the agent ever touching the database (AP-04).
6. **The Hello message must carry the agent's in-flight attempts**, including finished attempts whose result is still in the outbox. The core uses it to cancel attempts the agent no longer owns (CA-009.4) and to interrupt attempts the agent does not know about. Periodic heartbeats carry the same list, which also catches a dispatch lost after the core committed it.
7. **Message size limits** and maximum in-flight results are not specified in ADR-007 (RF-004 says "defined in ADR"); the PoC did not need them but the product will.

### 4.2 Part 2 — agent ↔ step (stdin/stdout JSON lines)

1. **ADR-007 does not say how the step learns the per-attempt marker.** The PoC sends it in the first stdin line (the agent's start message, which also carries the protocol version and inputs). Suggest stating this in the ADR.
2. **Closing stdin is a useful "agent gone" signal.** On Linux, a step process survives a forced kill of the agent. The test step treats stdin EOF as an immediate stop; the agent also kills leftovers recorded in a pid directory on restart. On Windows the agent puts every step in a Job Object with kill-on-close (untested). The product needs one of these (Track A decides isolation, ADR-006).
3. Version handshake on the first line and "non-marker stdout lines are logs" were straightforward to implement without an SDK (Python standard library only), supporting CA-004.2.

## 5. Inputs for ADR-004 (SQLite vs PostgreSQL)

ADR-004 is **not decided here**: it depends on the Windows Server rounds. Observations from Linux:

| Observation (Linux) | SQLite | PostgreSQL |
| --- | --- | --- |
| Invariant violations in 1,000 injections | 0 | 0 |
| Failure modes covered | core, agent, network | core, agent, network, database restart |
| Core recovery, p50 / max (ms) | 1,194 / 1,459 | 1,200 / 2,796 |
| Runs completed in ~3 h of the same workload | 7,919 | 6,674 |
| Transient core errors during the campaign | none | 255 `engine_failure` (connection lost during database restarts), all recovered |

The run count difference is **not** a throughput benchmark: the PostgreSQL campaign also spent time on 255 database restarts and both campaigns shared the same 4 vCPUs.

Qualitative points:

- **Same code, same guarantees.** Both run behind one interface with portable SQL; the single-writer core (AP-04) fits SQLite's one-writer model without lock contention.
- **SQLite has no "database restart" failure mode.** It lives inside the core process, so a core crash is also a database crash; the campaign covered that. The plan's "database restart" injection does not apply to SQLite (approved: its 1,000 injections were spread over the other types).
- **PostgreSQL adds a failure mode the core must handle**: connection loss with possibly ambiguous commits. The PoC handled it with idempotency everywhere (submission keys, result ids, attempt reconciliation through the in-flight list), pool reset and reconnection. Logs show transient `engine_failure` entries during restarts, as expected, with no invariant violation.
- **Operations.** PostgreSQL brings a separate Windows service, upgrades, a service account and credentials to manage (the PoC used `trust` on 127.0.0.1 on a disposable VM to avoid putting a password on any command line, RF-011). SQLite needs a correct online-backup procedure (WAL) and attention to antivirus scanning of the database file — both to be measured on Windows.
- **Not measured here** (Track C): write throughput and latency at the RNF-014 target, file growth, and behaviour with Microsoft Defender scanning.

## 6. Questions and proposals for the maintainers

| # | Type | Item |
| --- | --- | --- |
| Q-B1 | Proposal | Add lease semantics (lost timeout, agent lease anchored on heartbeat send time, refusal of dispatches outside the lease) to ADR-007 Part 1 (finding 4.1.3). |
| Q-B2 | Proposal | State in ADR-007 Part 2 that the marker travels in the first stdin line, and that stdin EOF means "stop now". |
| Q-B3 | Question | RF-023 names run states only in Portuguese. The PoC used `queued`, `running`, `succeeded`, `failed`, `cancelled`, `expired` as **provisional** English names. Confirm or choose others. |
| Q-B4 | Question | With the default error policy, a non-idempotent step interrupted in one parallel branch fails the run and cancels a pending retry of an interrupted idempotent sibling (D-4). Is that the intended RF-003 behaviour, or should siblings finish first? |
| Q-B5 | Question | A step that finished during a partition longer than the lost timeout has its result rejected; a non-idempotent step is then marked failed (`interrupted`) even though its effect happened. This is the "honest limit" of RF-009, but operators will see it: should the UI/notifications distinguish "result arrived late and was rejected"? (The core records these in `rejected_results`.) |
| Q-B7 | Proposal | Add an explicit `DispatchRefused` agent message (D-5). |
| Q-B6 | Risk | Self-fencing means a **core outage longer than the lease (7 s) stops every running step**. Core restarts measured ~1.2 s on Linux, but Windows service restarts, updates or a slow database start may exceed it. Needs a decision: longer lease/lost values, or a planned-maintenance mode that drains agents first. |

## 7. New risks

| ID (proposed) | Risk | Mitigation proposed |
| --- | --- | --- |
| R-B1 | Stale messages after partitions cause duplicate execution if the protocol lacks lease rules (D-1). | Q-B1; keep the mini-campaign and fault tests permanent (RNF-005, R-15). |
| R-B2 | Lease correctness depends on timers: a long pause of the agent process (GC, VM freeze) between the lease check and starting a step could break the bound. | Keep a margin between lease and lost timeout (PoC: 7 s vs 10 s); measure pause behaviour on Windows. |
| R-B3 | Single-machine network-loss tests on Windows may be meaningless if Windows Firewall does not filter loopback. | `Test-FirewallBlock.ps1` decides per round; two-machine variant if needed. |
| R-B4 | Results on Linux may not carry over to Windows (process kill semantics, HTTP/2/TLS stack, file flush behaviour, Defender). | Windows rounds per `RUNBOOK.md` before ADR-004/ADR-007 are accepted. |

## 8. Recommended next steps

1. Run `RUNBOOK.md` on Windows Server 2019, 2022 and 2025 (tests, two campaigns, two 20-reboot series each) and send the zips back.
2. Maintainers answer Q-B1 to Q-B6; update ADR-007 with the lease rules if accepted.
3. Track A (isolation) can reuse the step contract findings (4.2) and must replace the stdin-EOF/pid-file safety net with the chosen Windows mechanism.
4. Track C measures throughput/latency of both databases at the RNF-014 target before ADR-004 is written.
