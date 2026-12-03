# Autonomous execution state

Continuity document of the autonomous delivery mission (maintainer directive of 12/11/2026): what was verified,
what was done, what is in progress and the exact next task. A new session reads this file first, then checks it
against Git and GitHub; the repository wins when they differ. It is a working record, not a source of truth:
requirements, decisions and criteria stay where `docs/README.md` says.

Last update: 03/12/2026.

## Current state (03/12/2026, after the M8 close): the maintainer's answers (DEC-161)

- The maintainer answered the M8 open actions on 03/12/2026 (DEC-161): publish 1.0.0 while the repository is
  private (the maintainer makes it public), push the tags, do the accessibility pass, choose a diagnosis
  proposal, delete the test group.
- Done in the PR after #167: `GET /attempts/{id}` serves the masked error to holders of `data.view`, shown on
  the logs screen; the screen reader pass in Chromium's accessibility tree (`web/e2e/screen-reader.spec.ts`,
  finding A-6 fixed); `release.yml` gains `publish`, which creates the GitHub release on an existing tag;
  notes in `docs/releases/1.0.0.md`.
- Tags: `v0.4.0` (`95c6793`), `v0.5.0` (`211d5f7`) and `v1.0.0` (`36f3e6a`, the merge of #168) created on
  03/12/2026 by the `tag` workflow with the maintainer's secret `ARP_TAG_TOKEN` (the job's own token is refused a
  ref to commits with workflow files; this session may not create refs or releases).
- Release 1.0.0 published on 03/12/2026, on the maintainer's instruction, by `release.yml` run 47206965485 from
  main (`36f3e6a`) with `publish`: the three win-x64 ZIPs, the SBOM, `SHA256SUMS` and `SHA256SUMS.sig`, verified
  again here with `eng/release.py verify` against `eng/release-signing-key.pub.pem`. The repository is still
  private; making it public is the maintainer's act.
- Left to the maintainer: delete
  `rg-automatrpa-test` (no delete tool here, and the workaround through a deployment script was refused; the VMs
  are deallocated); listening with NVDA and the real contrast themes.

## Current state (03/12/2026, earlier): M8 delivered, the v1 candidate

- The maintainer answered the M8 pending actions on 29/11/2026 (DEC-152): the RNF-014 run on the reference
  server and the 24 h soak waived; the six v1 publication criteria and R-11 accepted; the release key created
  (Azure Key Vault, DEC-153); the Windows checks on Azure VMs (DEC-154); provisional decisions DEC-120 to
  DEC-151 confirmed; open findings resolved autonomously (DEC-155 to DEC-160).
- Windows validation on Azure (`docs/quality/windows-validation.md`): W-3 to W-9 passed on Windows Server
  2022 (A) and 2025 (B); findings V-1 to V-9 fixed in PRs #162, #164, #165 and #166 (V-3 confirmed on B with
  build 0.9.0-validation.4, see the report).
- `docs/plan/m8-report.md` records the M8 as delivered; M8 is in `eng/milestones.json`; GitHub milestone 6
  and issues #147 to #154 closed by the close PR.
- Open for the maintainers: make the repository public and publish a release (DEC-152 item 3); push the tags
  `v0.4.0` (`95c6793`) and `v0.5.0` (`211d5f7`), which the proxy here refuses; the NVDA and contrast-theme
  pass of the accessibility review; the two diagnosis proposals of the Windows validation record (attempt
  errors in the API; the reason of a refused dispatch).
- PR #163 (web UI redesign) is open and outside the M8.
- The Azure test VMs (arp-a, arp-b, arp-dc) were deallocated on 03/12/2026 after the validation; deleting the
  group `rg-automatrpa-test` (DEC-154 item 6) is left to the maintainer, since this environment has no tool that
  deletes a resource group. The release group with the Key Vault stays.
- Local environment notes: the CA1859 errors of AutomatRpa.Agent.Tests appear only with the local SDK
  (`-p:RunAnalyzers=false` for a full local build); the Linux CI job hung once in the Hosts tests on PR #165
  and passed on its one re-run.

## Earlier state (29/11/2026): M8 code on main, exit pending human actions

- Merged: #148 as PR #158 (`2317880`); #151 as PR #159 (`0da9716`), with the reproducibility fix (the
  orchestration module's `[LoggerMessage]` methods in one class, `Log`, checked by
  `ReproducibleBuildTests`); #152 and #150 as PR #160 (accessibility fixes and review, the guides in
  `docs/guides/`, `--run-limit` of DEC-151 and the CI-scale load test).
- `docs/plan/m8-report.md` records the M8 as **not delivered**: RNF-014 on the reference server and the 24 h
  soak, the six v1 publication criteria of the Discovery report, and R-11 are maintainers' actions. The M8
  stays out of `eng/milestones.json` until then.
- `load.yml` ran on the GitHub runners (run 46303563710): Linux passes; Windows Server 2022 (2 vCPU) fails
  with 24 of 220 runs interrupted by the agent's lease, an overload of 8 times the installer's default limit
  for 2 vCPU, recorded in `docs/quality/load-test.md` with a proposal on heartbeat ordering.
- Open findings for the maintainers: no route edits or deletes a user account (LGPD); the guides are in
  English while RNF-017 asks for pt-BR; the default rate limit is below one client making 200 triggers a
  minute; the step contract is `v1` while the publication criterion says 0.x.
- Local environment notes: `global.json` is set to the local SDK and marked assume-unchanged; the CA1859 errors
  of AutomatRpa.Agent.Tests appear only with the local SDK (`-p:RunAnalyzers=false` for a full local build).

## Earlier state (29/11/2026): M8 in progress

