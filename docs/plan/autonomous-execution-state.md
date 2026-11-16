# Autonomous execution state

Continuity document of the autonomous delivery mission (maintainer directive of 12/11/2026): what was verified,
what was done, what is in progress and the exact next task. A new session reads this file first, then checks it
against Git and GitHub; the repository wins when they differ. It is a working record, not a source of truth:
requirements, decisions and criteria stay where `docs/README.md` says.

Last update: 16/11/2026.

## Current baseline (16/11/2026)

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

## M3 preparation and merge blocker (16/11/2026)

- Milestone M3 is GitHub milestone 1, with deliveries tracked in issues #100 through #105.
- PR #99 already existed when this session audited GitHub; it updates this record and the document index.
  Its documentation CI passed: run 43947165865 on `30a1e07`.
- Automatic approval review rejected the attempted merge of #99, stating that the trusted transcript
  did not explicitly authorize that exact merge. No alternative merge path was used. The PR remains open.
  Human authorization for this merge is required by the review system before continuing the sequence.
- DEC-99 through DEC-110 adopt P-1 through P-12 as provisional defaults. The content-hash byte format
  is now specified in the agent protocol and referenced by the data model. The compatibility policy and
  installation-security preparation are in `docs/operations/`; the service installer is still pending.
- M3 is not delivered, no new product version has been tagged, and M4 through M8 have not started.
  Next: unblock #99, review the M3 preparation PR, then complete #101 through #105, including the
  CI-cadence decision, TLS-storage abstraction, API contract, implementation and actual Windows acceptance.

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
| Acceptance criteria with a test, per milestone exit | M1 18/18, M2 13/13, M3 1/10, M4 9/38, M5 0/22, M6 0/28, M7 1/27, M8 1/2 | same script |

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
| M2-6 | PoC-08 vault tests as permanent tests | To verify against `FINDINGS.md` of `poc/poc-08-vault` | `tests/AutomatRpa.Core.Vault.Tests` exists (3 files) | Compare the PoC-08 cases with the permanent tests |
| M2-7 | Closing CI on Linux, Windows Server 2022 and 2025; `m2-report.md`; `eng/milestones.json` | Pending | — | After M2-4 to M2-6 |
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
| P-12 | Until the library catalog reaches the agent (RF-024, M6), `automatrpa-agent run --python <interpreter>` names the interpreter of python step types, run with `-I` | `StepTypeCache` | M2 needs attempts to run before the catalog distribution exists |

## 4. Subagents (orchestration directive of 12/11/2026)

| Agent | Responsibility | Task | Result | Integration |
| --- | --- | --- | --- | --- |
| Reviewer (general-purpose, read-only) | Independent security, correctness and architecture review | Diff `30c1c33..df4a98a` (setup, host, maintenance, step type files, logs) | 2 blockers (recovery key lost when the core could not start right after setup; a new setup deleting a vault with secrets), 5 should-fix (log shipper ordering, release and bound; partial start; TLS key protection without a decision), 4 nits | Fixed in `6816a93` with tests, except the TLS key protection (P-4, to the maintainers) and one TLS channel per step type file (kept, M6) |
| Explorer (read-only) | Verification | PoC-08 suite cases against the permanent vault tests (M2 exit criterion) | No case missing; V3c, V4b, V5d, V6 and V9 partial; V5a and V10 are N6 measurements | Mapping in `m2-report.md`, section 4 |
| Explorer (read-only) | API audit | M3 routes in `api-specification.md` and `openapi.yaml` | See section 4.1 | Input of the M3 plan |
| Technical writer (general-purpose, own worktree) | Documentation | Compatibility policy (RNF-011) and minimal install procedure (ADR-012, T-14), as proposals | Pending | — |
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

- Branch: `claude/automatrpa-v1-delivery-e59o5g`.
- Commits on the branch since `30c1c33`: `b62b1a3` (setup, host, maintenance), `d5929ea` (audit end to end,
  Windows protector tests), `df4a98a` (agent runs attempts), `7b0246b` and `189e8c0` (Windows slot composition
  test; a worktree folder committed by mistake and removed), `3922461` (PoC-08 gaps), `6816a93` (review fixes),
  then the closing docs.
- CI on the branch: run 103 (`d5929ea`) and run 104 (`df4a98a`) green on Linux, Windows Server 2022 and 2025.
- Watched: `ProductEndToEndTests.ADR_009_the_log_lines_...` failed once in a full local run before the log
  shipper fix and passed in 31 runs after it (6 parallel rounds of the class and two full suites).
- **Next task, exactly:** milestone CI (`build` with base `91f4b0a`, and `docs`) on the branch head; on green,
  fill sections 5 and 9 of `m2-report.md`, open the PR (template in `.github/pull_request_template.md`), merge
  it, and start M3 from its prerequisites (Delivery plan, section 6: minimal install procedure, compatibility
  policy, OpenAPI of the M3 routes).

## 6. Environment notes

- .NET SDK 10.0.402 installed with `dotnet-install.sh` in `/root/.dotnet` (set `DOTNET_ROOT` and `PATH`).
- The sandbox is Linux: nothing Windows-only was executed here (CLAUDE.md, section 9).
