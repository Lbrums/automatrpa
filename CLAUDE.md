# CLAUDE.md — AutomatRPA

Guidance for Claude Code (and any AI coding agent) working in this repository. Read this file fully before making changes.

## 1. What this project is

AutomatRPA is an open-source (Apache-2.0) enterprise process automation platform, built from scratch. Developers write automations as code: a declarative **flow** made of **steps**. The platform orchestrates, schedules, queues, executes steps in isolation, and monitors them through a local web UI.

- v1 automation types: web UI automation (Playwright, headless only), API/integrations, data processing. Desktop automation is v2 (DEC-06).
- Deployment: on-premises **Windows Server 2019, 2022, 2025**, internal network, one organization per installation (DEC-09, DEC-12, DEC-45).
- Capacity target: 200 published flows and 20 concurrent runs on a single server (DEC-49, RNF-014).
- Project stage: discovery, requirements, architecture decisions (ADR-001 to ADR-013), data model, API, test strategy, the Stage 6 delivery plan and the first full Stage 7 coherence review (DEC-84) are done. Team: two people (DEC-86). Milestones M0 (code and CI foundation, `docs/plan/m0-report.md`) and M1 (durable execution core, `docs/plan/m1-report.md`) are delivered; M2 (isolation and vault on Windows, `docs/plan/m2-report.md`) is delivered through PR #98; M3 (the end-to-end prototype, version 0.1, `docs/plan/m3-report.md`) is delivered: the minimal installer runs the core and the agent as Windows services, the public API, the web UI and the CLI domain commands carry the three-scenario demonstration on Windows Server 2022 and 2025; M4 (the complete flow language and data, version 0.2, `docs/plan/m4-report.md`) is delivered through PR #116; M5 (schedules, business calendars, monitoring, mail notifications and the operation screens, version 0.3, `docs/plan/m5-report.md`) is delivered through PR #123; M6 (development: the web IDE, the library catalog, the SDK and the standard library, version 0.4, `docs/plan/m6-report.md`) is delivered through PR #131; M7 (environments, promotion and complete security, version 0.5, `docs/plan/m7-report.md`) is delivered through PRs #139 to #145. M8 (operation and the v1 candidate, `docs/plan/m8-report.md`) is delivered through PRs #155 to #166: the maintainer waived the reference-server run of RNF-014 and accepted the v1 publication criteria and R-11 (DEC-152), and the Windows checks ran on Azure VMs (DEC-154, `docs/quality/windows-validation.md`). Making the repository public and publishing a release remain the maintainer's acts. The repository is now `Lbrums/automatrpa` (DEC-84). Product code goes into this single repository (DEC-83). The disposable proofs of concept (PoC-01 to PoC-09) stay on the `poc/*` branches and are never merged (DEC-50).

## 2. Sources of truth — read before acting

