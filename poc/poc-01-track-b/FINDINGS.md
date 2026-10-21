# PoC-01 Track B — Findings

> Status: **Linux development run and Windows Server 2019 / 2022 / 2025 rounds on Azure complete.**
> Windows (DEC-55): 26/26 tests on each version, **0 invariant violations** in 6 × 1,000 injections and in 6 × 20 real server reboots.
> Linux: 0 violations in 2 × 1,000 injections.
> Disposable PoC (DEC-50). This report feeds ADR-007 (proposed) and ADR-004
> (pending). It does **not** decide either of them.

## 1. What was executed, and where

### 1.1 Windows Server rounds (Azure, DEC-55) — 2026-10-21

Run end to end with the Azure CLI orchestration in `scripts/azure/` (RUNBOOK.md section 2, automated mode), no RDP, NSG without inbound rules. One VM per Windows Server version, the three in parallel.

| Item | WS 2019 | WS 2022 | WS 2025 |
| --- | --- | --- | --- |
| OS build | 17763 | 20348 | 26100 |
| Azure image | `2019-datacenter-gensecond` 17763.9376.261010 | `2022-datacenter-g2` 20348.5761.261013 | `2025-datacenter-g2` 26100.33650.261013 |
| VM size / region | `Standard_D4s_v4` (4 vCPU, 16 GB), Spain Central | `Standard_D4s_v4`, Belgium Central | `Standard_D4s_v4`, Chile Central |
| CPU | Xeon Platinum 8272CL 2.60 GHz | Xeon Platinum 8370C 2.80 GHz | Xeon Platinum 8370C 2.80 GHz |
| Disk | Premium SSD 128 GB | same | same |
| Microsoft Defender | real-time protection **on**, no exclusions | same | same |
| .NET | SDK 10.0.402, runtimes 10.0.13 | same | same |
| Python / PostgreSQL | 3.13.16 / 16.15 (EDB installer), service `postgresql-x64-16` | same | same |
| Network-loss mode | **proxy** (firewall does not filter loopback) | proxy | proxy |
| Reboot mode | `Restart-Computer -Force` (scheduled task at start-up, SYSTEM) | same | same |
| Seeds (SQLite / PostgreSQL / reboot SQLite / reboot PostgreSQL) | 2019001 / 2019002 / 2019003 / 2019004 | 2022001 / 2022002 / 2022003 / 2022004 | 2025001 / 2025002 / 2025003 / 2025004 |

**Deviations from the suggested profile (RUNBOOK.md section 2), recorded as required:**

- The subscription ("Azure for Students") only allows five regions (`spaincentral`, `chilecentral`, `northcentralus`, `belgiumcentral`, `francecentral`) and has a quota of 6 vCPUs per region, 4 per VM family, and **0 for the DSv5 family**. `Standard_D4s_v5` was therefore impossible. `Standard_D4s_v4` has the same "Minimum" profile (4 vCPU, 16 GB) and was used on all three versions, **one VM per region**: different regions and slightly different CPUs (8272CL on 2019). The three VMs were driven only through environment variables (`POC_LOCATION`, `POC_VM_SIZE`, `POC_RG`, `POC_STATE_DIR`), without changing the scripts.
- The subscription needed the `Microsoft.Compute`, `Microsoft.Network` and `Microsoft.Storage` resource providers registered first.
- Azure warned that the `2022-datacenter-g2` image is scheduled for deprecation and will be blocked for new VMs after **2027-01-15**. Future rounds need another 2022 image.

**Code under test:** core, agent, common library, verifier and test steps are **byte-identical to the Linux run** (commit `4efda07`). Only the harness and test helpers changed, to fix Windows-only test-infrastructure defects (D-9 to D-11 below). Parts A–C and four reboot series ran at commit `86706e0`; the two reboot series rerun after D-11 (WS 2022 PostgreSQL, WS 2025 SQLite) ran at `b1d4727`.

