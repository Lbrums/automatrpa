# Log digest

Raw core/agent logs are not committed (about 95 MB per VM). Counts of warn/error events per run:

## aborted-reboot-crash/ws2025-sqlite-reboot

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 9 |

Non-JSON log lines: 0

## ws2025-pg

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 1301 |
| agent | warn | session_ended | 749 |
| core | warn | db_connect_failed | 332 |
| core | error | engine_failure | 246 |
| agent | error | no_free_slot | 19 |
| core | warn | agent_lost | 15 |
| agent | warn | dispatch_refused_lease_expired | 5 |
| agent | warn | self_fenced | 3 |

Agent `session_ended` reasons:

- 490 × Unavailable: Error reading next message
- 148 × Internal: Error reading next message
- 111 × Cancelled: 

Non-JSON log lines: 0

## ws2025-postgres-reboot

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 4 |
| agent | warn | session_ended | 2 |
| core | error | engine_failure | 1 |

Agent `session_ended` reasons:

- 2 × Cancelled: 

Non-JSON log lines: 0

## ws2025-sqlite-reboot

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 21 |
| agent | error | no_free_slot | 2 |

Non-JSON log lines: 0

## ws2025-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 1859 |
| agent | warn | session_ended | 1060 |
| core | warn | agent_lost | 22 |
| agent | error | no_free_slot | 21 |
| agent | warn | self_fenced | 7 |
| agent | warn | dispatch_refused_lease_expired | 3 |

Agent `session_ended` reasons:

- 650 × Unavailable: Error reading next message
- 218 × Internal: Error reading next message
- 192 × Cancelled: 

Non-JSON log lines: 0