| Topic | File |
| --- | --- |
| Document map and maintenance rules | `docs/README.md` |
| Requirements (RF-001…RF-029, RNF-001…RNF-020, acceptance criteria CA-xxx.n, traceability matrix) | `docs/requirements/specification.md` |
| All decisions (DEC-01…DEC-162) and ADR index | `docs/decisions.md` |
| Architecture decision records | `docs/adr/ADR-nnn-*.md` |
| Architecture v0, principles AP-01…AP-08, threat model T-01…T-15 | `docs/architecture/architecture-v0.md` |
| Problem, scope, use cases, risks | `docs/discovery-report.md` |
| PoC-01 plan (tracks A, B, C) and final report (results, sizing guide) | `docs/poc/poc-01-plan.md`, `docs/poc/poc-01-report.md` |
| PoC-02 (ADR-005 prototype) results | ADR-005, section "Resultado do protótipo"; details in `FINDINGS.md` on branch `poc/poc-02-flow-format` |
| PoC-03 (ADR-008 prototype) results | ADR-008, section "Resultado do protótipo"; details in `FINDINGS.md` on branch `poc/poc-03-web-ui` |
| PoC-04 (ADR-006 prototype) results | ADR-006, sections "Resultado do protótipo" and "Resultado da suíte de contenção"; details in `FINDINGS.md` on branch `poc/poc-04-isolation` |
| PoC-05 (ADR-009 prototype) results | ADR-009, section "Resultado do protótipo"; details in `FINDINGS.md` on branch `poc/poc-05-events` |
| PoC-06 (ADR-010 prototype) results | ADR-010, section "Resultado do protótipo"; details in `FINDINGS.md` on branch `poc/poc-06-promotion-signing` |
| PoC-07 (ADR-011 prototype) results | ADR-011, section "Resultado do protótipo"; details in `FINDINGS.md` on branch `poc/poc-07-json-schema` |
| PoC-08 (ADR-012 prototype) results | ADR-012, section "Resultado do protótipo"; details in `FINDINGS.md` on branch `poc/poc-08-vault` |
| PoC-09 (ADR-013 prototype) results | ADR-013, section "Resultado do protótipo"; details in `FINDINGS.md` on branch `poc/poc-09-admin-channel` |
| Data model (accepted, DEC-79) | `docs/architecture/data-model.md`; SQL in `docs/architecture/schema/` |
| Public API specification (accepted, DEC-80; changes RF-019 and RNF-002) | `docs/architecture/api-specification.md`; machine-readable part in `docs/api/openapi.yaml` |
| Agent-core protocol v1 (accepted, DEC-88) | `docs/architecture/agent-protocol.md`; contract in `src/AutomatRpa.Protocol/Protos/automatrpa/agent/v1/agent.proto`, released surface pinned by `tests/AutomatRpa.Protocol.Tests/agent-v1.fields.txt` |
| Local administration channel v1 (ADR-013, DEC-85) | contract in `src/AutomatRpa.Protocol/Protos/automatrpa/admin/v1/admin.proto`, released surface pinned by `tests/AutomatRpa.Protocol.Tests/admin-v1.fields.txt`; core side in `src/AutomatRpa.Core.Host/Admin`, with the initial setup (`InitialSetup`, `SetTlsCertificate`; CLI `setup` and `tls set-certificate`) in `src/AutomatRpa.Core.Host/Setup`; the agent's channel (service `AgentAdmin`, slot password rotation of DEC-97, CLI `slot status` and `slot rotate-password`) in `src/AutomatRpa.Agent/Admin` |
| Step contract v1 (accepted, DEC-89): step-type manifest, typed value encoding, agent-step messages | `docs/architecture/step-contract.md`; schemas in `schemas/` (draft 2020-12, ADR-011 vocabulary checked by `tests/AutomatRpa.Architecture.Tests/SchemaVocabularyTests.cs`), examples in `schemas/examples/` |
| Test strategy (accepted, DEC-82; the RNF-009 test plan: coverage gates, CI cadence, CA traceability check) | `docs/quality/test-strategy.md` |
| Delivery plan by milestones, Stage 6 (accepted, DEC-83; M0 to M8, prototype = M3; the Marco column of the traceability matrix) | `docs/plan/delivery-plan.md` |
| Stage 7 coherence review (findings, fixes, answers Q-R7.x in DEC-84) | `docs/plan/stage-7-coherence-review.md` |
| Milestone reports (exit criteria, deviations, measurements, short Stage 7 review) | `docs/plan/m0-report.md`, `docs/plan/m1-report.md`, `docs/plan/m2-report.md`, `docs/plan/m3-report.md`, `docs/plan/m4-report.md`, `docs/plan/m5-report.md`, `docs/plan/m6-report.md`, `docs/plan/m7-report.md`, `docs/plan/m8-report.md` |
| Continuity record of the autonomous delivery mission (audit, traceability matrix, proposals to confirm, next task) | `docs/plan/autonomous-execution-state.md` |
| Build-vs-extend evaluation | `docs/evaluations/dp-06-build-vs-extend.md` |
| Windows installers (ADR-014, proposed: DEC-163 to DEC-165): setup program, MSI packages, wizard, install tests | `installer/`, `docs/operations/installer.md`, `docs/operations/code-signing.md`; CLI side in `src/AutomatRpa.Cli/InstallerCommands.cs`; CI in `.github/workflows/installer.yml` |

Design documents are in **Brazilian Portuguese** for now (pending translation, see DEC-15). Read them as they are; do not translate them unless asked.

## 3. Hard rules