| Activity | WS 2019 | WS 2022 | WS 2025 |
| --- | --- | --- | --- |
| A. Automated tests (13 scenarios × SQLite/PostgreSQL) | **26/26** (8.2 min) | **26/26** (7.7 min) | **26/26** (8.3 min) |
| B. Campaign, 1,000 injections, SQLite | **0 violations**, final verification ok | **0** | **0** |
| C. Campaign, 1,000 injections, PostgreSQL | **0 violations**, final verification ok | **0** | **0** |
| D. 20 real reboots, SQLite | **0 violations**, final verification ok | **0** | **0** |
| D. 20 real reboots, PostgreSQL | **0 violations**, final verification ok | **0** | **0** |
| HTTP/2 + mutual TLS agent ↔ core | works | works | works |
| Windows Firewall rule on loopback | **does not block** → proxy mode | does not block | does not block |
| Job Object errors in agent logs | none | none | none |

Raw data: `results/azure-2026-10-21/ws<version>/` — per-injection CSVs, campaign and reboot stdout, parameters, environment, test output, a digest of the core/agent logs (`log-digest.md`; the raw logs, about 95 MB per VM, are not committed), the round and reboot job logs, and the evidence of the failed earlier attempts (`round-run1.log`, `test-results-run1.txt`, `aborted-run2/`, `aborted-reboot-crash/`). Summaries: `summary-campaigns.md` and `summary-reboots.md` per version.

### 1.2 Linux development run — 2026-10-20

Everything below ran in a **Linux cloud container**; it showed the design holds before Windows was available.

| Item | Value |
| --- | --- |
| Machine | Cloud container, 4 vCPU (Intel Xeon @ 2.80 GHz), 15 GB RAM, no antivirus |
| OS | Ubuntu 24.04.5 LTS, kernel 6.18.44 |
| .NET | SDK 10.0.402, runtimes Microsoft.NETCore.App / AspNetCore.App 10.0.13 |
| Python | 3.13.16 |
| PostgreSQL | 16.15 (Ubuntu package), local cluster, `fsync=on`, `synchronous_commit=on` |
| SQLite | e_sqlite3 bundled with Microsoft.Data.Sqlite 10.0.12 (SQLitePCLRaw 2.1.12), WAL, `synchronous=FULL` |
| Code under test | commit `4efda07` (branch `poc/poc-01-track-b`), Release build; SHA-256 of the published DLLs in `results/linux-dev-2026-10-20/build-hashes.txt` |

| Activity | Result |
| --- | --- |
| Automated tests (26) | **26/26 passed** in 7.6 min |
| Campaign, 1,000 injections, SQLite (seed 20261020) | **0 invariant violations**, final quiesced verification ok |
| Campaign, 1,000 injections, PostgreSQL (seed 20261021) | **0 invariant violations**, final quiesced verification ok |
| Server reboot series | **simulated only** (2 cycles); superseded by the real Windows series |

Raw data: `results/linux-dev-2026-10-20/`. Reproduce a campaign with the same seed (`scripts/linux/run-campaign.sh <db> <dir> 1000 <seed>`; on Windows `Invoke-Campaign.ps1 -Seed`).

## 2. Campaign results

### 2.1 Windows Server (Azure)

One core, two agents of 4 slots, global limit 6 runs, per-flow limit 3, continuous workload; SQLite and PostgreSQL campaigns ran one after the other on each VM (about 3 h each, 06:00–12:00 UTC).

| | WS 2019 SQLite | WS 2019 PG | WS 2022 SQLite | WS 2022 PG | WS 2025 SQLite | WS 2025 PG |
| --- | --- | --- | --- | --- | --- | --- |
| core crash | 333 | 257 | 332 | 268 | 325 | 245 |
| agent crash | 334 | 245 | 310 | 244 | 349 | 271 |
| network loss (TCP proxy) | 333 | 231 | 358 | 233 | 326 | 238 |
| database restart (`Stop-Service`/`Start-Service`) | n/a | 267 | n/a | 255 | n/a | 246 |
| **Invariant violations** | **0** | **0** | **0** | **0** | **0** | **0** |
| Runs submitted = final after drain | 6,515 | 5,899 | 6,525 | 5,812 | 6,734 | 5,806 |
| Attempts interrupted | 1,678 | 1,260 | 1,663 | 1,281 | 1,859 | 1,301 |
| Stale results rejected by the ownership token | 449 | 349 | 461 | 326 | 527 | 300 |
| Drain time at the end | 12 s | 17 s | 14 s | 13 s | 18 s | 13 s |
| Core `engine_failure` (database unreachable, recovered) | — | 267 | — | 255 | — | 246 |

