# AutomatRPA delivery status — 16/11/2026

Status: M3 in progress, blocked on GitHub Actions budget. This is a consolidated progress report,
not an M8 closing report or a declaration of a v1 candidate. No failed or unexecuted check is waived.

## Milestones and versions

| Milestone | Verified state | Version/tag |
| --- | --- | --- |
| M0 | Closed; baseline report and milestone registry | No tag listed in the repository audit |
| M1 | Closed; baseline report and milestone registry | No tag listed in the repository audit |
| M2 | Closed by PR #98; its report records the milestone CI | No tag listed in the repository audit |
| M3 | Partial: prerequisites and identity component prepared; public API/UI/CLI/installer/demos remain | 0.1 planned, not tagged |
| M4 | Not started | 0.2 planned, not tagged |
| M5 | Not started | 0.3 planned, not tagged |
| M6 | Not started | 0.4 planned, not tagged |
| M7 | Not started | 0.5 planned, not tagged |
| M8 | Not started | v1 candidate not delivered or tagged |

The M3 milestone and six delivery issues are [milestone 1](https://github.com/Lbrums/automatrpa/milestone/1)
and #100–#105. No later milestone is declared delivered.

## Main and pull requests

The user explicitly authorized merging PRs #99 and #106. Their exact tested heads were checked and merged
in order. `main` reached `aa25ae14c95b37904483ccfac09e037438ae87e3`; no force-push or history deletion occurred.
The earlier automatic approval rejection is resolved and is no longer the blocker.

| PR | Contents | State and evidence |
| --- | --- | --- |
| [#99](https://github.com/Lbrums/automatrpa/pull/99) | Post-M2 index and continuity | Merged as `a98e8ff`; docs CI [43947165865](https://github.com/Lbrums/automatrpa/actions/runs/43947165865) passed |
| [#106](https://github.com/Lbrums/automatrpa/pull/106) | Provisional defaults, content hash, compatibility and security/custody preparation | Merged as `aa25ae1`; docs CI [43948330540](https://github.com/Lbrums/automatrpa/actions/runs/43948330540) passed |
| [#107](https://github.com/Lbrums/automatrpa/pull/107) | Seven missing M3 OpenAPI operations, security contract, CI cadence and 88.2% coverage gate | Open; docs CI passed on `0443a58`; full build blocked by budget |
| [#108](https://github.com/Lbrums/automatrpa/pull/108) | Replaceable TLS storage; cancellation conformance diagnostics | Open; initial Windows Server 2022 failure recorded below; follow-up CI cannot close while budget blocks required jobs |
| [#109](https://github.com/Lbrums/automatrpa/pull/109) | Transactional local identity and forward schema migration | Open, stacked on #107; local checks below; docs and required Linux CI jobs blocked before starting |

The seven operations in #107 are CLI token issuance, own-password change, version detail/content,
active-version selection, step detail and attempt detail. These are contracts; their HTTP implementation
is not falsely declared complete. #109 implements the local identity component only. Origin validation,
permission/rate middleware, SSE, public routing and the remaining #103 work are still pending.

## Tests, coverage and failures

- Baseline .NET Linux suite: 890 tests, 842 passed, 48 skipped, zero failed. Skips require Windows or a
  privileged Unix caller; they are not evidence of Windows acceptance.
- #107 coverage-gate boundary checks: two passed, rejecting 88.1% and accepting 88.2%. Redocly 2.3.0
  accepted OpenAPI. Markdown and local relative links passed. NuGet licenses passed; pinned Python licenses
  passed after installing the hashed development requirements in an isolated virtual environment.
- #108 solution build: zero warnings/errors. Hosts suite: 174 tests, 161 passed, 13 skipped, zero failed.
  Its added test performs setup/status/restart with a replacement provider and verifies no default TLS
  directory is created. Five changed executable lines were covered locally (5/5).
- #108 first full CI [43957615798](https://github.com/Lbrums/automatrpa/actions/runs/43957615798)
  failed on Windows Server 2022 in the existing minimal-step cancellation conformance case. It reported
  about 5.076 seconds and violated an unrelated four-second wall-clock assertion. The Windows 2025 and
  Linux jobs passed; the combined gate did not run because Windows 2022 failed.
- The #108 follow-up (`c0214ca`) uses the DEC-92 default ten-second grace and observes natural zero exit
  with no Kill for the cooperative process, and actual forced Kill for the stubborn process. The latter
  must still receive its full one-second grace, measured monotonically. Both stop calls have a bounded
  wait. No test is disabled. Local agent suite: 94 tests, 59 passed, 35 Windows-only skips, zero failed.
  The new full CI is [43959380547](https://github.com/Lbrums/automatrpa/actions/runs/43959380547).
  Its Linux, Windows Server 2022 and Windows Server 2025 jobs all passed. Supply-chain and both SDK
  jobs passed as well. The final combined coverage job (check 133625733942) was blocked before starting
  by the Actions budget, so the complete CI is still not green.
- #109 full Linux suite with coverage: 905 tests, 857 passed, 48 skipped, zero failed. After redacting
  credential-result text representations, the hosts suite was rerun: 187 tests, 174 passed, 13 skipped,
  zero failed. Build had zero warnings/errors. Tests cover persistent rolling lockout, concurrent failures,
  no lock extension, expiry, foreground/background renewal, hashing, CSRF separation, token underscores,
  disable/revocation, password rehash, audit rollback and preservation of M2 users during migration.
- #109 CI [43959722820](https://github.com/Lbrums/automatrpa/actions/runs/43959722820) also passed
  its Windows Server 2022 and 2025 jobs and Windows SDK job. Required Linux and supply-chain jobs were
  refused by the Actions budget, and the combined coverage gate was skipped. Overall CI is not green.
- #109 local changed executable C# coverage: 159/159 (100%). Identity: 97.4% lines and 88.4% branches.
  This is not the authoritative combined-platform gate: local Linux reports still leave Windows at 0%
  and CLI at 69.1%, below their respective floors. They must be combined with actual Windows CI.
- Final local dotnet format verification passed; Markdown lint and relative links were checked again
  after adding this report.
- No new reference-server benchmark, installation acceptance, restoration, accessibility review, SBOM,
  signing or reproducible release was claimed. M2's 88.2% measurement remains historical evidence.

## Confirmed infrastructure blocker

The jobs below failed before any step started. Their GitHub check annotations state:

> The job was not started because an Actions budget is preventing further use.

- #108 combined coverage: [43959380547](https://github.com/Lbrums/automatrpa/actions/runs/43959380547),
  check 133625733942, blocked by the same budget annotation after both Windows jobs passed.
- #108 docs: [43959583727](https://github.com/Lbrums/automatrpa/actions/runs/43959583727), check 133623085135.
- #109 docs: [43959729356](https://github.com/Lbrums/automatrpa/actions/runs/43959729356), check 133623599187.
- #107 build: [43959577623](https://github.com/Lbrums/automatrpa/actions/runs/43959577623), including
  Linux check 133623064106. The original dispatch remained queued without jobs; a second manual dispatch
  of the same head was made, preserving all checks. The original run ultimately failed under the budget
  blocker; GitHub concurrency cancelled the replacement run. No failed test was hidden by that redispatch.
- #109 build: [43959722820](https://github.com/Lbrums/automatrpa/actions/runs/43959722820), including
  Linux check 133623578163 and supply-chain check 133623577675.

Already-running jobs were allowed to continue. No additional CI dispatch is useful until the account's
Actions budget permits it. Required CI is not green, so #107–#109 are not merged and M3 cannot close.
Increasing account budget/payment limits is an action outside the repository and cannot be performed
as a code change or replaced with simulated results.

## Decisions

- DEC-99–DEC-110, already on main: P-1–P-12 adopted as **DEC provisória, sujeita a revisão**.
  TLS remains user-scope DPAPI, with the replacement abstraction prepared in #108. P-10's exact hash
  bytes are documented in the agent protocol and data model. `--python` remains until M6.
- DEC-111, in #107: manual CI per PR and milestone close; required suites retained; changed-line minimum
  raised to the M2 88.2% floor. It resolves the nightly/manual contradiction without waiving acceptance.
- DEC-112, provisional, in #107: configurable session, lockout, rate/stream and CSRF defaults; shared error
  and audit codes. Password changes revoke all of the person's sessions and tokens atomically.
- DEC-113, provisional, in #109: exact foreground session renewal; the old minute-coalescing schema comment
  is historical. Background/event activity never extends a session; N6 must measure write cost.

## Ações humanas pendentes

1. Release GitHub Actions budget for this private repository/account, then rerun the blocked checks.
2. Archive `automatos-client` and `automatos-front`.
3. Resolve trademark risk R-11 before making the repository public.
4. Reserve the reference server with 16 vCPU and 32 GB.
5. Have an external person install using only the completed documentation after the installer is ready.
6. Test TPM on real hardware. Windows Server 2019 remains without automated CI under accepted DEC-87.
7. Supply real signing keys and certificates; automated signing preparation must use test keys.
8. Supply any required credentials/resources outside the repository and CI.

## Risks and exact next steps

The M2 risks remain: durability/reconciliation (R-15), the never-reconnecting agent after core restart
(M4), Windows 2019 without CI, TLS-key DPAPI custody, and unmeasured vault latency/rotation kill points.
The M3 API, installer, UI, CLI domain commands and demonstrations are incomplete. No later milestone
is substituted by documentation or stubs. The cancellation check's revised assertions passed
on both Windows targets, but budget-blocked combined coverage and documentation are not test passes.

After Actions budget is available: finish #108 CI and inspect cancellation outcomes on Windows 2022/2025;
rerun #107 and #109 blocked jobs on their final heads; correct any actual failures; merge #107, retarget
PR #109 to main and merge only after green checks. Keep #108's cancellation fix in the subsequent branches
without force-pushing history. Continue #100–#105, including the public API, service installer and N5
migration, then close M3 only with its full report, Windows acceptance and 0.1 prerelease. Continue M4–M8
in order with the original acceptance criteria. No M8 completion or release publication is claimed here.