1. **Do not invent requirements, decisions or features.** If something is not in the docs, say so and propose it as a *proposal*, never as fact. Distinguish clearly: confirmed / proposed / pending / unknown.
2. **Do not decide pending ADRs silently.** Pending: ADR-014 (Windows installers, DEC-163 to DEC-165; the maintainer chose WiX Toolset 7 with its OSMF EULA). Accepted: ADR-004 (SQLite, DEC-68), ADR-005 (flow format and expressions, DEC-73), ADR-006 (Windows execution isolation, DEC-75), ADR-007 Parts 1 and 2 (DEC-56, DEC-69), ADR-008 (web UI and IDE editor, DEC-74), ADR-009 (real-time events channel, DEC-76), ADR-010 (promotion package signing, DEC-77), ADR-011 (product JSON Schema validator, DEC-78), ADR-012 (vault cipher and master key, DEC-81) and ADR-013 (local admin channel, DEC-85). If work needs a pending one or a decision no ADR covers, stop and ask, or implement behind an interface and flag it.
3. **Traceability.** Every PR, commit body and test that implements or verifies a requirement references its IDs (`RF-009`, `CA-009.4`, `RNF-005`, `ADR-007`). Tests for acceptance criteria are named after them (e.g. `CA_009_4_returning_agent_cannot_complete_reassigned_step`).
4. **Changing a requirement or decision** requires maintainer approval. When approved, update the single source of truth and the traceability matrix in the same PR. Decisions are never deleted; they are marked "Superseded by …".
5. **Never commit the reference product's requirements document** or anything derived from that product or any other proprietary product (DEC-01, DEC-16). Nothing in this repository may copy their text, code, names or structure, or name the reference product.
6. **PoC code is disposable** (DEC-50). It lives under `poc/` (or a separate repository) and is never imported by product code. Reuse design via ADRs, not code (R-19).

## 4. Architecture principles (from `docs/architecture/architecture-v0.md`)

| ID | Principle | Status |
| --- | --- | --- |
| AP-01 | The core never executes step code; only the agent does, in isolated processes | Approved |
| AP-02 | Core is a modular monolith: one service, explicit module boundaries, no microservices | Approved (DEC-71) |
| AP-03 | The agent always initiates the connection to the core, over mutually authenticated TLS | Approved (DEC-71; ADR-007) |
| AP-04 | The core is the single writer to the database and file storage; agents have no DB credentials | Approved (DEC-71) |
| AP-05 | Every state change is persisted before it is acknowledged; results require the current ownership token (attempt number) | Approved (DEC-71); validated by Tracks B and C |
| AP-06 | The web UI is static and talks only to the public API | Approved |
| AP-07 | Run tabular data and persistent flow state live in SQLite files, not in the platform DB | Approved |
| AP-08 | Windows-specific code is isolated in platform modules | Approved |

Do not add microservices, message brokers, caches, containers or new infrastructure without a documented, measured reason and an ADR.

## 5. Technology baseline

Confirmed:

- Core, agent and CLI: **C# on .NET 10 LTS** (ADR-003). Support ends Nov 2028; migration to the next LTS is on the v1 roadmap.
- Durable execution core: **in-house** (ADR-002). No Temporal, no DBOS.
- Step SDK and steps in v1: **Python** (DEC-13). C# SDK later. The step contract is language-neutral (DEC-05).
- Python libraries only from the homologated catalog, managed exclusively through the core CLI (DEC-23). Steps must never `pip install` at run time (CA-024.3).

Accepted (ADR-007 Part 1, DEC-56, validated by PoC-01 Track B on Windows Server 2019/2022/2025):

- Agent ↔ core: gRPC bidirectional streaming over HTTP/2 with mutual TLS, versioned Protocol Buffers. Protocol rules in ADR-007: heartbeat and lost timeout, agent lease anchored on the acknowledged heartbeat send time, ownership token, durable result outbox, reconciliation on Hello, `DispatchRefused`, connect timeouts above 2 s per address on Windows. The WebSocket fallback was not needed.

Accepted (ADR-007 Part 2, DEC-69, validated by PoC-01 Tracks B and C on Windows Server 2019/2022/2025):

