# Windows validation on Azure VMs (M8)

Status: in progress, 02/12/2026 (DEC-152 item 3, DEC-154). This page records what ran on real Windows Servers on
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
| W-3 | Installation of the release files on A: core service, setup, agent with two slots enrolled | RNF-010, RF-012 | passed on A, 02/12/2026, build 0.9.0-validation.1: files checked against `SHA256SUMS`, core service set up (production), vault open, agent with two slots enrolled, both services running. The certificate was the core's self-signed one (`--tls-self-signed`), not the PFX of the test CA: see V-3 |
| W-4 | Login of a directory person through a nested group, refused login, role from the group | RF-019, CA-019.8, DEC-137 | passed on A, 02/12/2026: directory on `arp-dc.arp.test:636` (LDAPS); role granted to the group's SID (201); `arp-alice` logs in (200) with the operator role through the nested group, `GET /runs` 200 and `GET /users` 403; `arp-bob` logs in (200) with no role and gets 403; a wrong password gets 401 |
| W-5 | Backup on A, restore on B (maintenance mode, recovery key, TLS certificate, new promotion key, agent enrolled again) | RNF-015, CA-018.4 | passed with a workaround, 02/12/2026: backup on A (30 files, 134 056 bytes, under 1 s); on B (Windows Server 2025) the restore is refused outside maintenance mode and with a wrong passphrase, then applied; after the restore, the core stopped instead of waiting for the TLS certificate (V-6, fixed): `maintenance on` again, certificate (self-signed, V-3), `maintenance off`, 9 s to operation. On B the administrator of A, a local user created on A before the backup and `arp-alice` (directory, operator role) log in (200); master key rotated; agent enrolled again, two slots ok; `GET /health` 200 |
| W-6 | Update of the core and the agent to a newer version, with the rollback path | RNF-010, DEC-149 | passed on A, 02/12/2026: `update core` (with its backup) and `update agent` from 0.9.0-validation.1 to 0.9.0-validation.2, admin status, slots ok, login 200, `GET /health` 200; then the way back: `maintenance on`, `backup restore --replace` of the update's backup, the previous core binary installed again, login 200, `GET /health` 200, the agent back to the previous binary after draining, slots ok |
| W-7 | Promotion key in the TPM (`promotion key create --provider tpm`) | ADR-010, RF-027 | passed on B (Windows Server 2025, vTPM), 02/12/2026: `promotion key create --provider tpm` made an active key in the TPM, `promotion key export` wrote its public key and fingerprint |
| W-8 | SQL Server over TLS through `std.sql.sqlserver` | RF-014, CA-011.3, RF-029 | passed on A (Windows Server 2022), 02/12/2026, after V-7: SQL Server 2025 Express with a certificate of the test CA and encryption forced; a login checked with certificate validation reads over "TCP, encrypted: TRUE"; the drivers (python-tds, pyOpenSSL, cryptography, cffi, pycparser, typing-extensions) cataloged as wheels for CPython 3.12 on Windows x64; installation in mixed mode, a developer in the development environment, the agent enrolled there, the slot rule allowing only the server on 1433; a run of a flow not authorized for the secret fails (CA-011.3), the same run after `PUT /secrets/{secretId}/flows` succeeds. On B (Windows Server 2025) the same scenario reached SQL Server over TLS but the authorized run failed on V-7; its catalog keeps those wheels (a cataloged version never changes) |

## 3. Findings

