# Security and privacy guide (LGPD)

Status: M8 (RNF-016, RNF-018). This guide is for whoever answers for personal data in the installation,
for example the data protection officer (DPO). It says what AutomatRPA keeps, for how long, and how it is
erased. The legal basis and the purposes of each automation are the organization's decision, not the
product's.

Rules this guide summarizes:

- Specification: RF-010, RF-011, RF-015, RF-019, RF-020, RNF-002, RNF-003, RNF-016.
- Decisions: DEC-123 (retention) and DEC-135 (audit).
- Threat model T-01 to T-15, in [`architecture-v0.md`](../architecture/architecture-v0.md).

## 1. What the platform keeps

| Data | Where | Personal data | Kept for |
| --- | --- | --- | --- |
| People: user name, display name, e-mail, roles, last login | `platform.db` | yes | until the account is erased (section 5) |
| Passwords (local accounts) | `platform.db`, as a salted hash | yes (credential) | until changed |
| Second-factor secrets | `vault.db`, encrypted (ADR-012) | yes (credential) | until turned off |
| Secrets and connections of the automations | `vault.db`, encrypted | maybe (credentials of third parties) | until replaced; old versions are deleted |
| Run data: inputs, outputs, tables, artifacts, logs | the run's store (`runs/<id>`) | whatever the automation handles | data retention (default 30 days) |
| Run detail: step runs and attempts | the run's store | little | detail retention (default 90 days) |
| Run summary: flow, state, times | `platform.db` | little | summary retention (default 365 days) |
| Audit trail: who, what, when, and the client's address | `platform.db`, append-only with a hash chain | yes (identity and address) | the audit retention, at least 30 days; the default keeps everything |

An environment's data, detail and summary retentions are set in its settings (`PUT /settings/{key}`, from
1 to 36 500 days). The audit retention is set only by the local CLI:
`automatrpa audit retention --days <n>`.

## 2. Erasure

- When a period ends, the core erases that level of each finished run. The run's directory is deleted
  before the platform records the purge. Each purge is audited with the actor `system`.
- After the purge, the outputs, logs and artifacts cannot be recovered: the interface and the API answer
  `410 run.data_purged`, and nothing stays on disk (CA-010.5).
- A run that has not finished is never purged.
- `vault.db` runs with SQLite's `secure_delete`. Replacing a secret deletes its old versions in the same
  transaction.
- The audit purge keeps only the last hash, so the chain can be checked after it.
- **Backups** (`automatrpa backup create`) hold every database and run store as they were. A backup keeps
  data after its retention ended in the installation. Set the backups' own retention to match, and delete
  old backup files.

## 3. Minimization and masking

- A secret value is never returned by any interface. It never appears in logs, responses or the audit
  trail, and is never passed as an argument or environment variable (RF-011, RNF-003). The tests scan the
  audit trail for the secrets they use (CA-020.3).
- The agent replaces each secret value with `***` in the logs, outputs, state and error messages of an
  attempt.
- A failure notice by e-mail holds the flow, run, step and a link, never the outputs (CA-015.5).
- The audit trail records who did what to which resource, never the payload.
- Every artifact download is audited (`artifact.download`).

## 4. Access

- Every API route authenticates and authorizes per resource. A resource outside your reach answers 404
  (RF-019).
- Roles are granted per environment and per folder. Only people who can see a flow's folder see its runs
  and data.
- Every refused access is audited.
- An auditor reads the trail (`GET /audit/events`) and exports it (`GET /audit/events/export`). Each
  export is itself audited.

## 5. Requests from data subjects

The product has no workflow for data subject requests. With the tools above, the controller can do the
following:

- **Access:** export the person's audit records, and read their account (`GET /users/{userId}`).
- **Run data:** shorten the data retention of the environment whose runs handled the person's data.
  There is no route that erases one run before its retention ends.
- **Correction:** an Administrator changes the person's display name and e-mail with
  `PATCH /users/{userId}` (`displayName`, `email`; `null` removes the address). The audit names the fields that
  changed, not their values (DEC-156).
- **Blocking:** `PATCH /users/{userId}` with `"status": "disabled"` ends the person's sessions and personal
  tokens at once and refuses every later login; `"active"` lets them in again with the same roles.
- **Deletion:** `DELETE /users/{userId}` erases the person's account data: user name, display name, e-mail,
  password hash, directory SID, second factor, sessions, tokens, role grants, directory groups and
  notification rules. The account stays as an anonymous, disabled `erased-<id>` ("Erased user"), because runs
  and the audit trail refer to it. A person of the directory who logs in again becomes a new user.
- **Audit records** are kept for accountability and are not edited: those written before an erasure keep the
  names they recorded until the audit retention removes them (`automatrpa audit retention`).

Nobody disables or erases their own account, and the last Administrator of an environment is never disabled
or erased. The caller needs the Administrator role in every environment where the person holds a role.

## 6. Security in short

- TLS 1.2 or later on every connection: browser, API, agents, SMTP and LDAPS (RNF-002).
- Agents connect to the core over mutual TLS, and a certificate identifies each agent (ADR-007).
- Step code is untrusted:
  - it runs isolated, in a slot account at Low integrity with a Job Object (ADR-006);
  - the firewall lets it reach only the environment's allowed destinations (RF-029);
  - its outputs are validated, size-limited and shown as text (T-09).
- The vault's master key is protected by a non-exportable machine key. The recovery key is kept offline
  (ADR-012).
- Promotion packages between installations are signed, and imports are checked (ADR-010).
- Do not expose the core, the agents or the administration channel to the internet. The installation is
  for an internal network (DEC-12).