- Agent ↔ step: stdin/stdout, one JSON message per line, each protocol line prefixed by a random per-attempt marker; other stdout lines are logs; stderr is unstructured log; first message on each side declares protocol version; the agent's first stdin line carries the marker; stdin EOF means stop now; inputs and secrets arrive via stdin; large data via files in the attempt directory.

Platform DB: SQLite (ADR-004 accepted, DEC-68), behind a persistence-module interface.

Protocol and step contracts (accepted, DEC-88 and DEC-89):

- Agent-core protocol `automatrpa.agent.v1` (`src/AutomatRpa.Protocol`): the agent's identity comes from its mTLS certificate, never a message field; the ownership token is the installation-wide `dispatch_seq`; credentials travel only in the dispatch; a new session of the same agent supersedes the old one; default limits 4 MiB per message, 1 MiB inline outputs, 16 KiB per log line, 500 lines per batch; logs are not durable across an agent crash, results are. Within v1 only compatible changes: `tests/AutomatRpa.Protocol.Tests/agent-v1.fields.txt` pins the released surface.
- Step contract (`schemas/values/v1`, `step-type/v1`, `step-protocol/v1`): decimal as text, datetime as RFC 3339 with an optional RFC 9557 zone, int64, tables and artifacts as files in the attempt directory; steps report only `transient` or `permanent`; runtimes `python` and `executable`; entry point is a file path, never a command line; schema ids are URNs.

Flow format and expressions (ADR-005 accepted, DEC-73, confirmed by the PoC-02 prototype on branch `poc/poc-02-flow-format`):

- Flows are `*.flow.yaml` files in a restricted YAML subset (no anchors, aliases, tags, merge keys or duplicate keys; one UTF-8 document), typed by the published JSON Schema `automatrpa/flow/v1`; structure is a tree of blocks (`choose`, `parallel`, `foreach`, `try`, `stop`, subflow, `finally`).
- Expressions are CEL inside `${{ }}`, with platform extensions (decimal, datetime with named time zones, business calendars), a per-evaluation cost limit, no clock and no access to secrets. Library: Cel.NET, behind the expressions-module interface, with the workarounds listed in ADR-005.
- One validator in C# for the core, the CLI and the IDE (via the API); the Python SDK calls the CLI. Do not ship the JsonSchema.Net NuGet binaries (Open Source Maintenance Fee EULA, see ADR-005).
- Structural validation (ADR-011, DEC-78, confirmed by the PoC-07 prototype on Linux): `Corvus.Text.Json.Validator` (Apache-2.0) behind a validation-module interface; published schemas in draft 2020-12 using only the restricted keyword vocabulary checked in CI (`format` excluded); `pattern` values in the ECMA-262/.NET common subset and evaluated only by the validator, never by .NET `Regex` (its `$` accepts a final newline); messages from the platform catalog using keyword and instance locations, never library text; a failed `oneOf` is revalidated against the branch chosen from the schema; the official JSON-Schema-Test-Suite for the vocabulary plus the flow corpus gate every library update; ship the Unicode-3.0 notice.

Web UI and IDE editor (ADR-008 accepted, DEC-74, confirmed by the PoC-03 prototype on branch `poc/poc-03-web-ui`, including Windows Server 2025 with Edge and Firefox):

- React + strict TypeScript, built with Vite into static files with no external resource at run time; React Aria components, FormatJS (ICU) messages, TanStack Query, API client generated from the OpenAPI document; tests with Vitest, Playwright and axe-core.
- IDE editor: CodeMirror 6 (YAML, CEL in `${{ }}`, Python highlighting only in v1; completion from the JSON Schema and the step-type catalog). Diagnostics always come from the core API (single validator, CA-025.2); the browser never shows errors of its own.
- The core serves the UI and the API on the same origin; IIS in front as a reverse proxy is optional. CSP: `script-src 'self'` without `unsafe-inline`/`unsafe-eval`, styles by per-response nonce (`<meta name="csp-nonce">`, needed by CodeMirror and React Aria), so `index.html` is rendered per response. Never insert HTML from data (T-09).

Capacity (RNF-014, DEC-70): reference server 16 vCPU / 32 GB; installer default global limit 1.25 runs per vCPU, up to 20; protocol defaults heartbeat 2 s, lease 7 s, lost 10 s (DEC-69).

