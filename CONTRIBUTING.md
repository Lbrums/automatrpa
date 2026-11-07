# Contributing to AutomatRPA

Thank you for your interest in AutomatRPA. The project is starting its first milestone (M0): the
code and CI foundation. Design documents live in [`docs/`](docs/README.md); build and test commands are in
[`CLAUDE.md`](CLAUDE.md), section 8.

## Developer Certificate of Origin (DCO)

AutomatRPA uses the [Developer Certificate of Origin 1.1](https://developercertificate.org/)
instead of a CLA (ADR-001). Every commit must carry a sign-off line certifying that you have
the right to submit it under the project license:

```text
Signed-off-by: Your Name <your.email@example.com>
```

Add it automatically with:

```sh
git commit -s
```

The name and email must match the commit author. Commits without a valid sign-off cannot be
merged. To fix the last commit, run `git commit --amend -s --no-edit`.

## Workflow

1. Open an issue first for anything beyond a small fix, using the matching template.
   Feature proposals must state where the need comes from and why it is justified.
2. Create a branch from `main`. Never push directly to `main`.
3. Keep changes small: one logical change per pull request, in small, focused commits.
4. Open a pull request and fill in the template, including the tests you ran and their output.
5. All CI checks must pass and a maintainer must approve before merging.

## Traceability

Requirements, decisions and acceptance criteria have stable IDs. Reference them in pull
requests, commit bodies and tests:

| Prefix | Meaning | Source of truth |
| --- | --- | --- |
| `RF-nnn` | Functional requirement | `docs/requirements/specification.md` |
| `RNF-nnn` | Non-functional requirement | `docs/requirements/specification.md` |
| `CA-nnn.n` | Acceptance criterion | `docs/requirements/specification.md` |
| `DEC-nn` | Approved decision | `docs/decisions.md` |
| `ADR-nnn` | Architecture decision record | `docs/adr/` |
| `AP-nn` | Architecture principle | `docs/architecture/architecture-v0.md` |

Tests that verify an acceptance criterion are named after it, for example
`CA_009_4_returning_agent_cannot_complete_reassigned_step`.

## Changing requirements and decisions

Requirements and decisions change only with maintainer approval. Open an issue with the
"Requirement or decision change" template first. Once approved, the pull request updates the
single source of truth and the traceability matrix together. Decisions are never deleted;
they are marked "Superseded by DEC-nn/ADR-nnn". New ADRs start from `docs/adr/TEMPLATE.md`.

Do not decide a pending ADR inside an unrelated pull request.

## Language

- Code, identifiers, comments, commit messages, pull request descriptions and new code-level
  documentation are written in **English** (DEC-15).
- The existing design documents in `docs/` are in Brazilian Portuguese until a planned
  translation; edit them in their current language.
- User-visible text is externalized for internationalization; v1 ships pt-BR (RNF-017).

## Using AI tools

AI coding agents are part of the team (constraint C-04), and contributions written with their
help are welcome under these rules (R-03):

- **You are the author.** By signing off (DCO) you certify the contribution as your own work
  under the project license, whatever tools produced it. Review, understand and test everything
  you submit; do not submit output you could not explain in review.
- **Say so.** Mention in the pull request when an AI tool wrote a substantial part of the
  change. Agent-authored commits carry a `Co-Authored-By` trailer naming the tool.
- **Human review is mandatory** before merge. In critical areas (durable execution and recovery,
  agent–core protocol, isolation, secrets, authentication and authorization, audit trail,
  promotion and package signing) the reviewer checks the change line by line, and the pull
  request includes tests, including fault-injection tests where recovery is affected (RNF-005).
- **No unverified claims.** Never state that tests, benchmarks or Windows behavior were verified
  unless they were run and the output is in the pull request.
- **Never paste secrets, credentials, personal data, non-public company data or
  material derived from proprietary products** into an AI tool when working on this project.
- AI agents working in this repository follow [`CLAUDE.md`](CLAUDE.md).

## Secrets and data

- Never commit secrets, credentials, keys, certificates or tokens, not even test ones that
  look real. Test fixtures use obviously fake values.
- Never commit real company data or personal data, in code, fixtures, logs or screenshots.
- If you commit a secret by mistake, treat it as compromised: rotate it and tell the
  maintainers. Removing it from history is not enough.

## No material from proprietary products

AutomatRPA is developed from scratch and is independent of any proprietary product (DEC-01,
DEC-16). Do not contribute any text, code, names, structure or documents copied or derived
from proprietary products, including their requirements documents.

## Dependencies

New dependencies (NuGet, PyPI, npm) must have a license compatible with Apache-2.0, be pinned
(with hashes where the ecosystem supports it) and be justified in the pull request (RNF-012).

## Proof-of-concept code

Proof-of-concept code is disposable (DEC-50). It never lives on `main` of a product repository
and is never imported by product code; designs are reused through ADRs, not code.

## Reporting security issues

Do not open public issues for vulnerabilities. Follow [`SECURITY.md`](SECURITY.md).