**Recovery after a core crash** (`TerminateProcess` of the core to the event, ms, p50 / p95 / max):

| | WS 2019 SQLite | WS 2019 PG | WS 2022 SQLite | WS 2022 PG | WS 2025 SQLite | WS 2025 PG |
| --- | --- | --- | --- | --- | --- | --- |
| Core ready | 667 / 2,133 / 5,060 | 1,161 / 2,017 / 5,156 | 652 / 1,621 / 4,355 | 664 / 1,951 / 4,264 | 667 / 2,121 / 4,840 | 1,162 / 2,113 / 5,724 |
| First step result accepted | 735 / 2,229 / 5,201 | 1,221 / 2,163 / 5,158 | 718 / 2,018 / 5,134 | 732 / 2,479 / 4,317 | 734 / 2,696 / 4,855 | 1,224 / 2,209 / 5,790 |

The p50 core recovery on Windows (≈0.65–1.2 s) is not slower than on Linux (≈1.2 s). The tails (p95 ≈ 2 s, max ≈ 5–6 s) are longer; this was not investigated (Defender on, shared Azure hosts). The PostgreSQL p50 on 2019 and 2025 (~1.16 s) is about 0.5 s higher than on 2022 (0.66 s); not investigated either.

### 2.2 Server reboot series (Windows, real reboots)

20 cycles per database per version, each ending with `Restart-Computer -Force`; times from the moment the harness requested the reboot (ms, p50 / max). "Core ready" and "first result" are measured from the harness start after boot.

| | WS 2019 SQLite | WS 2019 PG | WS 2022 SQLite | WS 2022 PG | WS 2025 SQLite | WS 2025 PG |
| --- | --- | --- | --- | --- | --- | --- |
| Downtime (reboot requested → first verification) | 24,562 / 26,730 | 24,108 / 25,957 | 19,490 / 22,653 | 21,038 / 22,797 | 26,334 / 31,550 | 26,014 / 30,903 |
| Core ready after harness start | 2,718 / 4,065 | 3,084 / 3,816 | 1,929 / 2,971 | 2,286 / 2,714 | 3,712 / 4,518 | 3,532 / 3,981 |
| First step result accepted | 5,614 / 7,759 | 6,394 / 7,629 | 4,666 / 6,193 | 5,098 / 6,078 | 7,734 / 8,854 | 7,420 / 8,867 |
| **Invariant violations (each cycle + final)** | **0** | **0** | **0** | **0** | **0** | **0** |

In the PostgreSQL series the core sometimes started before the PostgreSQL service accepted connections (`engine_failure` 1, 3 and 1 times) and recovered by itself. Each series took about 15 minutes, not the 1–2 h estimated in RUNBOOK.md.

### 2.3 Linux (reference)

Both campaigns ran in parallel on the same container (2026-10-20 21:15 to 2026-10-21 00:18 UTC).

| | SQLite | PostgreSQL |
| --- | --- | --- |
| Injections (core / agent / network / database restart) | 326 / 322 / 352 / n/a | 233 / 266 / 246 / 255 |
| **Invariant violations** | **0** | **0** |
| Runs submitted = final after drain | 7,919 | 6,674 |
| Attempts / interrupted | 55,218 / 1,732 | 46,504 / 1,334 |
| Stale results rejected | 530 | 336 |
| Core ready after crash, p50 / p95 / max (ms) | 1,194 / 1,271 / 1,459 | 1,200 / 1,266 / 2,796 |
| First result after crash, p50 / p95 / max (ms) | 1,256 / 1,355 / 1,493 | 1,294 / 1,367 / 2,804 |

Failed runs are expected in all campaigns: runs whose non-idempotent step (`b2` or `d`) was interrupted fail with category `interrupted` (DEC-22). No run was lost or left unfinished.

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
it reports INV-1 and INV-5 violations. That test passed on all three Windows versions.

## 3. Defects found during the PoC

