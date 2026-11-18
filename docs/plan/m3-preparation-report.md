# M3 preparation report — 16/11/2026

Status: preparation only. M3 is open; M4 through M8 have not started. This is not a milestone closing
report and makes no claim of a v1 candidate. No product version or release tag was created in this work.

## Baseline and changes

The checked-out `main` is `ba9eebe7a71f864201ab9b3ee155ded7ddf9b0d2`, the merge of PR #98.
`eng/milestones.json` closes M0, M1 and M2. The M2 report records 88.2% changed-line coverage;
that is historical CI evidence, not a new measurement.

PR #99 already existed and contains the initial index and continuity corrections. Its documentation
workflow was dispatched and passed: [run 43947165865](https://github.com/Lbrums/automatrpa/actions/runs/43947165865),
head `30a1e07fb5c9ffbcd9950588a496022b8ef31e61`.

M3 is [milestone 1](https://github.com/Lbrums/automatrpa/milestone/1), with one issue per delivery:
issues #100 (Stage 5 and provisional decisions), #101 (API contract), #102 (installation and maintenance),
and #103 (API implementation), #104 (UI, CLI and demonstration), #105 (acceptance and closing).
All remain open. The preparation branch builds on #99 and must follow it in the merge sequence.

DEC-99 through DEC-110 record P-1 through P-12 as **DEC provisória, sujeita a revisão**.
The agent protocol and data model now share the exact step-type content-hash byte definition;
the proto comment points to it without changing the published surface. The compatibility policy and
installation-security preparation document hardening and recovery custody, and identify validation still
pending. `CLAUDE.md` now recognizes the M2 closure and the actual repository name.

## Verification

- Locked restore with .NET SDK 10.0.402: passed.
- Release build with `-m:1 --no-restore`: passed, zero warnings and errors.
  The first build using default parallelism failed with MSB4166 (child node exited prematurely).
  No source change or test suppression was used to obtain the serial build result.
- Protocol tests: 19 passed, zero failed or skipped. Architecture tests: 18 passed, zero failed or skipped.
- Markdown lint: 46 files checked, zero errors after adding this report.
- Relative-link checks on the changed document index, data model and both operations documents: passed.
- `git diff --check`: passed.
- No product executable line changed; changed-line coverage was not remeasured. The 88.2% delivery target
  still applies to future product changes. No new Windows execution or milestone-wide acceptance was run.
- No OpenAPI, runtime, error-code or audit-action change in this documentation preparation.

## Blocker and remaining work

Automatic approval review rejected the attempted merge of PR #99. Its stated reason was that merging
into the default branch is consequential and the trusted transcript did not explicitly authorize that
exact merge. No alternative merge path was used. Human authorization for #99 is required by that review
system; the rejection is not a failed CI check.

The CI-cadence decision, complete OpenAPI and audit contract, TLS-storage abstraction, service installer,
API, UI, CLI, demos and N5 host migration remain M3 work. The operational sequence is preparation,
not evidence of a working clean-server installation. M3 must not close before all acceptance criteria
and Windows Server 2022/2025 CI pass. M4 through M8 remain dependent deliveries under the plan.

## Ações humanas pendentes

- Provide the merge authorization required by the automatic review for PR #99.
- Archive `automatos-client` and `automatos-front`.
- Resolve trademark risk R-11 before making the repository public.
- Reserve the reference server with 16 vCPU and 32 GB.
- Have an external person perform installation using only the documentation once the installer is ready.
- Validate TPM on real hardware; Windows Server 2019 remains without automated CI under DEC-87.
- Supply real signing keys and certificates; future automated signing tests must use test keys.
- Provide credentials and resources outside the repository and CI where required.

Known risks remain those of the M2 report, plus the blocked merge sequence. No completion, signature,
reference-server performance, clean-server restoration or accessibility review has been simulated.
