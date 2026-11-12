# Autonomous execution state

Continuity document of the autonomous delivery mission (maintainer directive of 12/11/2026): what was verified,
what was done, what is in progress and the exact next task. A new session reads this file first, then checks it
against Git and GitHub; the repository wins when they differ. It is a working record, not a source of truth:
requirements, decisions and criteria stay where `docs/README.md` says.

Last update: 12/11/2026.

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
| M2-2 | Initial setup by the local CLI: mode, first administrator, TLS certificate (RF-018, RF-026, RF-019) | Done on Linux; Windows-only parts wait for CI | `CoreSetupTests` (27 cases), smoke run of the binaries | Windows CI run (DEC-93) |
| M2-2b | Vault created at setup with a CNG protector and the recovery key (ADR-012) | Partial: the Linux development protector is tested; `CngRsaKeys` and the DPAPI store of the TLS key run only on Windows | `CoreSetupTests.ADR_012_*` | Windows tests of `CngRsaKeys`, `UserProtectedData` |
| M2-3 | Maintenance mode of the core (ADR-013, rule 7) | Partial: `run --maintenance` serves only the local channel and dispatches nothing. The API answering 503 comes with the API (M3); restore and migrations use it in M8 | `CoreSetupTests.ADR_013_rule_7_*` | M3: 503 on the API |
| M2-4 | Attempts under slot accounts in `automatrpa-agent run`, with the DEC-98 check | Pending | — | Compose `AttemptRunner` + `SlotStepHost` + `SlotFirewall.Verify`; needs the step-type files on the agent (RF-024): decide the minimal distribution in M3 |
| M2-5 | End-to-end test of the agent channel's audit with a real core and agent | Pending | — | Integration test with `CoreRuntime` and `AgentService` |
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
| P-4 | The core keeps its TLS key under DPAPI in the scope of its service account (Windows); a 0600 file on Linux, development only | `CoreCertificateStore` | ADR-013 says the key travels to the core by the local channel; no ADR says where it rests. User-scope DPAPI is the precedent of the slot passwords (#89); the machine scope stays excluded (ADR-012) |
| P-5 | `setup --tls-self-signed`: the core can create its own certificate (ECDSA P-256, 397 days) | `CoreCertificateStore.SelfSigned` | A clean server has no CA; agents pin the key (DEC-94). A certificate of the organization is the other option |
| P-6 | Default port of the agent channel: 7443 | `CoreOptions` | No document fixes a port |
| P-7 | Linux development protector of the vault (`dev-file`), refused on Windows | `HostProtectorKeys` | Keeps the CI and development flows whole on a platform that is not supported (DEC-45) |
| P-8 | `AutomatRpa.Core.Host` may reference `AutomatRpa.Flow` | `eng/modules.json` | The host composes the expression evaluator the run engine needs (ADR-005) |
| P-9 | Before the setup the Windows pipe is `automatrpa-admin-setup` (no installation id exists yet) | `CoreRuntime` | ADR-013 rule 1 names the pipe after the installation id |

## 4. Work in progress and next task

- Branch: `claude/automatrpa-v1-delivery-e59o5g`.
- Done in this branch: M2-2, M2-2b (Linux), M2-3 (part).
- **Next task, exactly:** M2-5 (integration test of the agent-channel audit with `CoreRuntime` and a real
  `AgentService`), then M2-4, M2-6, the Windows CI run and the M2 report.

## 5. Environment notes

- .NET SDK 10.0.402 installed with `dotnet-install.sh` in `/root/.dotnet` (set `DOTNET_ROOT` and `PATH`).
- The sandbox is Linux: nothing Windows-only was executed here (CLAUDE.md, section 9).