| # | Defect | Found by | Fix | Relevance |
| --- | --- | --- | --- | --- |
| D-1 | **Stale dispatch after a partition.** A `Dispatch` sent just before a network partition stayed in the TCP buffers. The core declared the agent lost, re-dispatched the idempotent step to the other agent, which completed it. When the partition healed, the *same* TCP connection delivered the old dispatch and the agent executed the already completed step (INV-1 violation; the result itself was rejected by the ownership token, INV-5 held). Self-fencing did not help because the agent renewed its lease when an acknowledgement *arrived*, and old acknowledgements were buffered too. | Mini-campaign test on PostgreSQL (Linux) | The agent anchors its lease on the **send time** of the heartbeat the core acknowledged (echoed in `HeartbeatAck`) and refuses any dispatch outside the lease. With lease < lost timeout, an agent can only start or keep running an attempt before the moment the core may reassign it. | Protocol semantics for ADR-007 (see 4.1) |
| D-2 | Verifier read tables in separate statements and saw a half-applied commit (false INV-5). | PostgreSQL smoke run | Single snapshot (`REPEATABLE READ` / SQLite read transaction). | Verifier only |
| D-3 | Verifier read the ledger before the database snapshot (could miss evidence) and could not see violations a defective core had overwritten in the current rows. | Code review / mutation test flakiness | Ledger read after the snapshot; history checks on the append-only `transitions` table. | Verifier only; argues for keeping an append-only transition log in the product |
| D-4 | First version of the CA-009.3 test interrupted `b1` (idempotent) and `b2` (not idempotent) together; `b2` failed the run and the default policy cancelled `b1`'s retry, so the test expected the wrong thing. | Test run | Test now interrupts each kind of step while it runs alone. | Spec question, see 6 |
| D-5 | **Refused dispatches are reported as interruptions.** When an agent cannot start a dispatch (all slots still busy because a cancelled process had not exited yet, or the lease had expired, D-1 fix), it simply does not start it; the core notices through the in-flight list and marks the attempt `interrupted`. Safe (no invariant affected), but pessimistic. Seen on Windows too: 11–21 `no_free_slot` and 1–6 `dispatch_refused_lease_expired` per campaign. | Log review after the campaigns | **Not fixed** (would change the code the campaigns validated). Proposal: an explicit `DispatchRefused` message (Q-B7). | ADR-007 Part 1 |
| D-6 | Azure job wrapper (`scripts/azure/remote/launch.ps1`) lost terminating errors: the job died with task result 0x1, no `.exit` file and no message. First seen when the first `round` died at "build" on all three VMs; the cause could not be recovered (most likely the first `dotnet` run writing to stderr, see D-7). | First Windows round | Wrapper catches the error, logs it and always writes the exit code (`881ca2d`). | Orchestration only |
| D-7 | **Windows PowerShell 5.1 turns native stderr into terminating errors** under `$ErrorActionPreference = 'Stop'` when output is redirected. One failing test writing `[FAIL]` to stderr aborted the whole round (rest of the tests and both campaigns). | Second Windows round | `round.ps1` continues after the build and reports exit codes (`f72fbb8`). | Orchestration; any product script run by the Windows service or installer must not rely on `Stop` around native tools |
| D-8 | **`-Db` clashes with `-Debug`'s alias `db`** in advanced PowerShell scripts: `Invoke-Campaign.ps1`, `Register-RebootCycle.ps1` and the reboot job could not even bind their parameters ("The parameter 'Db' cannot be specified because it conflicts with the parameter alias of the same name for parameter 'Debug'"). No campaign or reboot series could have run as written. | First real campaign start on WS 2019 | Scripts made non-advanced, `-Db` interface kept, explicit checks for required parameters (`6009a31`). | PoC scripts; reminder that the RUNBOOK scripts had never run on Windows |
| D-9 | **`localhost` vs `127.0.0.1` on Windows Server 2022/2025.** 21–24 of 26 tests failed with "core did not become ready" on 2022 and 2025 (only the D-10 errors on 2019) although `core.log` showed `core_ready` within 200 ms. The harness connected to `https://localhost:<port>` while the core listens on 127.0.0.1 only; `localhost` resolves to `::1` first, and a **refused loopback TCP connect takes ≈2.0–2.1 s on 2022/2025 (≈1.0–1.3 s on 2019)**, which used up the harness's 2 s `ConnectTimeout` before IPv4 was tried. The agents (3 s timeout) did connect, but paid that delay on every reconnect. | First Windows test runs, then measured on each VM | Harness default `CoreHost` = `127.0.0.1` (the test certificates already carry that IP SAN) (`86706e0`). | **ADR-007 Part 1** (see 4.1.8) |
| D-10 | Test helper `TestEnv.Logs` read log files with `File.ReadAllText` (`FileShare.Read`) while the harness kept them open for writing: `IOException` "being used by another process" on Windows only. | First Windows test runs (4 failures on 2019) | Read with `FileShare.ReadWrite` (`86706e0`). | Tests only |
| D-11 | Harness crashed after reboot cycle 20/20 (all invariants ok) in 2 of 6 real reboot series (WS 2022 PostgreSQL, WS 2025 SQLite): stopping the workload cancelled an in-flight `SubmitRun`, gRPC surfaced it as `RpcException(Cancelled)` and `Workload.RunAsync` only handled `OperationCanceledException`, so the final drain and verification never ran. | Windows reboot series | Handle `RpcException(Cancelled)` when the workload token is cancelled (`b1d4727`); both series rerun from scratch with 0 violations. Crashed series kept in `aborted-reboot-crash/`. | Harness only |