- M8 is GitHub milestone 6, issues #147 to #154. The maintainer answered Q-E6.7 on 29/11/2026: the disk quotas
  of RF-010 and the rate limit of RF-017 enter the v1 besides RF-029 (DEC-146; issue #153).
- First M8 PR (branch restarted from `211d5f7`): #147 backup and restore (CA-018.4, provisional DEC-145):
  `automatrpa backup create --out` and `backup restore --from --recovery-key [--replace]` over the admin
  channel (`CreateBackup`, `RestoreBackup`), the sealed manifest, the restore staged in maintenance mode and
  applied at the next start, `docs/operations/backup-restore.md` with RPO and RTO; tests
  `BackupRestoreTests` (Linux) and the vault's recovered-key and seal tests. Not yet: a restore between two
  Windows Servers. Merged as PR #155 (`7c80fd1`), CI green on Linux and Windows Server 2022 and 2025.
- Second M8 PR: #153 (provisional DEC-147). Rate limit of the public API (`ApiRateLimits.cs`: five logins a
  minute per address before any password check, 120 requests a minute per identity across its credentials,
  429 `rate.limited` with `Retry-After`, one `rate.denied` per key and window) and the disk quotas: per
  attempt on the agent (4 GiB, permanent failure), per agent (50 GiB of work folders and 2 GiB free, dispatch
  refused with `REFUSAL_REASON_DISK_QUOTA`, the core pauses that agent 30 s) and per run on the core (10 GiB,
  the file refused as too large). Tests in `PublicApiTests.RateLimits.cs`, `AttemptRunnerTests`,
  `StepProcessTests`, `AgentSessionTests` and `AttemptFileOutputTests`. Not run on Windows locally.
- Third M8 PR: #149 deprecated routes (CA-017.5, provisional DEC-148): `ApiDeprecation` endpoint metadata adds
  `Deprecation`, `Sunset` and `Link`, and answers 410 `route.retired` after the sunset date; tested with two
  test-only routes in `PublicApiTests.Deprecation.cs`.
- #153 merged as PR #156 (`5a5ef7b`), CI green. #149 open as PR #157.
- Fourth M8 PR: #148 update with drain (provisional DEC-149): `automatrpa update core --binary --backup-out`
  (backup first, swap the service binary and the inbound rule, migrate on start) and `update agent --binary
  [--drain-wait-min]` (local drain through the agent channel's new `SetDraining`, `REFUSAL_REASON_DRAINING`,
  the core pauses that agent 30 s); test `CoreRestartTests.RNF_010_an_update_with_runs_in_progress_ends_without_loss_or_duplication`.
  The Windows service swap (`ServiceInstaller.ReplaceBinary`) runs only on the Windows CI, not tested there yet.
- Next: #151, #152; #150 needs the reference server.

## Previous state (29/11/2026): M7 delivered, next M8

