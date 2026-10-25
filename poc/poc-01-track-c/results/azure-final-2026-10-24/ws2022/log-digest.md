# Log digest

Raw core/agent logs are not committed (about 95 MB per VM). Counts of warn/error events per run:

## ws2022-burst-published-postgres-r4sized4

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2022-burst-published-postgres

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 102 |
| agent | warn | self_fenced | 92 |
| agent | warn | session_ended | 4 |
| agent | error | no_free_slot | 4 |
| agent | warn | dispatch_refused_lease_expired | 1 |

Agent `session_ended` reasons:

- 4 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2022-burst-published-sqlite-r4

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 121 |
| agent | warn | self_fenced | 111 |
| agent | warn | session_ended | 6 |
| agent | warn | dispatch_refused_lease_expired | 5 |
| core | warn | dispatch_refused | 1 |

Agent `session_ended` reasons:

- 6 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2022-burst-published-sqlite-r4sized4

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2022-burst-published-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 107 |
| agent | warn | self_fenced | 102 |
| agent | error | no_free_slot | 11 |
| agent | warn | dispatch_refused_lease_expired | 3 |
| agent | warn | session_ended | 2 |

Agent `session_ended` reasons:

- 2 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2022-campaign-pg-r2

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 353 |
| agent | warn | session_ended | 246 |
| core | warn | db_connect_failed | 87 |
| core | error | engine_failure | 77 |
| core | warn | agent_lost | 6 |
| agent | warn | dispatch_refused_lease_expired | 3 |
| core | warn | dispatch_refused | 3 |

Agent `session_ended` reasons:

- 170 × Unavailable: Error reading next message
- 40 × Internal: Error reading next message
- 36 × Cancelled: 

Non-JSON log lines: 0

## ws2022-campaign-pg

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 386 |
| agent | warn | session_ended | 245 |
| core | warn | db_connect_failed | 85 |
| core | error | engine_failure | 74 |
| core | warn | agent_lost | 5 |

Agent `session_ended` reasons:

- 158 × Unavailable: Error reading next message
- 44 × Cancelled: 
- 43 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2022-campaign-sqlite-r2

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 548 |
| agent | warn | session_ended | 283 |
| core | warn | agent_lost | 7 |
| agent | warn | dispatch_refused_lease_expired | 4 |
| core | warn | dispatch_refused | 4 |

Agent `session_ended` reasons:

- 168 × Unavailable: Error reading next message
- 65 × Internal: Error reading next message
- 50 × Cancelled: 

Non-JSON log lines: 0

## ws2022-campaign-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 506 |
| agent | warn | session_ended | 323 |
| core | warn | agent_lost | 3 |

Agent `session_ended` reasons:

- 212 × Unavailable: Error reading next message
- 60 × Internal: Error reading next message
- 51 × Cancelled: 

Non-JSON log lines: 0

## ws2022-ramp-mixed-postgres

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2022-ramp-mixed-sqlite-soak

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2022-ramp-mixed-sqlite

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2022-ramp-w1-sqlite

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0