Operational note (not a code defect): the first automation of part D treated "scheduled task not registered" as "series finished". Right after a boot, before the Task Scheduler service is up, `Get-ScheduledTask` returns nothing, so the next series was started or results uploaded too early. Completion must be read from the series output (`series finished`), not from the task state. The two series affected were the two D-11 crashes, which crashed on their own (stack traces in `aborted-reboot-crash/*/stdout.txt`) and were rerun anyway.

## 4. Findings for ADR-007 (agent–core protocol and step contract)

### 4.1 Part 1 — agent ↔ core (gRPC bidirectional stream, mTLS, protobuf)

1. **The proposal works on Windows Server 2019, 2022 and 2025.** The agent-initiated gRPC stream over HTTP/2 with mutual TLS carried every message type through 6,000 injections and 120 reboots; protocol version negotiation (CA-012.2) passed on all three. **The open point of ADR-007 is answered: Windows Server 2019 does not block HTTP/2 + TLS** for this Kestrel/SocketsHttpHandler stack (.NET 10). Agent `session_ended` reasons in the logs are all expected consequences of the injected faults (response ended when the core died, HTTP/2 ping timeout during network loss, lease cancellation); no TLS or ALPN error appeared. The WebSocket fallback is not needed on these grounds.
2. **Liveness needs explicit HTTP/2 keepalive on both ends.** Without it a silent partition leaves both ends believing the stream is alive. The PoC uses ping every 2 s with a 3–4 s timeout; on Windows the ping timeout is what detected network loss.
3. **A healed connection can deliver stale messages.** TCP does not lose the bytes buffered during a partition (D-1). The protocol must therefore define *lease semantics*, not only transport:
   - the core declares an agent lost `lost` ms after its last heartbeat and only then reassigns its attempts;
   - the agent holds a lease of `lease < lost` ms anchored on the **send time** of its latest acknowledged heartbeat (`HeartbeatAck.echo_sent_at_agent_ms`); outside it, the agent stops its attempts and refuses new dispatches;
   - this relies on both clocks measuring durations at roughly the same rate (monotonic clocks), not on synchronised wall clocks.
   Suggest adding these rules to ADR-007 Part 1 explicitly.
4. **Ownership token is necessary and sufficient on the core side.** Accepting a result only via a compare-and-set on `(current_attempt, status = running, agent)` rejected every stale result in all runs (Linux 866, Windows 2,412 in the campaigns); rejected results are recorded (`rejected_results`) for audit.
5. **Results need stable ids and a durable agent-side outbox.** Results are fsynced to an agent-local outbox before sending and resent until acknowledged; the core answers `ACCEPTED`, `DUPLICATE` or `STALE` by `result_id`. This gave CA-009.5 (recorded once) without the agent ever touching the database (AP-04).
6. **The Hello message must carry the agent's in-flight attempts**, including finished attempts whose result is still in the outbox. The core uses it to cancel attempts the agent no longer owns (CA-009.4) and to interrupt attempts the agent does not know about.
7. **Message size limits** and maximum in-flight results are not specified in ADR-007 (RF-004 says "defined in ADR"); the PoC did not need them but the product will.
8. **Address resolution and connect timeouts matter on Windows (D-9).** On Windows Server 2022/2025 a refused TCP connect, even on loopback, takes about 2 s, and `localhost` resolves to `::1` first. A client with a short connect timeout and a server bound to one address family may never connect. Proposal for ADR-007 / the agent configuration: the core listens on the address family it advertises (or both); the agent uses a connect timeout well above 2 s **per address** (or Happy-Eyeballs-style parallel attempts); configuration examples use the address or name the core actually listens on.