Accepted (ADR-006, DEC-75, validated by the containment suite on Windows Server 2019/2022/2025 — eleven Track A cases contained in M2, five of eleven in the M0 control):

- Each attempt runs in a Job Object, under a per-slot local account (batch logon) with the token lowered to Low integrity, in its own directory (explicit descriptor plus Low label); a per-slot Windows Firewall rule implements RF-029. Defaults: job memory 2 GB, 64 processes, no CPU cap (Q-06.3).

Accepted (ADR-009, DEC-76, confirmed by the PoC-05 prototype on Linux and Windows Server 2019/2022/2025):

- Real-time events: Server-Sent Events over the public API (`GET /api/v1/events`, plus a log stream per attempt resumed by position), no new dependency. Events are small notices published only after the commit; ids are `<epoch>-<sequence>` with an in-memory buffer and `reset`; the API stays the source of truth (snapshots return `position`, resources carry a version). Authorization per event (CA-015.4), streams and background refetches never renew the session, `data` is single-line JSON (T-09), bounded queues with a write timeout, coalesced queue notices, no compression, polling every 3 s as degraded mode.
- With IIS in front, events need ARR `bufferChunkedResponses="false"`, HTTP/2 off in http.sys and `text/event-stream` excluded from dynamic compression; the core serving directly is the recommended setup.

Accepted (ADR-010, DEC-77, confirmed by the PoC-06 prototype on Linux and Windows Server 2019/2022/2025, with vTPM):

- Promotion package between separate installations: a ZIP with `manifest.json` (SHA-256 of every file, content hash of CA-027.4, credentials by name only) signed in a DSSE envelope, `payloadType` `application/vnd.automatrpa.promotion.v1+json`, ECDSA P-256/SHA-256. The algorithm comes from the format version and the pinned key, never from a package field. No new dependency.
- Key: one per exporting installation, a CNG machine key, not exportable, full control only for the core's service account and SYSTEM (the core deletes retired keys); TPM or HSM key storage provider as an option; no backup. The public key is recorded at creation and checked by the core.
- Trust: origins pinned by public key through the local CLI with fingerprint confirmation (RF-018); every key and import event audited (RF-020).
- Import, untrusted until verified, in order: ZIP structure, limits and entry names; signature with an active pinned key (strict JSON); manifest read from the signed payload and equal to `manifest.json`, origin matching the key, every file listed with its hash and nothing extra; RF-027 checks. Idempotent by package id and content. Signing never replaces approval (DEC-27); mixed-mode internal promotion is not signed.

Accepted (ADR-012, DEC-81, confirmed by the PoC-08 prototype on Linux and Windows Server 2019/2022/2025, with vTPM):

- Vault: two-level envelope with AES-256-GCM (a data key per secret version, wrapped by the AES-256 master key); associated data binds each blob to vault, secret, version, environment, kind and master key; values in `vault.db` (SQLite, `secure_delete` on); replacing a secret deletes the old versions in the same transaction. No new dependency.
- Master key protector: a non-exportable CNG RSA machine key (RSA-3072 software KSP by default, RSA-2048 TPM or HSM optional), DACL full control only for the core's service account and SYSTEM, as in ADR-010. DPAPI is not used (machine scope opens for every local account, slot accounts included).
- Recovery: an RSA-3072 recovery key pair created at setup; each master key keeps a copy wrapped with the recovery public key; the private key leaves the server once as encrypted PKCS#8 (PBKDF2-HMAC-SHA256, 600 000 iterations, passphrase of at least 16 characters via hidden input or stdin) and is kept offline.
- Rotation and protector change run inside the core in one transaction, with no downtime; restore on a clean server goes through the local CLI with the recovery key, over the local admin channel of ADR-013.

Accepted (ADR-013, DEC-85, confirmed by the PoC-09 prototype on Linux and Windows Server 2019/2022/2025):

