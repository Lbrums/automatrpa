# Governance

This document describes how AutomatRPA is run and how decisions are made. It follows the
decisions recorded in [`docs/decisions.md`](docs/decisions.md), mainly DEC-17 and DEC-18
(ADR-001).

## Model

AutomatRPA is governed by its **founding maintainers** (DEC-18). The project has no sponsor
and no foundation; the maintainers are responsible for its direction, its releases and its
trademark. The model will be revisited when the project has regular outside contributors.

## Roles

| Role | Who | Can |
| --- | --- | --- |
| User | Anyone who installs or uses AutomatRPA | Open issues and discussions, report vulnerabilities privately ([`SECURITY.md`](SECURITY.md)) |
| Contributor | Anyone who has a pull request merged | Everything a user can, plus propose changes by pull request ([`CONTRIBUTING.md`](CONTRIBUTING.md)) |
| Maintainer | The founding maintainers, listed below | Review and merge pull requests, approve requirement and decision changes, accept ADRs, publish releases, enforce the [Code of Conduct](CODE_OF_CONDUCT.md) |

### Maintainers

| Name | GitHub |
| --- | --- |
| Luciano Brum Silva | [@Lbrums](https://github.com/Lbrums) |

A contributor becomes a maintainer by invitation of the existing maintainers, after a record of
sustained, high-quality contributions and reviews. A maintainer may step down at any time;
a maintainer inactive for twelve months may be moved to an emeritus list by the others.

## Decisions

- **Day-to-day changes** (fixes, documentation, implementation of approved requirements) are
  decided in the pull request: CI must pass and a maintainer must approve.
- **Requirements, decisions and ADRs** change only with maintainer approval. The proposal is
  made in an issue or in a pull request that changes the single source of truth; once approved,
  it is recorded as a `DEC-nn` entry, or as an ADR moving to "Accepted", in
  [`docs/decisions.md`](docs/decisions.md). Decisions are never deleted; they are superseded.
- **Consensus first.** Maintainers seek consensus. When there is more than one maintainer and
  consensus is not reached, the decision is taken by a simple majority of the maintainers; on a
  tie, the proposal is not accepted and the current state stays.
- **Delegation.** Maintainers may delegate a defined set of decisions (for example, the
  remaining questions of a proof of concept) to a contributor or to an AI agent working under
  their supervision. The delegation and its scope are recorded in the decision log, and the
  results are reviewed in a pull request before merging.

## Contributions produced with AI

AI agents are part of the development team (constraint C-04). Their work is subject to the same
rules as any contribution, plus the AI usage policy in [`CONTRIBUTING.md`](CONTRIBUTING.md):
a human maintainer reviews and approves every merge, and remains accountable for it (R-03).

## Releases

Maintainers publish releases. Before 1.0 there is no compatibility guarantee; from 1.0 on,
deprecations follow the policy in DEC-46 (two minor versions and six months).

## Trademark and commercial activity

The code is licensed under Apache-2.0 ([`LICENSE`](LICENSE)); anyone may use it, offer support
or build services on it. The name **AutomatRPA** and its logos are reserved by the maintainers
(DEC-18, DEC-72): forks and derived products must not present themselves as AutomatRPA or as
endorsed by the project. The maintainers may offer paid support, consulting and certification;
these are separate from the project and give no special rights over its decisions.

## Code of Conduct

Everyone taking part in the project follows the [Code of Conduct](CODE_OF_CONDUCT.md).
Maintainers enforce it.

## Changes to this document

Changes to this document follow the process for decisions above and require the approval of
all active maintainers.
