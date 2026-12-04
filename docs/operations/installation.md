# Installing AutomatRPA 0.1 (M3 prototype)

Status: the commands the M3 demonstration test drives on clean Windows Server 2022 and 2025 CI runners
(`tests/AutomatRpa.Hosts.Tests/ServiceInstallerTests.cs`). It has not been run by a person outside the team
on a reference server; that acceptance is pending (see the M3 report). Windows Server 2019 is supported but
has no automated run (DEC-87). Security background and recovery custody: [installation-security.md](installation-security.md).

Since 1.1 the usual installation is the setup program `AutomatRPA-Setup-x64.exe`, which does every step below,
checks the server, and upgrades, repairs and removes AutomatRPA ([installer.md](installer.md)). This guide stays for an
installation by hand from `AutomatRPA-Portable-x64.zip` and for the commands the setup program runs.

Every command runs in an **elevated** PowerShell on the server. No password, passphrase or code is ever
given as an argument: the CLI asks for it without echo or reads it from the standard input.

## 1. Binaries

Copy the core, the agent and the CLI (with the `catalog` and `web` folders next to the core's executable)
under `C:\Program Files\AutomatRPA`. The installer refuses a binary in a folder that an account other than
SYSTEM, Administrators or TrustedInstaller can change (DEC-115).

## 2. The core

```powershell
automatrpa install core --binary "C:\Program Files\AutomatRPA\core\AutomatRpa.Core.Host.exe"
automatrpa setup --name "<installation name>" --mode production --admin <first administrator> `
  --tls-pfx <certificate.pfx> --recovery-key-out <new file>
```

- `install core` registers the service `AutomatRpaCore` under the virtual account
  `NT SERVICE\AutomatRpaCore`, gives its data folder (default `C:\ProgramData\AutomatRpa\core`) to
  SYSTEM, Administrators and that account only, opens TCP 8443 (API and web UI) and 7443 (agents) for the
  core's executable, creates the vault's protector key (a non-exportable CNG machine key named after the
  data folder, full control only for SYSTEM and the core's account, DEC-118) and starts it. Other ports:
  `--api-port`, `--agent-port`.
- `setup` asks for the administrator's password and the recovery passphrase. Move the recovery file off
  the server at once ([custody](installation-security.md#recovery-file-custody)).
- `--tls-self-signed <names>` instead of `--tls-pfx` is for evaluation only; the CLI then needs `--pin`.
- On start the core creates the folder `default` in each environment without one (DEC-117) and publishes
  the initial catalog of standard step types (DEC-116).
- `automatrpa admin status` shows the state and the TLS key fingerprint. The core logs to
  `logs\core.log` in its data folder.

## 3. An agent

On the core's server: `automatrpa agent enrollment-code --environment production`. On the agent's server:

```powershell
automatrpa install agent --binary "C:\Program Files\AutomatRPA\agent\AutomatRpa.Agent.exe" --slots 4 `
  --python "C:\Program Files\Python312\python.exe" --allow <address the steps may reach> ...
automatrpa agent enroll --core https://<core>:7443 --name <agent name>
```

- `install agent` registers `AutomatRpaAgent` under `NT SERVICE\AutomatRpaAgent` (not an administrator;
  only the two rights of ADR-006 rule 2), protects its state folder, creates the slot accounts
  (`arp-slot-1`… by default), lets them traverse the state and attempts folders, applies the slot egress
  rule with the `--allow` addresses (none: no destination, DEC-96), starts the service and hands each slot
  password to it (DEC-97).
- `agent enroll` reads the one-time code from the standard input and hands it to the agent service, which
  enrolls itself so that its key belongs to its account (DEC-115).
- The interpreter of `--python` and its packages must be readable by the slot accounts. Until the
  homologated catalog (M6), installing packages into it is the administrator's job (DEC-110); the web step
  type needs `playwright` with its Chromium inside the package (`PLAYWRIGHT_BROWSERS_PATH=0` when installing).
- `automatrpa slot status` shows the slots; the agent logs to `logs\agent.log` in its state folder and runs
  no attempt until it is enrolled and every slot has its password.
- The destinations the steps may reach are the environment's allowed list (RF-029, DEC-141), set by the
  Administrator with `PUT /api/v1/network-allowlist?environment=<name>` (`{"items": [{"host": "erp.example",
  "port": 443}]}`). The agent receives it from the core; on the agent's server an administrator then runs
  `automatrpa slot firewall show` to see it and `automatrpa slot firewall apply` to write it into the slot rule
  (host names are resolved at that moment: apply again when their addresses change). The agent starts an
  attempt only when the applied rule names the same list as the dispatch; the rule of `install agent --allow`
  names no list, so with `--allow` no attempt starts until the first `apply` (fail closed, DEC-96). With no
  `--allow` and an empty list, attempts start at once and reach nothing.
- Every connection the slot rule blocks is audited (CA-029.1, DEC-143): `install agent` and `slot firewall
  apply` turn on the failure audit of "Filtering Platform Connection", so Windows writes event 5157 to the
  Security log, and the agent's account joins Event Log Readers to read it. The core records
  `network.connection_blocked` once per destination of an attempt (at most 20). `slot firewall show` says
  whether the audit is on; if the agent cannot read the log, connections stay blocked and its log says why.

## 4. Use

```powershell
automatrpa login --server https://<core>:8443 --user <name>
automatrpa flow publish <file.flow.yaml> --folder <folder id>
automatrpa run trigger --flow <key> --param <name>=<value>
automatrpa run show <run id>
```

The folder ids come from `GET /api/v1/folders`; the web UI is at `https://<core>:8443/`.

## 5. Update

DEC-149 (RNF-010). Copy the new binaries next to the old ones, in a folder only administrators
can change, then:

```powershell
automatrpa update core --binary "C:\Program Files\AutomatRPA\core-0.6\AutomatRpa.Core.Host.exe" `
  --backup-out D:\backups\before-0.6.zip
automatrpa update agent --binary "C:\Program Files\AutomatRPA\agent-0.6\AutomatRpa.Agent.exe"
```

- `update core` makes a [backup](backup-restore.md) first. Without it, nothing changes. It then stops the
  service, points it at the new binary with the same arguments and account, moves the inbound rule to the
  new binary with the same ports, and starts it. The new core migrates its databases on start, forward only.
  An older core refuses a database migrated by a newer one. To go back:
  1. `automatrpa maintenance on` restarts the new core in maintenance mode (DEC-159,
     [restore](backup-restore.md#2-restore));
  2. restore the backup with `--replace`;
  3. run `automatrpa install core` again with the previous binary and the same `--data` and ports. It
     keeps the vault key and starts the service, which applies the restore before it opens anything.
- Runs in progress go on across the core's restart: the agents keep their attempts and their results.
- `update agent` drains the agent first (`--drain-wait-min`, 60 by default). New dispatches are refused and
  wait in the queue without using a try, while the attempts in flight finish and reach the core. If time
  runs out, the drain ends and nothing changes. Then the service restarts on the new binary and takes work
  again.
- `automatrpa agent drain start | stop | status` runs the same drain by hand, for maintenance of the agent's
  server.
- The Linux test is `RNF_010_an_update_with_runs_in_progress_ends_without_loss_or_duplication`; the run on Windows
  Servers is in [`windows-validation.md`](../quality/windows-validation.md).

## 6. Removal

`automatrpa uninstall agent [--remove-slots --slots <n>]` and `automatrpa uninstall core` stop and delete the
services, their firewall rules and the rights of their accounts. The data and state folders stay, and so
does the vault's protector key: the vault cannot be opened without it.