- Local admin channel (RF-018): a Windows named pipe served by the core's own service, HTTP/2 and gRPC on top (ADR-007 stack, no new dependency), in a Kestrel host separate from the public API. DACL: full control for the service and SYSTEM, read/write for Administrators; the default integrity label keeps Low integrity (slot) processes out; remote clients are refused.
- The core authorizes every call from the pipe client's token: Administrators group enabled at high integrity, or SYSTEM; never a message field. Every call is audited with the OS user, SID, logon kind, process and session (CA-020.5); payloads never.
- The CLI checks that the pipe's server process is the core service's process (SCM) before sending, and connects at the identification impersonation level. Core stopped: the CLI reports it and never touches the files; restore and migrations use the core's maintenance mode. Elevated WinRM sessions are accepted. The agent serves the same channel on its server (slot password rotation, diagnostics). Linux: Unix socket for development only.

## 6. Security rules (non-negotiable)

- **Secrets** are never passed as command-line arguments or environment variables, never written to logs, config files in clear text, or responses, and are never returned by any interface (RF-011, RNF-003). Deliver them only to authorized attempts, over stdin, and wipe them after the attempt.
- Step code is **untrusted**. Treat everything an attempt sends (logs, outputs, artifacts, captured pages) as untrusted input: validate, size-limit, render as text (T-09).
- Every API route authenticates and authorizes per resource (RF-019, T-08). Every critical action is written to the append-only audit trail (RF-020).
- TLS 1.2+ on all network traffic (RNF-002). LDAPS for AD, TLS for SMTP.
- Never commit credentials, keys, certificates, real company data or personal data. Test fixtures use obviously fake values.
- New dependencies (NuGet, PyPI, npm) must have a license compatible with Apache-2.0, be pinned (with hashes where the ecosystem supports it) and be justified in the PR (RNF-012).

## 7. Code and contribution conventions

- Language: code, identifiers, comments, commit messages, PR descriptions and new code-level docs are in **English** (DEC-15). UI strings are externalized for i18n; v1 ships pt-BR (RNF-017). No hard-coded user-visible text.
- Every commit carries a DCO sign-off: `git commit -s` (ADR-001). No CLA.
- All changes land through pull requests. GitHub Actions is manually dispatched for each PR (DEC-111): before each PR, run the Linux steps of section 8 locally (format, build, tests, coverage gate, license checks) and put their result in the PR. CI (formatting, static analysis, tests on Linux and Windows Server 2022 and 2025, license, vulnerability and secret scans) runs by hand for each code PR and again when a milestone closes, and the milestone is not declared delivered until it passes (RNF-009, RNF-012, RNF-019). In M2, also start it by hand on each PR that changes Windows-only code (isolation, slot accounts, firewall, the platform module), which cannot run on Linux (DEC-93).
- Conventional, small commits; one logical change per PR.
- Store times in UTC; use named time zones for schedules and display (RNF-007).
- Structured logs with run, step and attempt correlation IDs (RNF-006).
- Respect module boundaries: no module reads another module's storage directly (RNF-020).
- Glossary (canonical English names): flow, flow version, run, step, step type, step run, attempt, agent, slot, artifact, expression (see the spec glossary).

## 8. Build, run and test

Since M0 the solution holds the module skeleton (`src/`, one project per module of the data model and Architecture v0) and the architecture tests (`tests/`). Module boundaries are declared in `eng/modules.json` and enforced by `tests/AutomatRpa.Architecture.Tests` (RNF-020, AP-04, AP-08); a new project must be added there. The SDK is pinned in `global.json` (.NET 10.0.402, latest patch), packages in `Directory.Packages.props` with lock files; tests run on Microsoft.Testing.Platform.

Commands (run on Linux before each PR; CI runs the same steps on Linux, Windows Server 2022 and 2025 in `.github/workflows/build.yml`, started by hand when a milestone closes, DEC-90: the `build` and `docs` workflows, with the commit of the previous milestone close as the `base` input):

```sh
dotnet restore AutomatRpa.slnx --locked-mode     # CI=true also forces locked mode
dotnet format AutomatRpa.slnx --verify-no-changes --no-restore
dotnet build AutomatRpa.slnx -c Release --no-restore   # warnings are errors
dotnet test --solution AutomatRpa.slnx -c Release --no-build --coverlet --coverlet-output-format cobertura --results-directory TestResults
```