### 4.2 Part 2 — agent ↔ step (stdin/stdout JSON lines)

1. **ADR-007 does not say how the step learns the per-attempt marker.** The PoC sends it in the first stdin line. Suggest stating this in the ADR.
2. **Closing stdin is a useful "agent gone" signal**, and on Windows the agent puts every step in a **Job Object with kill-on-close**. This Windows-only code ran for the first time in these rounds: no `CreateJobObject` / `SetInformationJobObject` / `AssignProcessToJobObject` failure appears in any agent log across 6 campaigns and 6 reboot series (1,753 forced agent kills in the campaigns), and INV-1/INV-4 held. Whether every step process actually died with its agent was **not checked directly** (no process census during the campaigns; the VMs were rebooted afterwards). Track A (ADR-006) should add that measurement.
3. Version handshake on the first line and "non-marker stdout lines are logs" were straightforward to implement without an SDK (Python standard library only), supporting CA-004.2.

## 5. Inputs for ADR-004 (SQLite vs PostgreSQL)

ADR-004 is **not decided here**. Observations (Windows numbers are per version: 2019 / 2022 / 2025):

| Observation | SQLite | PostgreSQL |
| --- | --- | --- |
| Invariant violations, 1,000-injection campaigns (Linux + 3 Windows) | 0 in 4 campaigns | 0 in 4 campaigns |
| Invariant violations, 20 real reboots (3 Windows) | 0 in 60 reboots | 0 in 60 reboots |
| Failure modes covered | core, agent, network, server reboot | core, agent, network, database restart, server reboot |
| Core ready after crash, p50 (ms), Windows | 667 / 652 / 667 | 1,161 / 664 / 1,162 |
| Core ready after crash, max (ms), Windows | 5,060 / 4,355 / 4,840 | 5,156 / 4,264 / 5,724 |
| First result after reboot, p50 (ms), Windows | 5,614 / 4,666 / 7,734 | 6,394 / 5,098 / 7,420 |
| Runs completed in ~3 h of the same workload, Windows | 6,515 / 6,525 / 6,734 | 5,899 / 5,812 / 5,806 |
| Transient core errors | none | `engine_failure` during every database restart (267 / 255 / 246), all recovered; also at boot when PostgreSQL starts after the core |

The run-count difference is **not** a throughput benchmark: the PostgreSQL campaigns also spent time on ~250 database restarts each.

Qualitative points:

- **Same code, same guarantees, on all three Windows versions.** Both databases run behind one interface with portable SQL; the single-writer core (AP-04) fits SQLite's one-writer model.
- **SQLite has no "database restart" failure mode.** It lives inside the core process, so a core crash is also a database crash; the campaigns covered that 990 times on Windows with Defender real-time protection on and no exclusions, and the reboot series covered real OS restarts.
- **PostgreSQL adds failure modes the core must handle**: connection loss with possibly ambiguous commits, and a service that may come up after the core at boot. The PoC handled both with idempotency and reconnection. The product's Windows service should declare a dependency on the PostgreSQL service or tolerate its late start (as the PoC did).
- **Operations.** PostgreSQL brings a separate Windows service, upgrades, a service account and credentials (the PoC used `trust` on 127.0.0.1 on disposable VMs). SQLite needs a correct online-backup procedure (WAL) and attention to antivirus scanning of the database file — Defender was on in these rounds without visible effect on correctness; its performance effect is for Track C.
- **Not measured here** (Track C): write throughput and latency at the RNF-014 target, file growth.

## 6. Questions and proposals for the maintainers

