# Log digest

Raw core/agent logs are not committed (about 95 MB per VM). Counts of warn/error events per run:

## aborted-reboot-crash/ws2022-postgres-reboot

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 3 |
| core | error | engine_failure | 1 |

Non-JSON log lines: 0

## ws2022-pg

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 1281 |
| agent | warn | session_ended | 794 |
| core | warn | db_connect_failed | 276 |
| core | error | engine_failure | 255 |
| core | warn | agent_lost | 17 |
| agent | error | no_free_slot | 15 |
| agent | warn | dispatch_refused_lease_expired | 1 |

Agent `session_ended` reasons:

- 536 × Unavailable: Error reading next message
- 140 × Internal: Error reading next message
- 118 × Cancelled: 

Non-JSON log lines: 0

## ws2022-postgres-reboot

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 4 |
| core | error | engine_failure | 3 |

Non-JSON log lines: 0

## ws2022-sqlite-reboot

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 9 |

Non-JSON log lines: 0

## ws2022-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 1663 |
| agent | warn | session_ended | 1044 |
| core | warn | agent_lost | 21 |
| agent | error | no_free_slot | 14 |
| agent | warn | dispatch_refused_lease_expired | 6 |

Agent `session_ended` reasons:

- 663 × Unavailable: Error reading next message
- 211 × Internal: Error reading next message
- 169 × Cancelled: 
- 1 × Unavailable: Error starting gRPC call

Non-JSON log lines: 0