Validate flow files locally with the same validator as publication (CA-001.3): `dotnet run --project src/AutomatRpa.Cli -c Release -- validate --catalog <folder of step-type manifests> [--format json] <file.flow.yaml>...` (exit 0 valid, 1 invalid, 64 usage, 66 unreadable input; messages follow the UI culture, pt-BR or English). Test fixtures: `tests/AutomatRpa.Flow.Tests/Catalog` and `Corpus`.

Run the core: `AutomatRpa.Core.Host run --data <folder> [--maintenance] [--agent-endpoint <address:port>] [--admin-socket <path>]` (the local administration channel answers in every state; the agent channel and the queue start once the installation is set up, and never with `--maintenance`, ADR-013 rule 7). Set it up once with the CLI, the secrets on the standard input or typed without echo: `AutomatRpa.Cli setup --name <name> --mode production|development|mixed --admin <user> (--tls-pfx <file> | --tls-self-signed <names>) --recovery-key-out <new file> [--admin-socket <path>]`. On Linux this is the development transport and the caller must be root.

The agent tests run step fixtures as real processes under Python 3.12 or later on the PATH (`python3` or `python`), with and without the SDK: the conformance suite of the step contract is `tests/AutomatRpa.Agent.Tests/StepConformanceTests.cs` (CA-004.1, CA-004.2). The fault-injection tests (N5) set up an installation in process (initial setup, step type, enrolled agent, published flow, queued runs), then start the product's core host (`AutomatRpa.Core.Host.dll run --data <folder> --agent-endpoint 127.0.0.1:<port>`) as a process of its own, kill it from outside in the middle of runs and start it again (`tests/AutomatRpa.Integration.Tests/CoreRestartTests.cs`, CA-009.1). On Windows they run only on CI runners or with `ARP_INSTALL_TESTS=required`, since the setup creates the vault's machine key under the product's name.

Python step SDK (`sdk/python`, standard library only; the `python-sdk` job of `build.yml`), from that folder in a virtual environment: `python -m pip install --require-hashes --no-deps -r requirements-dev.txt`, then `python ../../eng/python_license_check.py requirements-dev.txt`, `ruff format --check && ruff check`, `mypy` (strict) and `coverage run --source=src -m pytest && coverage report --fail-under=70`. Tool versions live in `requirements-dev.in`; regenerate the hashed `requirements-dev.txt` with the `uv pip compile` command written there. The browser tests of the SDK (CA-013.2) run a real headless Chromium: install `requirements-browser.txt` the same way, then `python -m playwright install chromium-headless-shell` and point `ARP_BROWSER_DIR` at its `chromium_headless_shell-*` folder; without it they are skipped, and `ARP_BROWSER_TESTS=required` (CI on Linux) turns a missing browser into a failure. The tests of `std.sql.postgresql` start a throwaway TLS-only PostgreSQL server: install `requirements-sql.txt` the same way and have PostgreSQL's `initdb` and `pg_ctl` under `/usr/lib/postgresql/<version>/bin` or at `ARP_POSTGRES_BIN`; without them they are skipped, and `ARP_SQL_TESTS=required` (CI on Linux) turns that into a failure.

Coverage gate (Test strategy, section 6), after the tests: `python3 eng/coverage_gate.py --base origin/main TestResults/*.xml` (88.2% of the changed product lines, module floors by kind; CI merges the Linux and Windows reports). The traceability checker runs inside the tests (`tests/AutomatRpa.Architecture.Tests/TraceabilityTests.cs`): name acceptance-criterion tests `CA_ttt_n_...`, keep every criterion in a milestone exit of the Delivery plan, and add a milestone to `eng/milestones.json` in the PR that closes it.

Web UI (`web/`, ADR-008; the `web` job of `build.yml`), from that folder with Node 22: `npm ci`, `npm run typecheck`, `npm run lint`, `npm run check:api`, `npm run test`, `npm run build` (with the CSP and size checks) and `npm run test:e2e` (Playwright, headless Chromium; `PLAYWRIGHT_CHROMIUM` may point at a preinstalled browser). The built `web/dist` is what the core serves next to its executable (`web/`, with a per-response CSP nonce).

