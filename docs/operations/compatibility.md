# Compatibility policy

Status: published policy for M3 (RNF-011, DEC-45, DEC-46, DEC-88, DEC-89).
This policy does not declare an M3 release or extend the platforms validated by M2.

## Supported platforms

The v1 product targets on-premises Windows Server 2019, 2022 and 2025. Each leaves support with
Microsoft's support end date (DEC-45). Windows Server 2022 and 2025 are the authoritative CI targets.
Windows Server 2019 has no automated CI; the maintainers accepted that risk in DEC-87. Linux is a development
platform and provides no assurance about Windows isolation, services, firewall, CNG, DPAPI or named pipes.

## Product versions

The 0.x milestones are prereleases without a compatibility guarantee (DEC-46). The planned 0.1 through
0.5 releases correspond to M3 through M7; M8 is a v1 candidate. A planned version is not a published tag.

From 1.0, keep compatibility for the preceding two minor versions for at least six months (DEC-46).
Publish deprecations and migration instructions before removing a supported contract. Record the affected
versions and the earliest removal date in release notes. Test a deprecated route through CA-017.5.
Do not promise backward database migrations: upgrades migrate forward after a backup (RNF-010).

## Public contracts

The public HTTP API uses `/api/v1`; its machine-readable source is [OpenAPI](../api/openapi.yaml).
The web UI, CLI and integrations use that API (RF-017). Version the agent protocol separately as
`automatrpa.agent.v1` and the local administrative protocol as `automatrpa.admin.v1`. Within a protocol
version, preserve published field numbers, types and enum values. Never reuse a removed field number.
Pin every compatible addition in the protocol surface tests. Use a new protocol package for an
incompatible change. An agent below the configured minimum version is refused (CA-012.2, DEC-92).

Flow, step-type, typed-value and step-protocol schemas have their own versioned identifiers under
`schemas/`. Keep validators and diagnostics shared by the CLI, core and IDE (ADR-005, ADR-011).
Step types are immutable versions: changing code or a manifest produces another version and content hash.
Explicitly document changes to error codes and audit actions with the route that introduces them.

## Release evidence

Each milestone report records the tested OS versions, contract changes, migrations, measured coverage,
CI run URLs, known risks and human validation still pending. Never infer Windows results from Linux tests.
