# Log digest

Raw core/agent logs are not committed (about 95 MB per VM). Counts of warn/error events per run:

## ws2019-burst-published-postgres-sized4

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2019-burst-published-postgres

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 302 |
| agent | warn | self_fenced | 205 |
| agent | warn | dispatch_refused_lease_expired | 29 |
| agent | error | no_free_slot | 12 |
| agent | warn | session_ended | 11 |

Agent `session_ended` reasons:

- 9 × Internal: Error reading next message
- 2 × Unavailable: Error reading next message

Non-JSON log lines: 0

## ws2019-burst-published-sqlite-prio

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 362 |
| agent | warn | self_fenced | 265 |
| agent | error | no_free_slot | 16 |
| agent | warn | session_ended | 15 |
| agent | warn | dispatch_refused_lease_expired | 13 |

Agent `session_ended` reasons:

- 13 × Internal: Error reading next message
- 2 × Unavailable: Error reading next message

Non-JSON log lines: 0

## ws2019-burst-published-sqlite-r4

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 278 |
| agent | warn | self_fenced | 203 |
| agent | warn | dispatch_refused_lease_expired | 71 |
| core | warn | dispatch_refused | 28 |
| agent | warn | session_ended | 14 |

Agent `session_ended` reasons:

- 14 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2019-burst-published-sqlite-r4sized4

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2019-burst-published-sqlite-r9

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 258 |
| agent | warn | self_fenced | 241 |
| agent | error | no_free_slot | 25 |
| core | warn | dispatch_refused | 18 |
| agent | warn | session_ended | 12 |
| agent | warn | dispatch_refused_lease_expired | 8 |
| core | warn | agent_lost | 1 |

Agent `session_ended` reasons:

- 11 × Internal: Error reading next message
- 1 × Unavailable: Error reading next message

Non-JSON log lines: 0

## ws2019-burst-published-sqlite-sized4

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2019-burst-published-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 322 |
| agent | warn | self_fenced | 272 |
| agent | warn | dispatch_refused_lease_expired | 19 |
| agent | error | no_free_slot | 18 |
| agent | warn | session_ended | 14 |
| core | warn | agent_lost | 2 |

Agent `session_ended` reasons:

- 14 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2019-campaign-pg-r2

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 388 |
| agent | warn | session_ended | 234 |
| core | warn | db_connect_failed | 121 |
| core | error | engine_failure | 61 |
| agent | warn | dispatch_refused_lease_expired | 5 |
| core | warn | dispatch_refused | 5 |
| core | warn | agent_lost | 4 |

Agent `session_ended` reasons:

- 154 × Unavailable: Error reading next message
- 42 × Cancelled: 
- 38 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2019-campaign-pg

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 385 |
| agent | warn | session_ended | 231 |
| core | warn | db_connect_failed | 177 |
| core | error | engine_failure | 85 |
| core | warn | agent_lost | 7 |
| agent | warn | dispatch_refused_lease_expired | 1 |

Agent `session_ended` reasons:

- 133 × Unavailable: Error reading next message
- 53 × Internal: Error reading next message
- 45 × Cancelled: 

Non-JSON log lines: 0

## ws2019-campaign-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 993 |
| agent | warn | session_ended | 611 |
| core | warn | agent_lost | 9 |
| agent | warn | dispatch_refused_lease_expired | 5 |
| core | warn | dispatch_refused | 3 |

Agent `session_ended` reasons:

- 372 × Unavailable: Error reading next message
- 123 × Internal: Error reading next message
- 116 × Cancelled: 

Non-JSON log lines: 0

## ws2019-ramp-mixed-postgres

| component | level | event | count |
| --- | --- | --- | --- |
| agent | warn | self_fenced | 25 |
| core | warn | attempt_interrupted | 23 |
| agent | warn | dispatch_refused_lease_expired | 1 |

Non-JSON log lines: 0

## ws2019-ramp-mixed-sqlite

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2019-ramp-w1-sqlite-prio

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2019-ramp-w1-sqlite

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0