- M7 closed by the close PR with `docs/plan/m7-report.md` and M7 in `eng/milestones.json` (milestone CI on the
  close PR's head, base `95c6793`). Code of the milestone: PRs #139 to #145. Next: M8, operation and the v1
  candidate (installer with update and drain, backup and restore, load in CI, the P1 candidates of Q-E6.7).
- Human actions pending: confirm DEC-120 to DEC-142 and DEC-144 and the license reviews of pg8000 and scramp;
  push the tags `v0.2.0` (`5f1b285`), `v0.3.0` (`d9b5b9f`), `v0.4.0` (`95c6793`) and `v0.5.0` (the close
  merge); AD and SQL Server against real servers; the promotion key in a TPM; the Windows checks of the M6
  report.

## M7 record (28/11/2026 to 29/11/2026)

- M6 closed (PR #132, `95c6793`). M7 is GitHub milestone 5, issues #133 to #138.
- Done on `claude/project-thread-ncum3g` (first M7 PR):
  - #133 RF-026 (DEC-134): `automatrpa mode set mixed --admin <user>` over the admin channel; writes to
    `/installation` answer 405 `mode.local_only`; tests CA-026.1 to 4;
  - #136 RF-020 (DEC-135): `GET /audit/events` and `/audit/events/export` (NDJSON with the hashes, the
    export audited), origin and client address in each record and its hash, retention by the local CLI
    (`audit retention`), purge with anchor; tests CA-020.2, CA-020.4;
  - #134 RF-019, part (DEC-136, DEC-137): service accounts and scoped tokens (CA-017.4, CA-019.4, CA-019.5),
    Active Directory over LDAPS with roles per group and the CLI `directory set|show|clear` (CA-019.8,
    CA-019.9, fake directory in tests; the LDAPS adapter is not validated against a real AD), new dependency
    `System.DirectoryServices.Protocols` 10.0.15 (MIT).
  - PR #139 with the three items above and CA-019.1 below, merged (`a50ce05`) after build run 136 and docs
    run 117 went green on Linux, Windows Server 2022 and 2025.
  - #134, CA-019.1 (DEC-138): every operation of the OpenAPI document, with each role in both environments
    of mixed mode, is allowed or refused as the matrix says, and the test fails when an operation has no
    route; writes without an id are refused before the body for a caller without the permission anywhere;
    the routes that were missing are served: `GET`/`POST /secrets`, `PUT /secrets/{id}/value`,
    `POST /session/password`, `PUT /flows/{id}/active-version`. Not yet in the API: the free list and the
    authorized flows of a secret (`PATCH /secrets/{id}`, `PUT /secrets/{id}/flows`), connections.
- Second M7 PR (branch restarted from `a50ce05`):
  - CA-019.6: the first administrator only through the local setup (test);
  - #135 RF-027, internal promotion of mixed mode (DEC-139): `GET`/`POST /promotions`, `GET /promotions/{id}`,
    `approve`, `reject`, `withdraw`, `POST /flows/{id}/revert`; validation of libraries, credentials,
    subflows and step types at the request and at the approval; the copy keeps content, hash and number;
    self-approval recorded and turned off by `automatrpa promotion self-approval --refuse`; tests CA-027.1,
    CA-027.3, CA-027.4, CA-027.5;
  - #135 signed packages between installations (DEC-140, ADR-010): the key by the local CLI (`promotion key
    create|export`, CNG machine key created by the elevated CLI on Windows, `dev-file` key on Linux), origins
    pinned with fingerprint confirmation (`promotion origin add|list|remove-key`), `POST
    /flow-versions/{id}/package`, `POST /promotion-packages` (verification in the ADR order, RF-027 checks in
    production, refusal with a stable code, a pending request, idempotent), `GET /promotion/key|origins`;
    tests CA-027.2 (tamper suite and the round trip inside one mixed installation). Not yet: the CNG key run on
    Windows, an import screen, the self-approval alert in the interface, the authorized-flow list of a
    credential checked at promotion.
  - PR #140 with the second-PR items above, merged (`7444ce0`) after build run 137 and docs run 118.
- Third M7 PR (branch restarted from `7444ce0`): #137 RF-029 (DEC-141): the allowed network destinations of
  each environment (`GET`/`PUT /network-allowlist`, `network.manage`, the digest as ETag, every change audited
  with what was added and removed, CA-029.3); the list and its digest in the `Welcome` and each `Dispatch`;
  the agent keeps the latest one and refuses an attempt unless the slot rule names the dispatch's digest (fail
  closed, DEC-96); `automatrpa slot firewall show|apply` on the agent's server (names resolved at apply
  time; per allowed address, TCP blocked outside its ports and all UDP blocked); tests CA-029.3 and, on
  Windows only, CA-029.2 and the blocking part of CA-029.1. Not yet: the record of each blocked connection
  (CA-029.1, the audit part), planned from the Windows Filtering Platform events.
  - PR #141 merged (`49b65cf`) after build run 46186722463 (Linux, Windows Server 2022 and 2025) and docs run
    46184463052.
- Fourth M7 PR (branch restarted from `49b65cf`): RF-020 (DEC-142): the catalog of the audit trail
  (`AuditEvents`), every action by its RF-020 event type; the trail refuses a record outside it or without one
  of its fields (CA-020.1); a request's records take its correlation id; a permission refusal of the API that
  no route recorded is recorded once by the API (CA-020.4, the run and metrics routes answered 403 without a
  record); the tests of every installation scan its audit trail for secrets and credential shapes before
  deleting it (CA-020.3). The audit part of CA-029.1 waits for the maintainer's decision (a new right of the
  agent account: Event Log Readers, for the Windows Filtering Platform events).
- Fifth M7 PR: CA-029.1, the audit part (DEC-143, approved by the maintainer on 28/11/2026, who chose to read
  the Windows Filtering Platform audit log): the installer and `slot firewall apply` turn on the failure audit
  of "Filtering Platform Connection" (event 5157); the agent's account joins Event Log Readers (ADR-006 rule 2
  and DEC-96 amended); the agent ties each blocked connection to an attempt by the Job's process ids and the
  time, keeps the first of each destination (20 per attempt) in a durable outbox and sends it until the core
  acknowledges it (`ConnectionBlocked`, compatible fields of `automatrpa.agent.v1`); the core checks it as
  untrusted input and audits `network.connection_blocked` once per record. Windows behaviour is checked by the
  containment suite in CI only.
- Sixth M7 PR: the optional second factor of local accounts (RF-019, DEC-144 provisional): RFC 6238 codes,
  the secret in the vault (`second_factor` values, migration 5 for the state and the last step), enrollment
  and turning off on the "Minha conta" page and the API, the code at the browser and CLI logins (a wrong or
  reused code counts toward the lockout), the administrator's reset where it manages the person, all audited
  without the secret or the code.
- Seventh M7 PR: the promotion screen of the web interface (RF-027, DEC-53, DEC-139), found missing in the review
  of the M7 exit: in mixed mode a developer asks to promote a development flow's active version from the flow
  list, a failed check shows its problems (CA-027.3), an approver approves (with a confirmation that says when it
  is a self-approval) or rejects with If-Match, the requester withdraws, and while self-approval is on the
  screen warns and shows the local CLI command that turns it off (P-04). No API change.
- Next: #138 close (M7 report, version 0.5, milestone CI).
- Human actions pending: confirm DEC-120 to DEC-144 and the license reviews of pg8000 and scramp; push the
  tags `v0.2.0` (`5f1b285`), `v0.3.0` (`d9b5b9f`), `v0.4.0` (`95c6793`); the Windows checks of the M6 report;
  SQL Server and Active Directory against real servers; the CNG promotion key and the slot firewall commands
  on a real Windows Server.

## Earlier state (28/11/2026): M6 delivered

- PR #131 merged (`d30cb22`) after CI run 133 of `build` and run 114 of `docs` went green on Linux, Windows
  Server 2022 and 2025 (changed lines 92.4%). The first run (131) failed in `python-sdk`: mypy before
  Playwright was installed, and the browser fixture without `.exe` on Windows; fixed in `9878942`, `2217100`.
- Closing PR: `docs/plan/m6-report.md`, M6 in `eng/milestones.json`; then close #125 to #130 and the M6
  milestone. Tags cannot be pushed from this environment (HTTP 403): `v0.2.0` (`5f1b285`), `v0.3.0`
  (`d9b5b9f`) and `v0.4.0` (the close merge) are a maintainer action.
- Next: M7 (environments, promotion and complete security).
- Human actions pending: confirm DEC-120 to DEC-133 and the test-only license reviews of pg8000 and scramp;
  push the tags; the Windows checks of `m6-report.md`, section 3; SQL Server against a real server.

## Earlier state (28/11/2026, later): M6 in progress

- Branch `claude/project-thread-ncum3g`, restarted from `main` after the M5 close. Done for M6:
  - CA-004.2: a minimal Node.js step without SDK passes the conformance suite unchanged;
  - #125 homologated catalog (DEC-128, DEC-129, provisional): PEP 440/508 parsing and Windows markers,
    wheel METADATA, closure check (CA-024.7), hash checks (CA-024.4), OSV import, admin channel RPCs and
    the `catalog` CLI commands; read-only catalog and step type routes in the public API with 405
    `catalog.local_only` (CA-024.1) and ZIP publication with the missing dependencies (CA-024.2);
    distribution to the agent over `GetStepTypeLibraries` and `GetCatalogFile`, a read-only environment
    per set of wheels, Python run with `-I -S` and the bootstrap (CA-024.3); P-12 ends when the catalog
    holds an interpreter;
  - #126 local SDK (CA-005.1 to 4): `python -m automatrpa new|run|check|validate|publish`, the example
    `examples/hello`, and the CLI commands `step-type publish|list` and `catalog export`;
  - #127 standard library and encodings (DEC-130, provisional; CA-014.1 to 5, RNF-008): `std.http.request`,
    `std.files.operation`, `std.table.read`, `std.table.write`, `std.sql.local` and `std.mail.send`, the SDK
    modules `files` and `tabular`, the environment's `files_allowed_paths` carried in `Dispatch.allowed_paths`;
    pytest tests with doubles (HTTP, HTTPS and SMTP servers) are now read by the traceability check
    (`test_ca_ttt_n_...`). Pending in RF-014: SQL on external databases (drivers in the catalog), XLSX with a
    password and persistent flow tables in the local SQL.
  - #128 browser and evidence (DEC-131, provisional; CA-013.2 to 5): kept files of a failed attempt as its
    evidence, `artifact_locations` (migration 3), the artifact routes and the run screen's files section,
    browsers of the catalog expanded by the agent and named in `context.browsers`, the SDK module
    `automatrpa.browser` (fresh context per attempt, failure screenshot, trace stopped before a secret, session
    from a vault `generic` secret); CA-013.2 runs real Chromium in the python-sdk job on Linux
    (`requirements-browser.txt`). CA-013.1 stays with the M3 demonstration on Windows.
  - #129 web IDE (DEC-132, provisional; CA-025.1 to 6): `POST /step-executions` runs one step of a version
    alone in development (`runs.isolated_node_id`, migration 4; inputs given or captured from an earlier step
    run), versions created by a cookie session have origin `ide`, the IDE screens (`/ide/flows/new`,
    `/ide/flows/{id}`, `/ide/step-types/new`) with the lazy CodeMirror editor, the core's diagnostics,
    completion from the flow schema, the catalog and the manifests, runs of the flow or of one step and the
    run's screenshots; a Playwright test types a flow in real Chromium under the reference CSP.
  - SQL on external databases (DEC-133, provisional; RF-014, DEC-40): `std.sql.postgresql` and
    `std.sql.sqlserver` with drivers of the catalog, bound `:name` parameters and TLS always; PostgreSQL tested
    against a real throwaway server in the python-sdk job on Linux, SQL Server through a double of its driver.
- Not verified on Windows: the slot ACL of the catalog folder (inherited from the step type cache), the
  embeddable interpreter and Chromium's sandbox under the slot's Low integrity; to check on Windows Server 2022 and 2025 in CI or an Azure VM (student
  subscription, authorized 28/11/2026 with a spending-conscious use).
- Human actions pending: confirm DEC-120 to DEC-133 and the test-only license reviews of pg8000 and scramp; push the tags `v0.2.0` and `v0.3.0`.

## Current state (28/11/2026): M5 delivered

- PR #123 merged (`447c96c`) after CI run 129 of `build` went green on Linux, Windows Server 2022 and 2025
  (changed lines 93.0%). Delivered: business calendars (#118, DEC-125), schedules (#119, DEC-127),
  monitoring and mail notifications (#120, DEC-126), operation screens (#121), CA-015.1 load test (#122).
- Closing PR: `docs/plan/m5-report.md`, M5 in `eng/milestones.json`; then close #118 to #122 and the M5
  milestone. Tags cannot be pushed from this environment (HTTP 403): `v0.2.0` (`5f1b285`) and `v0.3.0`
  (the close merge) are a maintainer action.
- Next: M6 (web IDE with CodeMirror and API diagnostics, library and browser catalog through the local
  CLI with vulnerability notice, SDK and standard library).
- Human actions pending: confirm DEC-120 to DEC-127; push the tags; Azure spending limit if wanted.

## Earlier state (27/11/2026, later): M4 delivered

- PR #116 merged (`c7ba515`) after CI run 124 of `build` went green on Linux, Windows Server 2022 and
  2025; #111 to #114 closed. The first CI run found a race in an agent test on Windows (a second
  `AgentStateStore` on the same folder swept a result's files), fixed in `b27ae0c`.
- Closing PR: `docs/plan/m4-report.md`, M4 in `eng/milestones.json`; then tag `v0.2.0` and close #115.
- Next: M5 (schedules with named zones and missed triggers, business calendars, history, metrics, health,
  e-mail notifications, operation screens).

## Earlier state (27/11/2026): M4 in progress

- Mission of 27/11/2026 (maintainer brief in the project thread): M4 to M8 to a v1 candidate. Azure may be
  used for Windows Server tests, but **no billable resource before the maintainer sets a spending limit**
  (none set yet). Contact only for real blockers.
- Verified at the start: M3 delivered on main (0.1); M4 issues #111 to #115 open.
- Branch `claude/project-thread-ncum3g`, not yet pushed nor in a PR. Delivered on it (Linux only):
  - #111 block engine (choose, parallel, foreach, try, stop, subflow, finally, retry, run timeout,
    resume, cancel through the dispatcher): **DEC-120** (provisional);
  - #112 queue per flow, overlap policies, maximum wait, `/flows/{id}/settings` (subagent B):
    **DEC-122** (provisional);
  - #113 persistent state (core, agent `StepResult.state_json = 10`, SDK `ctx.set_state`, flow schema
    `state.globals`, `/state/variables` routes by a subagent): **DEC-121** (provisional);
  - #114 `config` in expressions, `/configs` and `/settings` (retention keys), the three-level retention
    purge in the core's maintenance loop: **DEC-123** (provisional). The table and artifact transfer of
    CA-010.3 is with a subagent.
- Last full Linux run (before the config and state routes): 1241 tests, 0 failed, 51 skipped.
- Next: integrate CA-010.3, full suite, coverage gate, PR with manual CI, close #111 to #114; then #115
  (acceptance tests, named time zones, M4 report, tag 0.2) and M5.
- Human actions pending: confirm DEC-120 to DEC-123; set an Azure spending limit if Azure is wanted.

## Current state (19/11/2026)

- **The M3 demonstration passes on Windows Server 2022 and 2025** (run 121 of `build`, `9e64117`): core and
  agent installed as services, setup and enrollment over the local channels, a developer created through the
  API, three flows (API, data, headless Chromium under a slot account) published, triggered and followed.
- What the demonstration found on Windows and how it was fixed (each in its own commit):
  - a virtual service account cannot create a CNG machine key: the installer creates the vault's protector
    key for the core's account (**DEC-118**, key named per data folder) and the agent keeps its credential key
    in its own account's key store (**DEC-119**); both provisional;
  - the admin channels of the core and the agent now log unexpected failures (never the request);
  - no route created users or granted roles: `/users` and `/role-grants` (M3 part) added by a subagent,
    reviewed independently (no blockers; four should-fix items fixed in `0e02bf8`);
  - the Python SDK writes UTF-8 whatever the console code page; the web step uses the Chromium inside the
    playwright package; test isolation fixes (vault pools, pipe names, CRLF, same-millisecond ordering).
- Next: the closing CI on the M3 head, the measurements of `docs/plan/m3-report.md`, the PR to main, closing
  #100 to #105 and the milestone, the 0.1 pre-release tag; then M4.

## Current state (18/11/2026)

- **The Actions budget is released** (run 111 of `build`, 18/11 00:16 UTC, ran every job). Its three
  failures were all in the new installer tests and are fixed in `651e235`; run 112 checks them.
  On Windows Server 2022 and 2025 the core and the agent **ran as services** under their virtual accounts.
- Delivered on the branch since 17/11 (each with Linux build, format and tests; Windows only where CI ran):
  - `affded6`, `8499761`, `651e235`: `run --service` (Win32 service API in the platform module), the
    minimal installer `automatrpa install|uninstall core|agent` (#102) and the agent's self-enrollment
    over its local channel (`AgentAdmin.EnrollAgent`, **DEC-115**, provisional, needs maintainer
    confirmation because it changes how DEC-94 enrollment is carried out).
  - `907029b`: the core serves `web/dist` with a per-response CSP nonce (ADR-008, CA-016.4).
  - `f94d3c9`: CLI `flow publish|list`, `run trigger|show|list` (#104).
  - `8b71491`: run, step-run, attempt, log and event routes with SSE (#103, ADR-009).
- Multi-agent work (directive 10.4), all in `.claude/worktrees/agent-*`, uncommitted until integrated:
  - backend A (flow and version routes): resumed 18/11 to rebase on `8b71491` and unify idempotency;
  - backend B (run, log and event routes): delivered and integrated as `8b71491`;
  - frontend (`web/`): delivered 18/11; an independent review found 2 blockers (B1 the live view never
    recovers after a core outage; B2 web checks not in CI nor in the traceability check) and should-fix
    items; fixes in progress by the same agent; the traceability test already scans `web/` tests;
  - independent reviewers: the installer (2 blockers, 11 should-fix: fixed in `651e235` except below)
    and the web UI.
- **Open, not fixed (recorded, not hidden):**
  - ADR-006 rule 3 (F-10): no window station/desktop access is granted to the slot logon session.
    Under the virtual-account service, processes that load user32 (Chromium for certain) are expected
    to fail with 0xC0000142. No attempt has been run under the installed service yet. Must be solved
    and tested on Windows before web automation (M5) and before the M3 demo uses a browser step.
  - No Windows test enrolls the agent service through the pipe against a real core (CNG key by a
    virtual account, its DPAPI profile); planned as part of the M3 demonstration test.
  - Proposals from backend B that no document fixes: event hub poll 100 ms; session revalidation on
    streams every 2 s (contract: at most 5 s); `Retry-After: 5` on `stream.limit`; queue reason always
    `waiting_global_limit`; parameter error codes; log `level` filter is an exact match. Not done in
    #103 and planned: cancel of a running run (409 until the engine can stop one), resume (M4), refusal
    audit aggregation and the 120/min rate limit (common middleware), token scope (CA-017.4).
  - Web UI gaps in `openapi.yaml` for the maintainer: `X-Arp-Background` not declared on `/flows` and
    the log routes; `Run` and `FlowPage` have no `position`; folders have no route; the hand-rolled
    router and `openapi-fetch` are outside the ADR-008 stack table; 22 dev-only npm license reviews.
- Next: integrate the flow routes and the web UI, add the `web` CI job, the three-scenario demonstration
  on Windows (installed services, setup, enrollment, publish, trigger, live view), the N5 tests on the
  product host, the M3 report and the PRs.

## Current state (17/11/2026)

- Goal set by the maintainer on 17/11/2026: deliver M3 to M8 autonomously; conservative choices are
  recorded as DECs; no merge without green CI; human-dependent items go to "Ações humanas pendentes".
- The two parallel lines of M3 converge on branch `claude/automatrpa-v1-delivery-e59o5g` (DEC-114):
  main (#99, #106), #108 (TLS abstraction) and #109 (identity, containing #107's contract) are merged
  into it; the branch adds the API host, the permission matrix, `DELETE /tokens/{tokenId}` and the CLI
  domain commands `login`, `whoami`, `logout`. Local Linux: 942 tests, 0 failed; changed lines 94.7%
  (minimum 88.2%).
- **Blocker: the GitHub Actions budget of the account.** Jobs are refused before their first step,
  including the scheduled artifact-cleanup of 17/11 at 12:00 UTC. Every merge waits for it.
- Interrupted subagent worktrees (rate limit, 13/11): `web/` (frontend), flow routes and run routes,
  uncommitted in `.claude/worktrees/agent-*`; resumed on the converged branch.
- Next: the flow and version routes, run, log and event routes (SSE, ADR-009), the web interface, the
  CLI publish/trigger/query commands, the minimal Windows service installer, the N5 tests on the product
  host and the three-scenario demonstration, then the M3 report.

## Continuation and blocker (16/11/2026)

PRs #99 and #106 merged, in that order, after explicit user authorization. Current main is `aa25ae1`.
PRs #107 (API contract), #108 (TLS abstraction/conformance check) and #109 (local authentication) are open.
Required GitHub Actions jobs now fail before starting with the annotation "The job was not started because
an Actions budget is preventing further use." This is a confirmed account-budget blocker, not a passing CI
or an unresolved request for merge permission. No further dispatch or merge should bypass it.
The [consolidated report](delivery-status-2026-11-16.md) records exact runs, tests, branch-only decisions,
remaining scope and human actions. Next: release the Actions budget and finish the required CI before
merging these PRs or closing M3. M4–M8 are not started and no version was tagged.

## Starting baseline (16/11/2026)

- The default branch `main` was at `ba9eebe7a71f864201ab9b3ee155ded7ddf9b0d2`, the merge of PR #98.
  GitHub reported zero open issues and zero open PRs before the continuity update.
- M0, M1 and M2 are closed in `eng/milestones.json`. The [M2 report](m2-report.md) records green
  milestone CI on Linux and Windows Server 2022 and 2025, with 890 .NET tests and 88.2% coverage
  of changed lines (2,683 of 3,042). The M2 tables below describe the earlier working state.
- M3 is next. Begin with the Stage 5 prerequisites and the API contract audit in section 4.1.
  Track maintenance-mode HTTP 503 and migration of the N5 restart tests to the product core host in M3.
- The 16/11/2026 maintainer directive selects P-1 through P-12 as provisional defaults. Record them
  in the decision register before relying on them as contract. Keep the TLS key under user-scope
  DPAPI on Windows behind an abstraction for the future machine CNG key (P-4). Document the P-10
  content hash in both the agent protocol and data model. Keep `--python` until the M6 catalog
  (P-12).
- Resolve the delivery plan's nightly CI and DEC-90's manual milestone CI in a new decision before
  declaring the M3 CI policy settled. Use 88.2% as the minimum changed-line coverage for delivery.

## M3 preparation and continuation (16/11/2026)

- Milestone M3 is GitHub milestone 1, with deliveries tracked in issues #100 through #105.
- PR #99 already existed when this session audited GitHub; it updates this record and the document index.
  Its documentation CI passed: run 43947165865 on `30a1e07`.
- The user explicitly authorized #99 and #106. Both merged after their green docs CI, as
  `a98e8ff` and `aa25ae1`. The earlier automatic approval blocker is resolved.
- DEC-99 through DEC-110 adopt P-1 through P-12 as provisional defaults. The content-hash byte format
  is now specified in the agent protocol and referenced by the data model. The compatibility policy and
  installation-security preparation are in `docs/operations/`; the service installer is still pending.
- M3 is not delivered, no new product version has been tagged, and M4 through M8 have not started.
  Next: complete #101 through #105, including the
  TLS-storage abstraction, implementation and actual Windows acceptance. The API-contract branch records
  DEC-111 (manual CI on each PR and milestone closure) and DEC-112 (provisional security defaults).

## Local identity implementation in progress

The local-authentication branch adds the identity component for #103, not the HTTP host. It preserves
migration 1 and adds migration 2 for rolling login failure windows, with a backup-preservation test.
Local verification: 905 tests, 857 passed, 48 skipped, zero failed; the focused host suite was rerun after
credential-result redaction (187 tests, 174 passed, 13 skipped). Windows Server 2022/2025 jobs subsequently passed in run 43959722820. Required Linux/supply-chain
checks were refused by the Actions budget and combined-platform coverage remains unverified, so there
is no merge authorization through CI. DEC-113 records exact foreground activity renewal; SSE/background never renew.
The TLS abstraction is PR #108, whose first Windows Server 2022 CI found an existing brittle cancellation
timing check. The follow-up checks natural zero exit/no Kill and forced Kill directly, using the DEC-92
default ten-second grace. The initial failure remains in CI history. Follow-up Linux and Windows 2022/2025 jobs passed, but the
combined coverage job could not start because of the Actions budget.
PR #107 specifies the API contract; its docs CI passed, while the build could not complete under the budget.

## Historical M2 working record

Sections 1 and 2 and the account of work in section 5 describe the state before PR #98 merged.

## 1. Audit of the real state (12/11/2026)

Checked against the code, the tests and GitHub, not against the status document.

| Item | Real state | Evidence |
| --- | --- | --- |
| M0, M1 | Delivered | `eng/milestones.json`; reports in `docs/plan/` |
| PR #95 (coverage through job outputs), PR #96 (DEC-98) | Merged on 12/11/2026 after reading the diffs; both had the 7 checks green (Linux, Windows Server 2022 and 2025) | merge commits `3f54365`, `30c1c33` |
| PR #97 (status document) | Open; not in the mission's merge list, left to the maintainers | GitHub |
| Baseline on Linux at `30c1c33` | 833 tests: 790 passed, 0 failed, 43 skipped (Windows only) | local run, .NET SDK 10.0.402 |
| M2 exit criteria (13 acceptance criteria) | Every one has a test named after it | script over the Delivery plan and `tests/` |
| `automatrpa-core` host | **Was an M0 skeleton** (`--version` only): the core was composed only inside tests | `src/AutomatRpa.Core.Host/Program.cs` at `30c1c33` |
| Vault protector on Windows (ADR-012, decision 2) | **Was missing in the product**: `IProtectorKeys` had only test implementations | search in `src/` |
| Identity, Configuration, Promotion modules | Empty or near empty (8 to 29 lines) | `src/` |
| `automatrpa-agent run` | Refuses every dispatch (`RefusingWork`): no step-type catalog on the agent | `src/AutomatRpa.Agent/Program.cs` |
| Public API, web UI, domain CLI, installer | Do not exist yet (M3) | `src/` |
| Acceptance criteria with a test, per milestone exit | M1 18/18, M2 13/13, M3 1/10, M4 9/38, M5 0/22, M6 0/28 (28/28 at the M6 close), M7 1/27, M8 1/2 | same script |

## 2. Traceability matrix of the mission

State: done, partial, pending. Updated at each delivery.

| Id | Delivery | State | Evidence | Next action |
| --- | --- | --- | --- | --- |
| M2-1 | Merge #95 and #96 | Done | section 1 | — |
| M2-2 | Initial setup by the local CLI: mode, first administrator, TLS certificate (RF-018, RF-026, RF-019) | Done; Linux and Windows Server 2022 and 2025 green (CI run 43272267574 on `d5929ea`) | `CoreSetupTests` (27 cases), smoke run of the binaries | Windows CI run (DEC-93) |
| M2-2b | Vault created at setup with a CNG protector and the recovery key (ADR-012) | Done: `WindowsVaultProtectorTests` ran in the Windows jobs of run 43272267574 (green) | `CoreSetupTests.ADR_012_*`, `WindowsVaultProtectorTests` | — |
| M2-3 | Maintenance mode of the core (ADR-013, rule 7) | Partial: `run --maintenance` serves only the local channel and dispatches nothing. The API answering 503 comes with the API (M3); restore and migrations use it in M8 | `CoreSetupTests.ADR_013_rule_7_*` | M3: 503 on the API |
| M2-4 | Attempts under slot accounts in `automatrpa-agent run`, with the DEC-98 check | Done on Linux (composition, step type files over the agent channel with the content hash, logs to the core); the slot host and the firewall check are Windows only | `ProductEndToEndTests` (5 cases); commit `df4a98a` | Windows CI of `df4a98a` |
| M2-5 | End-to-end test of the agent channel's audit with a real core and agent | Done on Linux | `AgentAuditEndToEndTests` (2 cases); Windows CI run 43272267574 green on `d5929ea` | — |
| M2-6 | PoC-08 vault tests as permanent tests | Done | `m2-report.md`, section 4; `3922461` | — |
| M2-7 | Closing CI on Linux, Windows Server 2022 and 2025; `m2-report.md`; `eng/milestones.json` | Done: build run 105 and docs run 99 green; #98 merged (`ba9eebe`) | `m2-report.md` | — |
| M3 to M8 | See the Delivery plan | Pending | — | After M2 |

## 3. Decisions taken inside the approved architecture (to confirm by the maintainers)

None of these changes a requirement or an ADR; each fills a value no document fixes. They are proposals until
the maintainers confirm them, and each is isolated so that changing it is local.

| # | Choice | Where | Why |
| --- | --- | --- | --- |
| P-1 | Password hash of local users: PBKDF2-HMAC-SHA256, 600 000 iterations, self-describing string | `PasswordHasher` | RF-019 asks for "an algorithm made for passwords" and names none; same primitive and work factor as ADR-012 (Q-12.5), no new dependency |
| P-2 | Password length 12 to 256 characters | `PasswordHasher` | No document fixes a policy |
| P-3 | Environment names `production` and `development` | `InstallationSetup` | The data model fixes the kinds, not the names |
| P-4 | The core keeps its TLS key under DPAPI in the scope of its service account (Windows); a 0600 file on Linux, development only | `CoreCertificateStore` | ADR-013 says the key travels to the core by the local channel; no ADR says where it rests. User-scope DPAPI is the precedent of the slot passwords (#89); the machine scope stays excluded (ADR-012). **The review flagged it**: ADR-012 rejected user-scope DPAPI for the master key (option III) and ADR-010/ADR-012 use non-exportable CNG keys. Alternative: import the key into a CNG machine key with the ADR-010 DACL. Needs a maintainer decision (CLAUDE.md, rule 2) |
| P-5 | `setup --tls-self-signed`: the core can create its own certificate (ECDSA P-256, 397 days) | `CoreCertificateStore.SelfSigned` | A clean server has no CA; agents pin the key (DEC-94). A certificate of the organization is the other option |
| P-6 | Default port of the agent channel: 7443 | `CoreOptions` | No document fixes a port |
| P-7 | Linux development protector of the vault (`dev-file`), refused on Windows | `HostProtectorKeys` | Keeps the CI and development flows whole on a platform that is not supported (DEC-45) |
| P-8 | `AutomatRpa.Core.Host` may reference `AutomatRpa.Flow` | `eng/modules.json` | The host composes the expression evaluator the run engine needs (ADR-005) |
| P-9 | Before the setup the Windows pipe is `automatrpa-admin-setup` (no installation id exists yet) | `CoreRuntime` | ADR-013 rule 1 names the pipe after the installation id |
| P-10 | Definition of the step type content hash (`step_type_versions.content_hash`): SHA-256 over a versioned text of the manifest's hash and the sorted `path, sha256, size` lines | `StepTypeContent.Hash` | The data model says "over the file list, as in the promotion manifest" without a byte format; both core and agent need the same one (CA-024.4) |
| P-11 | Step type file paths: relative, forward slashes, no `.`/`..`, no Windows device names or reserved characters, 240 characters at most, unique ignoring case | `StepTypeContent.PathProblem` | The protocol says "validated by the core at publication" without the rule |
| P-13 | Browser sessions: 30 min idle, 12 h absolute; lockout after 5 failed logins in a row, for 15 min; a CSRF token derived by HMAC from the cookie | `SessionOptions`, `Sessions.Csrf` | RF-019 and the API specification name the mechanisms without values; the CSRF format is pending in the specification, section 8 |
| P-14 | Default port of the public API and the interface: 8443 | `CoreOptions.ApiEndpoint` | No document fixes a port |
| P-12 | Until the library catalog reaches the agent (RF-024, M6), `automatrpa-agent run --python <interpreter>` names the interpreter of python step types, run with `-I` | `StepTypeCache` | M2 needs attempts to run before the catalog distribution exists |

## 4. Subagents (orchestration directive of 12/11/2026)

| Agent | Responsibility | Task | Result | Integration |
| --- | --- | --- | --- | --- |
| Reviewer (general-purpose, read-only) | Independent security, correctness and architecture review | Diff `30c1c33..df4a98a` (setup, host, maintenance, step type files, logs) | 2 blockers (recovery key lost when the core could not start right after setup; a new setup deleting a vault with secrets), 5 should-fix (log shipper ordering, release and bound; partial start; TLS key protection without a decision), 4 nits | Fixed in `6816a93` with tests, except the TLS key protection (P-4, to the maintainers) and one TLS channel per step type file (kept, M6) |
| Explorer (read-only) | Verification | PoC-08 suite cases against the permanent vault tests (M2 exit criterion) | No case missing; V3c, V4b, V5d, V6 and V9 partial; V5a and V10 are N6 measurements | Mapping in `m2-report.md`, section 4 |
| Explorer (read-only) | API audit | M3 routes in `api-specification.md` and `openapi.yaml` | See section 4.1 | Input of the M3 plan |
| Technical writer (general-purpose, own worktree) | Documentation | Compatibility policy (RNF-011) and minimal install procedure (ADR-012, T-14), as proposals | Two documents, proposals P-C1 to P-C11 and P-I1 to P-I4, lint clean | Cherry-picked on the M3 branch |
| Frontend engineer (general-purpose, own worktree) | Web interface of M3 (ADR-008) | `web/`: login, flows, runs, live state, logs, against `openapi.yaml` | Pending | — |
| Test engineer (general-purpose, own worktree) | Tests | Close V3c, V4b, V5d and V9 in `VaultStoreTests.cs` | 61 of 61 vault tests pass; no product defect | Cherry-picked as `3922461` |

### 4.1 OpenAPI audit for M3 (12/11/2026)

- Present with complete schemas: `POST/GET/DELETE /session`, `GET /installation`, `GET/POST /flows`,
  `POST /flows/validate`, `GET /flows/{id}`, `GET/POST /flows/{id}/versions`, `GET/POST /runs`,
  `GET /runs/{id}`, `POST /runs/{id}/cancel` and `/resume`, `GET /runs/{id}/step-runs`,
  `GET /attempts/{id}/logs` and `/logs/stream` (SSE), `GET /events` (SSE), `GET /health/live`.
- In the API specification but not in `openapi.yaml`: `POST /tokens` (CLI login, needed by the domain CLI),
  `POST /session/password`, `GET /flow-versions/{id}` and `/content`, `PUT /flows/{id}/active-version`,
  `GET /step-runs/{id}`, `GET /attempts/{id}`, `GET /health`, `/step-types`, `/catalog/entries`,
  `/users`, `/role-grants`, `/folders`, `GET /audit/events`.
- Not fixed anywhere (to propose, never to invent): session inactivity timeout, failed-login lockout
  threshold, rate limits and the open-stream limit, the `X-CSRF-Token` format (spec section 8), audit action
  codes for refusals, failed logins and lockouts, `csrf.invalid` on the operations.
- Scope note: "navegador do catálogo inicial (RF-013, parte)" is the Playwright browser of the initial
  library catalog (RF-013 is web automation), an agent-side delivery, not a catalog UI.

## 5. Work in progress and next task

- **M2 delivered** on 12/11/2026: #98 merged (`ba9eebe`), milestone CI build run 105 and docs run 99.
- M3 in progress on the same branch, restarted from `main`:
  - prerequisites: `docs/architecture/compatibility-policy.md` and `docs/operations/install-minimal.md`
    (proposals); the OpenAPI audit in section 4.1;
  - public API foundation (`src/AutomatRpa.Core.Host/Api/PublicApi.cs`, `Core.Identity/Sessions.cs`):
    session login, logout and CSRF, lockout (CA-019.3), 401 on every route but the liveness, RFC 9457
    problems, correlation ids, 503 in maintenance (ADR-013, rule 7). Proposals P-13 (session 30 min idle,
    12 h absolute; lockout after 5 failures for 15 min) and P-14 (API port 8443);
  - web interface: frontend engineer agent, own worktree.
- **Next task, exactly:** commit the API foundation; then the M3 routes of flows, versions, runs, logs and
  events with the permission matrix (CA-019.1, part), audit of the routes, CSRF on every unsafe method,
  `POST /tokens` for the CLI (to add to `openapi.yaml`), the domain CLI, serving `web/` with the CSP nonce,
  the minimal installer and the nightly demo scenario.

## 6. Environment notes

- .NET SDK 10.0.402 installed with `dotnet-install.sh` in `/root/.dotnet` (set `DOTNET_ROOT` and `PATH`).
- The sandbox is Linux: nothing Windows-only was executed here (CLAUDE.md, section 9).
