# Log digest

Raw core/agent logs are not committed (about 95 MB per VM). Counts of warn/error events per run:

## aborted-run2/ws2019-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 286 |
| agent | warn | session_ended | 147 |
| agent | error | no_free_slot | 4 |
| core | warn | agent_lost | 1 |

Agent `session_ended` reasons:

- 100 × Unavailable: Error reading next message
- 30 × Internal: Error reading next message
- 17 × Cancelled: 

Non-JSON log lines: 0

## ws2019-pg

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 1260 |
| agent | warn | session_ended | 831 |
| core | warn | db_connect_failed | 539 |
| core | error | engine_failure | 267 |
| core | warn | agent_lost | 16 |
| agent | error | no_free_slot | 11 |
| agent | warn | dispatch_refused_lease_expired | 2 |

Agent `session_ended` reasons:

- 513 × Unavailable: Error reading next message
- 160 × Internal: Error reading next message
- 157 × Cancelled: 
- 1 × Unavailable: Error starting gRPC call

Non-JSON log lines: 0

## ws2019-postgres-reboot

| component | level | event | count |
| --- | --- | --- | --- |
| core | error | engine_failure | 1 |
| core | warn | attempt_interrupted | 1 |

Non-JSON log lines: 0

## ws2019-sqlite-reboot

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 11 |

Non-JSON log lines: 0

## ws2019-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 1678 |
| agent | warn | session_ended | 1053 |
| core | warn | agent_lost | 20 |
| agent | error | no_free_slot | 14 |
| agent | warn | dispatch_refused_lease_expired | 2 |

Agent `session_ended` reasons:

- 666 × Unavailable: Error reading next message
- 199 × Internal: Error reading next message
- 188 × Cancelled: 

Non-JSON log lines: 0
