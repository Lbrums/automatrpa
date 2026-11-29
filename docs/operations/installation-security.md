# Installation security and recovery custody

Status: the security rules behind the M3 installer (RNF-010, RNF-018, ADR-006, ADR-012, ADR-013,
DEC-115). The commands are in [installation.md](installation.md); the M3 demonstration runs them on clean
Windows Server 2022 and 2025 CI runners. An installation by a person outside the team on a reference server
is still pending.

## Minimum installation sequence

1. Use a clean supported Windows Server and a dedicated core service identity. Keep the agent service
   identity out of Administrators (RF-012). Separate service identities from per-slot batch-logon accounts.
2. Restrict product binaries to administrator writes. Restrict core data, TLS storage and vault to the core
   identity and SYSTEM. Restrict agent state to its service identity and SYSTEM. Apply the attempt ACLs and
   Low integrity labels through the product's Windows isolation module, not inherited broad write access.
3. Configure the core once through the elevated local CLI: installation name, mode, first administrator,
   TLS certificate and recovery-file destination. Passwords and the recovery passphrase enter through hidden
   input or stdin, never arguments, environment variables or a transcript. Keep the core running as its
   final identity so that user-scope DPAPI protects the TLS key for that identity (DEC-102 provisória).
4. Verify the encrypted recovery file was received and move it off the server using the custody procedure
   below. Do not proceed with secrets while recovery custody is uncertain. A lost recovery file cannot be
   reconstructed from the public recovery key in the vault.
5. Enroll each agent with a single-use enrollment code issued locally by the core. Transfer it through a
   protected channel; the embedded SHA-256 key fingerprint pins the core (DEC-94). Never publish it in logs.
6. Provision the slot batch-logon rights, attempt directories and egress rule as an elevated administrator.
   Use the agent's local password-rotation channel for DPAPI storage (DEC-97). The service remains
   unprivileged. Verify that removing or disabling the slot egress rule makes the agent refuse dispatches
   (DEC-96, DEC-98); the complete destination-list comparison is an M7 delivery.
7. Until M6, select the managed Python interpreter with `--python`; the agent runs it with `-I`
   (DEC-110 provisória). Do not install packages from running steps.
8. Before declaring the installation usable, run the M3 browser, API and data demonstrations, verify
   per-environment permissions, audit records and events within five seconds, then restart both services.
   Verify maintenance mode returns HTTP 503 and dispatches nothing. These are pending M3 acceptance checks.

## Server hardening

Use TLS 1.2 or newer, organization-approved DNS names and a certificate trusted by clients. The optional
self-signed setup certificate is ECDSA P-256 with a 397-day validity; organize renewal before expiry.
Restrict inbound access to necessary API clients and agent hosts; the agent channel defaults to port 7443.
Do not expose the local administration pipe remotely. Keep Windows, .NET, Python and catalog browser
versions under the organization's patch process. Disable unnecessary interactive and remote logon for
service and slot identities. Keep clock synchronization active. Keep secrets out of crash dumps and
support bundles, and restrict access to diagnostic files. Logs and output from steps are untrusted data.

The TLS key's user-scope DPAPI protection is a provisional choice, distinct from the vault's non-exportable
CNG protector (DEC-102, ADR-012). A server administrator can assume a service identity (T-14). Changing
that identity or moving the data folder alone is not a supported TLS-key migration. The host and setup now use `ICoreCertificateStore`, so a future machine CNG provider can replace storage
without changing their consumers. The actual CNG provider and a tested migration remain future work;
do not claim that migration exists.

## Recovery-file custody

Setup exports the private recovery key once as encrypted PKCS#8: RSA-3072, PBKDF2-HMAC-SHA256 with
600,000 iterations, and a passphrase of at least 16 characters distinct from the administrator password
(ADR-012). Keep the encrypted file offline, under access control, with an independently held passphrase.
Record the custodian, installation identity and backup date without recording the passphrase. Keep a
second controlled offline copy under the organization's recovery policy. Do not leave the sole copy on
the core server, in its data folder, a repository, CI artifact or log.

Test recovery against a separate clean server before operational reliance. A vault unit-test round trip
is not evidence of an installation restored on a clean Windows Server. Full backup, restoration and
upgrade procedures, including drainage and a pre-migration backup, are M8 deliveries. If a recovery file
or its passphrase is lost, preserve the working installation and escalate to its custodian; do not
reinitialize the vault or replace the setup as a recovery shortcut.

## Request limits and disk quotas

Provisional DEC-147 (RF-010, RF-017, P-05, T-10). The defaults protect the core and the agents. A value of 0
turns a limit off.

| Limit | Default | Where it is set |
| --- | --- | --- |
| Logins per minute and address (`POST /session`, `POST /tokens`) | 5 | core: `--login-requests-per-minute` |
| Authenticated requests per minute and identity | 120 | core: `--api-requests-per-minute` |
| Files of one run in the data folder | 10 GiB | core: `--run-disk-quota-gib` |
| Attempt directory | 4 GiB | agent: `--attempt-disk-quota-mib` |
| Work folders of all the agent's attempts | 50 GiB | agent: `--disk-quota-gib` |
| Free space the agent keeps on its volume | 2 GiB | agent: `--min-free-gib` |

- A refused request gets 429 `rate.limited` with `Retry-After`. The first refusal of each address or identity
  in each minute is audited as `rate.denied`. A restart of the core starts new windows.
- An attempt over its quota fails as `permanent`.
- An agent over its quota refuses each dispatch, and the core gives it no step for 30 seconds. The step
  waits in the queue without using a try.
