# Windows validation on Azure VMs (M8)

Status: in progress, 29/11/2026 (DEC-152 item 3, DEC-154). This page records what ran on real Windows Servers on
Azure, what it showed and what did not run. It is updated as each scenario runs; a scenario not listed as run has
not run.

## 1. Environment

All the machines are test machines in the resource group `rg-automatrpa-test` (region North Central US), in one
virtual network with no public address, reached only through Azure Run Command. They are deleted after the run.

| Machine | Role | Image | Address |
| --- | --- | --- | --- |
| `arp-dc` | domain controller of the test domain `arp.test`, DNS, enterprise root CA "ARP Test Root CA" (LDAPS) | Windows Server 2022 Datacenter: Azure Edition | 10.42.1.10 |
| `arp-a` | core and agent, installation A | Windows Server 2022 Datacenter: Azure Edition (10.0.20348), vTPM | 10.42.1.11 |
| `arp-b` | core and agent, installation B (restore target, SQL Server) | Windows Server 2025 Datacenter (10.0.26100), vTPM | 10.42.1.12 |

The Azure Edition images are not the same product as Windows Server 2022 Datacenter on premises (they add hotpatch
and Azure-only features); the 2022 results are from that edition. Windows Server 2019 did not run (DEC-87).

The release files of each run are built by `.github/workflows/windows-validation.yml` from a commit on `main` and
placed in a private blob container that the VMs read with their own managed identities. The scenario scripts are in
`eng/windows-validation/`. Every password, the recovery passphrase and the PFX password are generated inside the
VMs, given to the CLI on its standard input and kept only in the private container; none was printed.

## 2. Scenarios

| # | Scenario | Requirement | Result |
| --- | --- | --- | --- |
| W-1 | Domain `arp.test`, enterprise CA, LDAPS on 636 (TLS 1.3), groups "ARP Operators" with the nested "ARP Night Shift", users `arp-alice` (in the nested group) and `arp-bob` | RF-019, DEC-137 | prepared |
| W-2 | .NET 10 runtime and ASP.NET Core 10.0.15, Python 3.12.10 on A and B; TPM present and ready on both | RNF-001 | prepared |
| W-3 | Installation of the release files on A: core service, setup, agent with two slots enrolled | RNF-010, RF-012 | not run yet |
| W-4 | Login of a directory person through a nested group, refused login, role from the group | RF-019, CA-019.8, DEC-137 | not run yet |
| W-5 | Backup on A, restore on B (maintenance mode, recovery key, TLS certificate, new promotion key, agent enrolled again) | RNF-015, CA-018.4 | not run yet |
| W-6 | Update of the core and the agent to a newer version, with the rollback path | RNF-010, DEC-149 | not run yet |
| W-7 | Promotion key in the TPM (`promotion key create --provider tpm`) | ADR-010, RF-027 | not run yet |
| W-8 | SQL Server over TLS through `std.sql.sqlserver` | RF-014 | not run yet |

## 3. Findings

| # | Finding | Fix |
| --- | --- | --- |
| V-1 | Found while preparing W-5, by reading the code, before any run: the documented restore started the core by hand in maintenance mode, but on Windows the CLI talks only to the core service's own process (ADR-013 rule 5), so it could never reach that core: the restore of section 2 of the backup guide could not be done on Windows | `automatrpa maintenance on` and `off` restart the core service with or without `--maintenance` (DEC-159); the guides use it |
| V-2 | Found while preparing W-8, by reading the code, before any run: no route or command let an administrator list the flows that may receive a secret. The vault checks that list at every delivery (CA-011.3), so outside development no step with a credential could ever receive it; only the tests filled the list | `PUT /secrets/{secretId}/flows`, served as the API specification lists it (section 4.6), audited for each flow added or taken off |