| # | Finding | Fix |
| --- | --- | --- |
| V-1 | Found while preparing W-5, by reading the code, before any run: the documented restore started the core by hand in maintenance mode, but on Windows the CLI talks only to the core service's own process (ADR-013 rule 5), so it could never reach that core: the restore of section 2 of the backup guide could not be done on Windows | `automatrpa maintenance on` and `off` restart the core service with or without `--maintenance` (DEC-159); the guides use it |
| V-2 | Found while preparing W-8, by reading the code, before any run: no route or command let an administrator list the flows that may receive a secret. The vault checks that list at every delivery (CA-011.3), so outside development no step with a credential could ever receive it; only the tests filled the list | `PUT /secrets/{secretId}/flows`, served as the API specification lists it (section 4.6), audited for each flow added or taken off |
| V-3 | W-3 on A and W-5 on B: `setup --tls-pfx` and `tls set-certificate --tls-pfx` refused a PFX of the test CA that opens with its password (checked as SYSTEM with .NET Framework on the same machine), with the message "not a PKCS#12 file that opens with this password", on Windows Server 2022 and 2025. The cause is not known yet | open: the message now carries the system's reason and HRESULT, so the next build on these servers shows it; the runs used the core's self-signed certificate (`--tls-self-signed`) meanwhile |
| V-4 | Every scenario script: in `Install-ReleaseFiles` the local variable `$drop` was the same variable as the container address `$Drop` (PowerShell names ignore case), so the release files were read from a wrong address | the local variable is `$files` |
| V-5 | `windows-validation.yml` and `release-public-key.yml`: Entra refused GitHub's token (AADSTS700213) after GitHub moved to subjects with the owner's and repository's ids (`repo:Lbrums@<id>/automatrpa@<id>:ref:refs/heads/main`); `tag.yml` cannot create tags on commits whose workflow files differ from `main`'s, since its token has no `workflows` permission | a federated credential for the new subject; `eng/azure_oidc.py` names Entra's reason when it refuses; the tags v0.4.0 and v0.5.0 are pushed by a maintainer |
| V-6 | W-5 on B: after `backup restore` on another server, `maintenance off` applied the backup and the core service stopped ("the core has no TLS certificate"), so the CLI's own next step, `tls set-certificate`, could not reach it | a set-up installation with no TLS certificate keeps only the local administration channel open, as one not set up does; covered by `CA_018_4_a_restore_applied_by_a_normal_start_on_another_server_waits_for_its_tls_certificate` |
| V-7 | W-8 on B: `catalog add --index` took the first wheel of each file list, built for another interpreter than the agents' CPython 3.12 on Windows x64, and the core approved it; the step then failed to open TLS to the database (the driver found no usable pyOpenSSL) | `WheelTags` (RF-024, DEC-128): the CLI picks the wheel that fits every cataloged CPython on Windows x64, preferring an interpreter build, then the stable ABI, then a pure wheel; the core refuses a wheel that does not fit; covered by `WheelTagsTests` and `RF_024_a_wheel_built_for_another_interpreter_than_the_agents_is_refused` |
| V-8 | W-9 on A: the Chromium headless shell archive made with Windows PowerShell 5.1's `Compress-Archive` has backslashes in its entry names. `catalog add-browser` cataloged it, but every agent refused to expand it, and each dispatch of the step was refused with only "the step process could not start": the step stayed pending, with no log on either side | the core refuses, when cataloging, an interpreter or browser archive with an entry the agents refuse (`StepTypeContent.PathProblem`), or one that is not a ZIP; covered by `RF_024_an_interpreter_or_browser_archive_with_an_entry_the_agents_refuse_is_refused_when_cataloged` |
| V-9 | W-9 on A: a step written with the SDK, as the step development guide shows, failed on the agent with `ModuleNotFoundError: No module named 'automatrpa'`: the agent installs no SDK, and `-I` keeps the entry file's folder off the import path, so a step could not import the SDK or its own modules. The standard steps worked only because each carries the SDK under `sdk/` and adds it to the path itself | DEC-160: the agent starts every Python step through its bootstrap, which puts the entry file's folder on the path after the standard library; `python -m automatrpa publish` sends the folder with the SDK next to the step's files; covered by `DEC_160_a_python_step_imports_its_own_modules_and_never_shadows_the_standard_library` and the SDK's `test_local.py` |

The scripts' listing of the audit trail answered 403 to the installation's administrator: expected, since
`audit.read` belongs to the auditor role only (segregation of duties), not a finding.

Notes from W-8, not findings: in production the administrator role neither writes nor runs flows (they arrive by promotion), so the scenario switched the installation to mixed mode and used a developer in the development environment, as the role matrix asks. The SQL setup connects over shared memory with the machine's administrators, and the encryption check reads `sys.dm_exec_connections` from that connection, since the read-only login has no `VIEW SERVER PERFORMANCE STATE`.

Proposal, not implemented (pending a maintainer's decision): when an agent refuses a dispatch because the step could not start, the reason (for example the archive it could not expand, V-8) is neither logged nor kept: the core records only `dispatch_refused` and dispatches the step again without end. Logging the agent's reason and failing the step after a bounded number of such refusals would make the cause visible.

Proposal, not implemented (pending a maintainer's decision): the public API does not serve an attempt's error message (the attempts' `attempt_errors` stay in the run's own database), and the failed step's log was empty, so on B the cause of V-7 was found only by running the driver by hand on the server. Exposing the error category and message of an attempt to whoever may read the run would shorten such diagnoses.
