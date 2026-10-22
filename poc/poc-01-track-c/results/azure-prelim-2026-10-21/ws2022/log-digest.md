# Log digest

Raw core/agent logs are not committed (about 95 MB per VM). Counts of warn/error events per run:

## ws2022-burst-published-postgres

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 284 |
| agent | warn | self_fenced | 176 |
| agent | warn | dispatch_refused_lease_expired | 30 |
| agent | warn | session_ended | 12 |
| agent | error | no_free_slot | 1 |

Agent `session_ended` reasons:

- 9 × Internal: Error reading next message
- 3 × Unavailable: Error reading next message

Non-JSON log lines: 0

## ws2022-burst-published-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 99 |
| agent | warn | self_fenced | 86 |
| agent | warn | dispatch_refused_lease_expired | 11 |
| agent | warn | session_ended | 3 |
| core | warn | agent_lost | 1 |

Agent `session_ended` reasons:

- 3 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2022-ramp-mixed-postgres

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 28 |
| agent | warn | self_fenced | 10 |
| agent | warn | session_ended | 1 |

Agent `session_ended` reasons:

- 1 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2022-ramp-mixed-sqlite-excl

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 3 |

Non-JSON log lines: 0

## ws2022-ramp-mixed-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 4 |

Non-JSON log lines: 0

## ws2022-ramp-w1-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 4 |

Non-JSON log lines: 0

## ws2022-ramp-w2-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 3 |

Non-JSON log lines: 0

## ws2022-ramp-w3-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 4 |

Non-JSON log lines: 0