| # | Type | Item |
| --- | --- | --- |
| Q-B1 | Proposal | Add lease semantics (lost timeout, agent lease anchored on heartbeat send time, refusal of dispatches outside the lease) to ADR-007 Part 1 (finding 4.1.3). |
| Q-B2 | Proposal | State in ADR-007 Part 2 that the marker travels in the first stdin line, and that stdin EOF means "stop now". |
| Q-B3 | Question | RF-023 names run states only in Portuguese. The PoC used `queued`, `running`, `succeeded`, `failed`, `cancelled`, `expired` as **provisional** English names. Confirm or choose others. |
| Q-B4 | Question | With the default error policy, a non-idempotent step interrupted in one parallel branch fails the run and cancels a pending retry of an interrupted idempotent sibling (D-4). Is that the intended RF-003 behaviour, or should siblings finish first? |
| Q-B5 | Question | A step that finished during a partition longer than the lost timeout has its result rejected; a non-idempotent step is then marked failed (`interrupted`) even though its effect happened. Should the UI/notifications distinguish "result arrived late and was rejected"? (The core records these in `rejected_results`.) |
| Q-B6 | Risk | Self-fencing means a **core outage longer than the lease (7 s) stops every running step**. Core restarts measured ~0.7–1.2 s p50 but up to ~6 s on Windows, and a whole server reboot is 20–30 s. Needs a decision: longer lease/lost values, or a planned-maintenance mode that drains agents first. |
| Q-B7 | Proposal | Add an explicit `DispatchRefused` agent message (D-5). |
| Q-B8 | Proposal | Add connection rules to ADR-007 Part 1: listen/advertise the same address family, per-address connect timeout comfortably above 2 s on Windows (finding 4.1.8, D-9). |
| Q-B9 | Decision | Close the ADR-007 open point "HTTP/2 + TLS on Windows Server 2019" as **verified working**; the WebSocket + JSON fallback is not needed for that reason (finding 4.1.1). |

## 7. Risks

| ID (proposed) | Risk | Status after the Windows rounds |
| --- | --- | --- |
| R-B1 | Stale messages after partitions cause duplicate execution if the protocol lacks lease rules (D-1). | Mitigated in the PoC by the lease rules; 0 violations in 8,000 injections. Keep Q-B1 and the fault tests permanent (RNF-005, R-15). |
| R-B2 | Lease correctness depends on timers: a long pause of the agent process (GC, VM freeze) between the lease check and starting a step could break the bound. | Not observed on Windows; still a design margin (lease 7 s vs lost 10 s), not measured directly. |
| R-B3 | Single-machine network-loss tests on Windows may be meaningless if Windows Firewall does not filter loopback. | **Confirmed** on 2019, 2022 and 2025: a Windows Firewall rule does not block loopback. All Windows campaigns used the harness TCP proxy. A firewall-based (or two-machine) test remains to be done if a real network cut is wanted. |
| R-B4 | Results on Linux may not carry over to Windows. | **Largely retired for correctness**: same code, same invariants, 0 violations on all three versions with Defender on. Windows-specific differences found were in timing (D-9) and tooling (D-6 to D-8, D-10), not in the core's guarantees. |
| R-B5 (new) | Windows TCP behaviour (≈2 s refused connect, `localhost` → `::1` first) can make agents fail to connect or reconnect slowly with an unlucky configuration (D-9). | Q-B8. |
| R-B6 (new) | Reboot recovery depends on start-up order: the core may start before PostgreSQL. | Handled in the PoC by retrying; product service must declare the dependency or keep retrying. |

## 8. Recommended next steps

1. Maintainers answer Q-B1 to Q-B9; update ADR-007 with the lease and connection rules and close the Windows Server 2019 HTTP/2 point if accepted.
2. Track A (isolation, ADR-006) measures directly that step processes die with the agent on Windows (Job Object kill-on-close), which this track only covered indirectly.
3. Track C measures throughput/latency of both databases at the RNF-014 target, with Defender on, before ADR-004 is written.
4. Before another Azure round: pick a non-deprecated Windows Server 2022 image (the `2022-datacenter-g2` image is blocked after 2027-01-15), and update the RUNBOOK durations (reboot series ≈15 min) and the default profile if the subscription has no DSv5 quota.
