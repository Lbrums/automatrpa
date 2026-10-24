# Log digest

Raw core/agent logs are not committed (about 95 MB per VM). Counts of warn/error events per run:

## ws2025-burst-published-postgres-sized4

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2025-burst-published-postgres

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 67 |
| agent | warn | self_fenced | 58 |
| agent | error | no_free_slot | 20 |
| agent | warn | dispatch_refused_lease_expired | 3 |
| agent | warn | session_ended | 2 |

Agent `session_ended` reasons:

- 2 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2025-burst-published-sqlite-prio

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 115 |
| agent | warn | self_fenced | 114 |
| agent | error | no_free_slot | 33 |
| agent | warn | session_ended | 3 |

Agent `session_ended` reasons:

- 3 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2025-burst-published-sqlite-r4

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 138 |
| agent | warn | self_fenced | 102 |
| agent | warn | dispatch_refused_lease_expired | 17 |
| core | warn | dispatch_refused | 17 |
| agent | warn | session_ended | 5 |
| core | warn | agent_lost | 2 |

Agent `session_ended` reasons:

- 3 × Internal: Error reading next message
- 2 × Unavailable: Error reading next message

Non-JSON log lines: 0

## ws2025-burst-published-sqlite-r4sized4

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2025-burst-published-sqlite-r9

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 236 |
| agent | warn | self_fenced | 220 |
| core | warn | dispatch_refused | 16 |
| agent | warn | dispatch_refused_lease_expired | 12 |
| agent | error | no_free_slot | 10 |
| agent | warn | session_ended | 8 |

Agent `session_ended` reasons:

- 7 × Internal: Error reading next message
- 1 × Unavailable: Error reading next message

Non-JSON log lines: 0

## ws2025-burst-published-sqlite-sized4

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2025-burst-published-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| agent | warn | self_fenced | 65 |
| core | warn | attempt_interrupted | 65 |
| agent | error | no_free_slot | 14 |
| agent | warn | dispatch_refused_lease_expired | 5 |
| agent | warn | session_ended | 2 |

Agent `session_ended` reasons:

- 1 × Internal: Error reading next message
- 1 × Unavailable: Error reading next message

Non-JSON log lines: 0

## ws2025-campaign-pg-r2

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 391 |
| agent | warn | session_ended | 245 |
| core | warn | db_connect_failed | 77 |
| core | error | engine_failure | 69 |
| core | warn | agent_lost | 7 |
| agent | warn | dispatch_refused_lease_expired | 5 |
| core | warn | dispatch_refused | 5 |
| agent | warn | self_fenced | 1 |

Agent `session_ended` reasons:

- 142 × Unavailable: Error reading next message
- 54 × Internal: Error reading next message
- 49 × Cancelled: 

Non-JSON log lines: 0

## ws2025-campaign-pg

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 373 |
| agent | warn | session_ended | 227 |
| core | warn | db_connect_failed | 85 |
| core | error | engine_failure | 73 |
| agent | warn | self_fenced | 3 |
| core | warn | agent_lost | 1 |

Agent `session_ended` reasons:

- 146 × Unavailable: Error reading next message
- 43 × Internal: Error reading next message
- 38 × Cancelled: 

Non-JSON log lines: 0

## ws2025-campaign-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 965 |
| agent | warn | session_ended | 626 |
| core | warn | agent_lost | 10 |
| agent | warn | dispatch_refused_lease_expired | 2 |
| core | warn | dispatch_refused | 1 |

Agent `session_ended` reasons:

- 431 × Unavailable: Error reading next message
- 104 × Internal: Error reading next message
- 90 × Cancelled: 
- 1 × Unavailable: Error starting gRPC call

Non-JSON log lines: 0

## ws2025-ramp-mixed-postgres

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2025-ramp-mixed-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| agent | warn | session_ended | 1 |

Agent `session_ended` reasons:

- 1 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2025-ramp-w1-sqlite-prio

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2025-ramp-w1-sqlite

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0
