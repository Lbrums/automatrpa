# Guides

Status: M8 (RNF-018). The usage documentation of AutomatRPA lives in the repository and is versioned
with each release. The pt-BR version of every guide is in [`docs/guias`](../guias/README.md) (RNF-017, DEC-157).

| Guide | For | File |
| --- | --- | --- |
| Installation with the setup program (the usual way) | whoever installs, upgrades or removes AutomatRPA | [`operations/installer.md`](../operations/installer.md) |
| Installation with the CLI | whoever installs the core and the agents by hand | [`operations/installation.md`](../operations/installation.md), [`operations/installation-security.md`](../operations/installation-security.md) |
| Code signing of the installers | maintainers | [`operations/code-signing.md`](../operations/code-signing.md) |
| Operation | operators and administrators | [`operation.md`](operation.md) |
| Backup and restore | administrators | [`operations/backup-restore.md`](../operations/backup-restore.md) |
| Flow development | flow developers | [`flow-development.md`](flow-development.md) |
| Step development | step developers | [`step-development.md`](step-development.md), [`sdk/python/README.md`](../../sdk/python/README.md) |
| API | integrators | [`api.md`](api.md), [`api-specification.md`](../architecture/api-specification.md), [`openapi.yaml`](../api/openapi.yaml) |
| Security and privacy (LGPD) | security and the data protection officer | [`security-privacy.md`](security-privacy.md) |
| Compatibility and versions | everyone | [`operations/compatibility.md`](../operations/compatibility.md) |
| Release files and their verification | maintainers and whoever receives a release | [`operations/release.md`](../operations/release.md) |
| Architecture decisions | contributors | [`adr/`](../adr/), [`decisions.md`](../decisions.md) |
| Contribution | contributors | [`CONTRIBUTING.md`](../../CONTRIBUTING.md) |

## Usage documentation by requirement

RNF-018 asks that each approved requirement have usage documentation in the traceability matrix. This
table is that link. It points to the guide sections; the Specification stays the source of the
requirements.

| Requirement | Usage documentation |
| --- | --- |
| RF-001 Declarative flows | [flow development](flow-development.md), sections 1 and 2 |
| RF-002 Flow control | [flow development](flow-development.md), section 1 (blocks) and 4 (versions) |
| RF-003 Error handling | [flow development](flow-development.md), section 1 (failures, `try`); [step development](step-development.md), section 2 |
| RF-004 Step contract | [step development](step-development.md), sections 1, 2 and 6 |
| RF-005 Python SDK | [step development](step-development.md), section 3; `sdk/python/README.md` |
| RF-007 Scheduling | [operation](operation.md), section 2 |
| RF-008 Queue, priority and concurrency | [operation](operation.md), sections 1 and 8 |
| RF-009 Recovery after a failure | [operation](operation.md), section 1 |
| RF-010 Data between steps | [flow development](flow-development.md), section 5; [security and privacy](security-privacy.md), sections 1 and 2 |
| RF-011 Credential vault | [step development](step-development.md), section 2; [operation](operation.md), section 7; [security and privacy](security-privacy.md), section 3 |
| RF-012 Agent | [operation](operation.md), section 5; [installation](../operations/installation.md), section 3 |
| RF-013 Browser automation | [step development](step-development.md), section 2 |
| RF-014 Standard step library | [step development](step-development.md), section 4; `sdk/python/README.md` |
| RF-015 Monitoring, history and notifications | [operation](operation.md), sections 1, 3 and 4 |
| RF-016 Web interface | [operation](operation.md), sections 1 to 4; [accessibility review](../quality/accessibility-review.md) |
| RF-017 HTTP API | [API](api.md) |
| RF-018 CLI | [operation](operation.md), sections 5 to 9; `automatrpa` with no arguments lists every command |
| RF-019 Users, roles and permissions | [API](api.md), sections 2 and 3; [security and privacy](security-privacy.md), section 4 |
| RF-020 Audit | [operation](operation.md), section 7; [security and privacy](security-privacy.md), sections 1 and 4 |
| RF-022 Business calendars | [operation](operation.md), section 2 |
| RF-023 State model | [operation](operation.md), section 1; [API](api.md), section 5 |
| RF-024 Library catalog | [operation](operation.md), section 6; [step development](step-development.md), section 4 |
| RF-025 Web IDE | [flow development](flow-development.md), section 3 |
| RF-026 Installation modes and environments | [installation](../operations/installation.md), section 2; [API](api.md), section 3 |
| RF-027 Promotion | [flow development](flow-development.md), section 4; [operation](operation.md), section 7 |
| RF-028 Persistent state | [flow development](flow-development.md), section 1 (`state`) |
| RF-029 Network egress control | [operation](operation.md), section 5; [step development](step-development.md), section 1 |
| RNF-001 Windows Server | [installation](../operations/installation.md); [compatibility](../operations/compatibility.md) |
| RNF-002 Authentication and TLS | [API](api.md), section 2; [security and privacy](security-privacy.md), section 6 |
| RNF-003 No secret in clear text | [security and privacy](security-privacy.md), section 3 |
| RNF-004 Isolated execution | [step development](step-development.md), section 1 |
| RNF-005 Durability | [operation](operation.md), section 1 |
| RNF-006 Structured logs and metrics | [operation](operation.md), section 4 |
| RNF-007 Times and time zones | [flow development](flow-development.md), section 1; [API](api.md), section 1 |
| RNF-008 Text encodings | [step development](step-development.md), section 5 |
| RNF-009 Automated tests | [test strategy](../quality/test-strategy.md) |
| RNF-010 Installer and update | [installer](../operations/installer.md), sections 1 to 11; [installation](../operations/installation.md), sections 1 to 6 |
| RNF-011 Versioning | [compatibility](../operations/compatibility.md); [API](api.md), section 1 |
| RNF-012 Supply chain | [release](../operations/release.md) |
| RNF-013 Accessibility | [accessibility review](../quality/accessibility-review.md) |
| RNF-014 Capacity | [operation](operation.md), section 8; [load test](../quality/load-test.md) |
| RNF-015 Backup and restore | [backup and restore](../operations/backup-restore.md) |
| RNF-016 Privacy (LGPD) | [security and privacy](security-privacy.md) |
| RNF-017 Internationalization | the interface ships pt-BR; every guide here has its pt-BR version in [`docs/guias`](../guias/README.md) (DEC-157) |
| RNF-018 Documentation as code | this page |
| RNF-019 Static analysis and formatting | `CONTRIBUTING.md`; [test strategy](../quality/test-strategy.md) |
| RNF-020 Modular architecture | [`architecture-v0.md`](../architecture/architecture-v0.md); `eng/modules.json` |
