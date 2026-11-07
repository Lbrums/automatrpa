# AutomatRPA

AutomatRPA is an open-source enterprise process automation platform, built from scratch.
Developers write automations as code: a declarative **flow** made of **steps**.
The platform orchestrates, schedules, queues and executes steps in isolated processes,
and lets teams monitor them through a local web UI.

v1 targets on-premises Windows Server 2019, 2022 and 2025, one organization per installation,
with web UI automation (headless), API/integration and data processing steps.

## Project status

**Milestone M0 (code and CI foundation).**
Discovery, requirements, architecture decisions (ADR-001 to ADR-013), data model, API, test strategy and the
delivery plan are complete (see [`docs/plan/delivery-plan.md`](docs/plan/delivery-plan.md)).
The disposable proofs of concept (PoC-01 to PoC-09) never become product code.

## Governance

See [`GOVERNANCE.md`](GOVERNANCE.md). Everyone taking part follows the
[Code of Conduct](CODE_OF_CONDUCT.md).

## Documentation

All design documents live in [`docs/`](docs/README.md), which is the single source of truth for
requirements, decisions and architecture. Start with [`docs/README.md`](docs/README.md).
The design documents are currently written in Brazilian Portuguese; code and code-level
documentation are in English.

## Contributing

See [`CONTRIBUTING.md`](CONTRIBUTING.md). Every commit needs a DCO sign-off (`git commit -s`).
To report a vulnerability, follow [`SECURITY.md`](SECURITY.md); do not open a public issue.

## License

Licensed under the [Apache License, Version 2.0](LICENSE). See [`NOTICE`](NOTICE).
