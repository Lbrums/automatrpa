# Log digest

Raw core/agent logs are not committed (about 95 MB per VM). Counts of warn/error events per run:

## ws2025-burst-published-postgres

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 343 |
| agent | warn | self_fenced | 267 |
| agent | warn | dispatch_refused_lease_expired | 34 |
| agent | warn | session_ended | 12 |
| agent | error | no_free_slot | 2 |

Agent `session_ended` reasons:

- 12 × Internal: Error reading next message

Non-JSON log lines: 0

## ws2025-burst-published-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 383 |
| agent | warn | self_fenced | 274 |
| agent | error | no_free_slot | 38 |
| agent | warn | session_ended | 11 |
| agent | warn | dispatch_refused_lease_expired | 11 |

Agent `session_ended` reasons:

- 10 × Internal: Error reading next message
- 1 × Unavailable: Error reading next message

Non-JSON log lines: 0

## ws2025-ramp-mixed-postgres

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2025-ramp-mixed-sqlite-excl

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 11 |

Non-JSON log lines: 0

## ws2025-ramp-mixed-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 2 |

Non-JSON log lines: 0

## ws2025-ramp-w1-sqlite

| component | level | event | count |
| --- | --- | --- | --- |
| core | warn | attempt_interrupted | 4 |

Non-JSON log lines: 0

## ws2025-ramp-w2-sqlite

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0

## ws2025-ramp-w3-sqlite

| component | level | event | count |
| --- | --- | --- | --- |

Non-JSON log lines: 0
