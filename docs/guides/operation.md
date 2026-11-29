# Operation guide

Status: M8 (RNF-018). This guide covers running an installation from day to day. Related pages:

- Installation: [`installation.md`](../operations/installation.md) and
  [`installation-security.md`](../operations/installation-security.md).
- Backup and restore: [`backup-restore.md`](../operations/backup-restore.md).
- Release files: [`release.md`](../operations/release.md).

The commands under `automatrpa` with no `login` run on the core's or the agent's server, in an elevated
terminal, over the local administration channel (ADR-013). Every call on that channel is audited with the
Windows user.

## 1. Runs and the queue (RF-008, RF-009, RF-015)

The **Execuções** screen shows the queue and the history, with filters by flow, folder, state, origin,
period and environment. It updates within seconds (ADR-009).

- A run's detail shows its step runs, attempts, logs, outputs and artifacts. Logs and outputs come from
  step code and are shown as text.
- An operator can cancel a queued or running run, and resume a failed one where the flow allows it, through
  the API (`POST /runs/{runId}/cancel` and `/resume`).
- A step that loses its agent goes back to the queue under the protocol's rules (lease 7 s, lost 10 s).
  A result is accepted only from the attempt that owns the step (AP-05).

From the CLI, after `automatrpa login`:

- `automatrpa run list --state running,queued`
- `automatrpa run show <run id>`

## 2. Schedules and business calendars (RF-007, RF-022)

- The **Agendas** screen creates schedules with a named time zone and shows the next firings before
  saving.
- The **Calendários** screen keeps holidays, which can be imported from a CSV file.
- A schedule's overlap policy decides what happens when the previous run has not ended.

## 3. Notifications (RF-015)

- The administrator sets the SMTP server (TLS only) for the installation.
- Each flow has a list of people who receive mail on failure (the flow's **Notificações**).
- A message holds the flow, the run, the step and a link to the run, never the outputs (CA-015.5).

## 4. Health and metrics (RF-016, RNF-006)

- The **Saúde** screen shows the agents of each environment, the queue and the metrics (`GET /health`,
  `GET /metrics`).
- `GET /health/live` answers without a credential, for a load balancer or a monitor.
- The core's and the agent's logs are structured, with run, step and attempt ids. Send the
  `X-Correlation-Id` of an API answer when you report a problem.

## 5. Agents and slots (RF-012, RF-029)

| Task | Command |
| --- | --- |
| Enroll a new agent | On the core's server, `automatrpa agent enrollment-code --environment <name>`. On the agent's server, `automatrpa agent enroll --core <https://host:port> --name <name>`, with the code on the standard input |
| Remove an agent | `automatrpa agent revoke <agent id>` (core's server) |
| See the slots | `automatrpa slot status` (agent's server) |
| Rotate a slot password | `automatrpa slot rotate-password <slot>` (agent's server) |
| See or apply the network rule | `automatrpa slot firewall show`, then `apply` after the environment's allowed destinations change, or when their addresses do |
| Drain before maintenance | `automatrpa agent drain start --wait-min 60`, `status` and `stop` |

## 6. Library catalog (RF-024)

On the core's server:

- `automatrpa catalog list`;
- `automatrpa catalog add <file.whl>...` or `add --index <url> <name>==<version>...`, which adds the
  library with every dependency it needs;
- `add-interpreter` and `add-browser`;
- `remove`;
- `vulnerabilities import <advisory file>`.

Each catalog item lists its known vulnerabilities, imported from the advisory files.

## 7. Security tasks (RF-011, RF-018, RF-020)

| Task | Command or screen |
| --- | --- |
| Rotate the vault's master key | `automatrpa vault rotate-master-key`, with no downtime (ADR-012) |
| Replace the TLS certificate | `automatrpa tls set-certificate --tls-pfx <file>` |
| Set the audit retention | `automatrpa audit retention --days <30 or more>` or `--keep-all` (the default) |
| Export the audit trail | `GET /audit/events/export` (NDJSON with the hash chain), with `audit.read` |
| Directory (Active Directory over LDAPS) | `automatrpa directory set`, `show` and `clear` |
| Promotion between installations | `automatrpa promotion key create`, `key export`, and `origin add` / `list` / `remove-key` (ADR-010) |
| Self-approval in mixed mode | `automatrpa promotion self-approval --refuse` (recommended) or `--allow` |

## 8. Capacity, disk and limits (RNF-014, RF-010, RF-017)

- The default global limit is 1.25 runs per vCPU, up to 20 (DEC-70). `automatrpa install core --run-limit <n>`
  sets another limit (DEC-151). The [load test](../quality/load-test.md) gives the measurements.
- Each run has a disk quota, and so does each agent. The API limits requests per identity (DEC-147).
- See "Request limits and disk quotas" in
  [`installation-security.md`](../operations/installation-security.md).

## 9. Backup, update and recovery (RF-018, RNF-010, RNF-015)

- Back up with `automatrpa backup create --out <new file>` while the core runs. Keep the file and the
  recovery key apart.
- Update with `automatrpa update core` (it makes a backup first) and `automatrpa update agent` (it drains
  first), as section 5 of [`installation.md`](../operations/installation.md) says, rollback included.
- `automatrpa maintenance on` restarts the core service in maintenance mode, and `off` restarts it in normal
  operation (DEC-159).
- Restore on a clean server with the core in maintenance mode, as
  [`backup-restore.md`](../operations/backup-restore.md) says.
