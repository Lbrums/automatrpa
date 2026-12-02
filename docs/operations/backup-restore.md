# Backup and restore

Status: M8, DEC-145 and DEC-159. These commands run in the Linux tests
(`tests/AutomatRpa.Hosts.Tests/BackupRestoreTests.cs`, CA-018.4), which the Windows runners skip. The run on
Windows Servers, with the service, the named pipe and the CNG protector key, is recorded in
[`windows-validation.md`](../quality/windows-validation.md). Requirements: RF-018, RNF-015 and CA-018.4, under ADR-012 (decision 6) and
ADR-013 (rule 7).

Every command runs in an **elevated** PowerShell on the core's server. The recovery passphrase is never
an argument: the CLI asks for it without echo, or reads it from the standard input.

## 1. What a backup holds

`automatrpa backup create` asks the running core for one ZIP file. The core may be operating or in
maintenance mode. The ZIP holds these items, in this order:

- `platform.db`, copied first with SQLite's online backup. Everything it references already exists in
  the stores copied after it (Data model, section 8.3).
- `vault.db`. Its values stay encrypted (ADR-012).
- `runs/`: the store of each run, its `run.db` also through the online backup, and its files.
- `blobs/`: the step type files and the catalog packages.
- `manifest.json`: every file with its size and SHA-256, the schema version, the installation, and the
  vault's recovery copy of its active master key.
- `manifest.seal`: an HMAC-SHA256 of the manifest. Its key is derived from the master key, so a changed
  file or manifest is refused before anything is restored.

A backup **does not** hold these items, because they belong to the server:

- the TLS certificate (`tls/`);
- the vault's protector key and the promotion signing key, which are non-exportable machine keys;
- the logs, and the work folders `uploads/` and `restore/`.

The backup is an exclusive command, so no master key rotation happens while it runs. It takes the disk
space of the data folder's items twice while it runs: a work copy in the data folder, and the file the
CLI writes.

```powershell
automatrpa backup create --out D:\backups\automatrpa-2026-11-29.zip
```

The file must be new. The CLI checks the received bytes against the size and SHA-256 that the core
reports, and deletes the file if they differ.

**Protect the file.** It holds the run data and the installation's records as they are. Only the vault's
values are encrypted. Keep it in protected storage, and away from the recovery key file and its
passphrase ([custody](installation-security.md#recovery-file-custody)). Without both, the backup is
useless.

## 2. Restore

A restore runs only while the core is in maintenance mode (ADR-013, rule 7), and it takes two starts.

1. Put the core in maintenance mode: `automatrpa maintenance on` restarts the core service with `--maintenance`
   (DEC-159). The CLI talks only to the service's own process (ADR-013 rule 5), so a core started by hand cannot
   take the restore on Windows.
2. Restore the file. On a server that already has an installation set up, add `--replace`; without
   it, nothing replaces an installation.

   ```powershell
   automatrpa backup restore --from D:\backups\automatrpa-2026-11-29.zip --recovery-key E:\recovery.key
   ```

   - The CLI opens the recovery key with the passphrase, and recovers the master key from the copy in the
     manifest.
   - The CLI sends the master key to the core in a secret field. The passphrase never leaves the CLI.
   - The core checks the seal, every file, the paths, and the schema version. A backup made by a newer
     core is refused.
   - The core stages the files under `restore\`, wraps the master key for this server's protector key,
     and retires the old server's protectors.
3. `automatrpa maintenance off` restarts the core service in normal operation. Before it opens anything, it
   moves the staged files into the data folder, one item at a time. If a start stops halfway, the next start finishes the move. A restore that
   was not staged whole is dropped. The restored audit trail records the restore (`admin.restore_backup`,
   stage `applied`).

On **another server**, three steps remain after the restore:

- **TLS certificate.** Set it once the restore is applied: `automatrpa tls set-certificate --tls-pfx <file>`, then
  restart the core (`automatrpa maintenance off` again). Until then, the core does not start operating: only the
  local administration channel answers, so that the certificate can be set (finding V-6 of the Windows validation).
- **Promotion key.** Create a new one (`automatrpa promotion key create`). Then pin it again in each
  production that imports from this installation (ADR-010).
- **Agents.** Enroll them again (DEC-94). They pin the old server's TLS key.

Runs that were alive when the backup was made become
`interrupted` when the core reconciles with the agents (RF-009).

## 3. RPO and RTO

Each company chooses its RPO and RTO (RNF-015). This is how to meet them:

- **RPO** is the time between two backups. Schedule `automatrpa backup create` with the Windows Task
  Scheduler, under an administrator account, at the chosen interval. Copy each file off the server.
  - Runs started after the last backup are lost.
  - A secret created or replaced after it has to be entered again.
- **RTO** is the time to:
  - install the binaries (`automatrpa install core`, which creates the protector key);
  - start the core in maintenance mode;
  - restore the file and set the certificate;
  - enroll the agents.

  The checks and the staging read the file twice. Measure the restore of a backup of your size on a test
  server, and keep that time in the runbook.
- Test a restore on a separate server on a schedule. The recovery key and its passphrase are needed
  every time.

## 4. Limits of what was validated

- **Linux tests.** The backup, the restore onto a clean data folder, and the restore over the same
  installation with `--replace` run in the tests (CA-018.4). The same tests also cover:
  - a wrong passphrase or another installation's recovery key;
  - a changed file, a changed manifest, or an extra file;
  - a restore outside maintenance mode;
  - a restore that stopped halfway.
- **Windows.** The tests use the Linux development transport of the administration channel. The restore between
  two Windows Servers, with the named pipe and the CNG protector key, is in
  [`windows-validation.md`](../quality/windows-validation.md), with what ran and what did not.
