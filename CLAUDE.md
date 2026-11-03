# CLAUDE.md — AutomatRPA

Guidance for Claude Code (and any AI coding agent) working in this repository. Read this file fully before making changes.

## 1. What this project is

AutomatRPA is an open-source (Apache-2.0) enterprise process automation platform, built from scratch. Developers write automations as code: a declarative **flow** made of **steps**. The platform orchestrates, schedules, queues, executes steps in isolation, and monitors them through a local web UI.

- v1 automation types: web UI automation (Playwright, headless only), API/integrations, data processing. Desktop automation is v2 (DEC-06).
- Deployment: on-premises **Windows Server 2019, 2022, 2025**, internal network, one organization per installation (DEC-09, DEC-12, DEC-45).
- Capacity target: 200 published flows and 20 concurrent runs on a single server (DEC-49, RNF-014).
- Project stage: discovery, requirements, architecture decisions (ADR-001 to ADR-012), data model, API, test strategy and the Stage 6 delivery plan are done. Next: the Stage 7 coherence review, then milestone M0. **There is no product code yet.** Product code goes into this single repository (DEC-83). The disposable proofs of concept (PoC-01 to PoC-08) stay on the `poc/*` branches and are never merged (DEC-50).

## 2. Sources of truth — read before acting

| Topic | File |
| --- | --- |
| Document map and maintenance rules | `docs/README.md` |
| Requirements (RF-001…RF-029, RNF-001…RNF-020, acceptance criteria CA-xxx.n, traceability matrix) | `docs/requirements/specification.md` |
| All decisions (DEC-01…DEC-83) and ADR index | `docs/decisions.md` |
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
| Data model (accepted, DEC-79) | `docs/architecture/data-model.md`; SQL in `docs/architecture/schema/` |
| Public API specification (accepted, DEC-80; changes RF-019 and RNF-002) | `docs/architecture/api-specification.md`; machine-readable part in `docs/api/openapi.yaml` |
| Test strategy (accepted, DEC-82; the RNF-009 test plan: coverage gates, CI cadence, CA traceability check) | `docs/quality/test-strategy.md` |
| Delivery plan by milestones, Stage 6 (accepted, DEC-83; M0 to M8, prototype = M3; the Marco column of the traceability matrix) | `docs/plan/delivery-plan.md` |
| Build-vs-extend evaluation | `docs/evaluations/dp-06-build-vs-extend.md` |

Design documents are in **Brazilian Portuguese** for now (pending translation, see DEC-15). Read them as they are; do not translate them unless asked.

## 3. Hard rules

1. **Do not invent requirements, decisions or features.** If something is not in the docs, say so and propose it as a *proposal*, never as fact. Distinguish clearly: confirmed / proposed / pending / unknown.
2. **Do not decide pending ADRs silently.** Pending: one gap has no ADR yet and must not be implemented silently: the channel by which the local-admin CLI reaches the core (RF-018, AP-04; Q-DM.2 in `docs/architecture/data-model.md`, approved to become an ADR by DEC-79). Accepted: ADR-004 (SQLite, DEC-68), ADR-005 (flow format and expressions, DEC-73), ADR-006 (Windows execution isolation, DEC-75), ADR-007 Parts 1 and 2 (DEC-56, DEC-69), ADR-008 (web UI and IDE editor, DEC-74), ADR-009 (real-time events channel, DEC-76), ADR-010 (promotion package signing, DEC-77), ADR-011 (product JSON Schema validator, DEC-78) and ADR-012 (vault cipher and master key, DEC-81). If work needs a pending one or a decision no ADR covers, stop and ask, or implement behind an interface and flag it.
3. **Traceability.** Every PR, commit body and test that implements or verifies a requirement references its IDs (`RF-009`, `CA-009.4`, `RNF-005`, `ADR-007`). Tests for acceptance criteria are named after them (e.g. `CA_009_4_returning_agent_cannot_complete_reassigned_step`).
4. **Changing a requirement or decision** requires maintainer approval. When approved, update the single source of truth and the traceability matrix in the same PR. Decisions are never deleted; they are marked "Superseded by …".
5. **Never commit the reference product's requirements document** or anything derived from that product or any other proprietary product (DEC-01, DEC-16). Nothing in this repository may copy their text, code, names or structure, or name the reference product.
6. **PoC code is disposable** (DEC-50). It lives under `poc/` (or a separate repository) and is never imported by product code. Reuse design via ADRs, not code (R-19).

## 4. Architecture principles (from `docs/architecture/architecture-v0.md`)

| ID | Principle | Status |
| --- | --- | --- |
| AP-01 | The core never executes step code; only the agent does, in isolated processes | Approved |
| AP-02 | Core is a modular monolith: one service, explicit module boundaries, no microservices | Approved as PoC basis (DEC-54) |
| AP-03 | The agent always initiates the connection to the core, over mutually authenticated TLS | Approved as PoC basis |
| AP-04 | The core is the single writer to the database and file storage; agents have no DB credentials | Approved as PoC basis |
| AP-05 | Every state change is persisted before it is acknowledged; results require the current ownership token (attempt number) | Approved as PoC basis; validated by Track B |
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
- Rotation and protector change run inside the core in one transaction, with no downtime; restore on a clean server goes through the local CLI with the recovery key. These local commands wait for the local-admin channel ADR (Q-DM.2).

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
- All changes land through pull requests; CI must pass: formatting, static analysis, type checks, tests, license and vulnerability scans, secret scanning (RNF-009, RNF-012, RNF-019).
- Conventional, small commits; one logical change per PR.
- Store times in UTC; use named time zones for schedules and display (RNF-007).
- Structured logs with run, step and attempt correlation IDs (RNF-006).
- Respect module boundaries: no module reads another module's storage directly (RNF-020).
- Glossary (canonical English names): flow, flow version, run, step, step type, step run, attempt, agent, slot, artifact, expression (see the spec glossary).

## 8. Build, run and test

There is no build yet. When the first buildable code lands, replace this section with the exact commands to restore, build, test, format and run each component on Windows and (where applicable) Linux. Do not document commands that have not been run.

## 9. Environment limits for AI agents

- The authoritative test targets are Windows Server 2019/2022/2025. If you work in a Linux sandbox you cannot validate Windows isolation, Windows services, Job Objects, IIS or Windows performance. Say so explicitly; never claim Windows behavior was verified unless it was executed there.
- Do not claim tests passed, benchmarks ran or integrations work unless you ran them and can show the output.

## 10. Open risks to keep in mind

- **R-11:** the project was renamed from AutomatOS to AutomatRPA (DEC-72) because "Automatos" is a registered trademark in Brazil (INPI). Keep the repository private until the name check in the target markets and the trademark filing are done. Governance files (LICENSE, CONTRIBUTING, CODE_OF_CONDUCT, SECURITY, GOVERNANCE) exist.
- **R-15:** concurrency and recovery defects in the in-house durable core. Fault-injection tests are permanent, not just a PoC activity (RNF-005).
- **T-02 / T-03 / T-05:** self-approval, network egress of secrets, promotion package tampering. Mitigations are P-01…P-05 (approved, DEC-53): signed promotion packages (RF-027, ADR-010), per-slot egress control (RF-029, P1), browser/library security update notice (RF-024), self-approval warning (RF-027), disk quotas (RF-010).