Windows installers (`installer/`, ADR-014; `.github/workflows/installer.yml`, called by `build.yml` and `release.yml`): on Windows only, `pwsh installer/build.ps1 -Version <x.y.z> -ReleaseDir <release ZIPs> -OutDir <folder>` builds the WiX Toolset 7 packages (its OSMF EULA is accepted in `installer/Directory.Build.props`), the setup program and the portable ZIP; `installer/tests/Invoke-InstallerTest.ps1 -Scenario <name>` runs an install scenario on a disposable server. On Linux only the setup interface (`installer/SetupUI`, .NET Framework 4.7.2 with reference packages) builds.

Supply-chain checks (RNF-012; the `supply-chain` job of `build.yml`): `python3 eng/npm_license_check.py` and `npm audit --omit=dev` in `web/` for the npm packages, `python3 eng/license_check.py` (every NuGet package, direct and transitive, must carry an allowed SPDX license, or a hash-pinned review in `eng/license-reviews.json` when the package ships its license as a file), `python3 eng/python_license_check.py <requirements.txt>` for the pinned Python tools (same allowed list; a reviewed development-only tool may carry another license), the NuGet audit at every restore (any known vulnerability fails the build; `dotnet list AutomatRpa.slnx package --vulnerable --include-transitive` reports them), gitleaks 8.30.1 with `.gitleaks.toml` on the change and the tree, and `npx --yes @redocly/cli@2.3.0 lint docs/api/openapi.yaml`.

The build uploads no artifact: each platform passes its coverage to the `coverage` job as a compact summary in a job output (`eng/coverage_gate.py --summarize`), so the account's Actions storage quota never blocks it. `.github/workflows/artifact-cleanup.yml` still deletes artifacts older than a day, daily and by hand (`max_age_hours`, 0 for all).

After changing a package version, run `dotnet restore AutomatRpa.slnx --force-evaluate` and commit the updated `packages.lock.json` files. Do not document commands that have not been run.

## 9. Environment limits for AI agents

- The authoritative test targets are Windows Server 2022 and 2025, in CI when a milestone closes (DEC-90); each code PR now receives manually dispatched CI under DEC-111; report the platforms actually executed. Windows Server 2019 stays supported (DEC-45) but has no automated tests (DEC-87). If you work in a Linux sandbox you cannot validate Windows isolation, Windows services, Job Objects, IIS or Windows performance. Say so explicitly; never claim Windows behavior was verified unless it was executed there.
- Do not claim tests passed, benchmarks ran or integrations work unless you ran them and can show the output.

## 10. Open risks to keep in mind

- **R-11:** the project was renamed from AutomatOS to AutomatRPA (DEC-72) because "Automatos" is a registered trademark in Brazil (INPI). The maintainer reports the name check and the trademark filing done (DEC-152); the repository stays private until the maintainer publishes it. Governance files (LICENSE, CONTRIBUTING, CODE_OF_CONDUCT, SECURITY, GOVERNANCE) exist.
- **R-15:** concurrency and recovery defects in the in-house durable core. Fault-injection tests are permanent, not just a PoC activity (RNF-005).
- **T-02 / T-03 / T-05:** self-approval, network egress of secrets, promotion package tampering. Mitigations are P-01…P-05 (approved, DEC-53): signed promotion packages (RF-027, ADR-010), per-slot egress control (RF-029, P1, in v1 per DEC-83), browser/library security update notice (RF-024), self-approval warning (RF-027), disk quotas (RF-010).

## 11. Working mode for AI agents (maintainer directive, 05/11/2026)

Work as an autonomous development agent, not as an assistant that narrates each move. The priority is to execute and deliver.

1. Do not interrupt the work to report routine steps or intermediate progress.
2. Do not ask for approval of technical decisions within the scope and the instructions already set.
3. Do not send messages such as "analyzing", "I will implement", "now testing" or the like.
4. Keep working until the task is fully done or a real blocker is reached.
5. Give one final, objective, consolidated answer when the work is done.
6. During the work, contact the maintainer only for a blocker that needs human action, a decision that cannot be taken safely, or an indispensable authorization.
7. In the final answer: what was done, the tests run, their results, the limitations and, above all, the actions that depend on the maintainer.

This does not lift the rules above that need maintainer approval: new or changed requirements and decisions (section 3, rules 1, 2 and 4) are still asked, with a recommendation.
