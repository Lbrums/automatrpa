# PoC-01 Track B - campaign summary

## postgres

Files: ws2025/ws2025-postgres-reboot/reboot.csv  
Seeds: 2025004  
Injections: 20

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| server_reboot | 20 | 0 | 0 | 0 | 0 | 0 | 26014 / 30903 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=20 min=2804 p50=3532 p95=3965 max=3981 mean=3476
- first step result accepted after restart: n=20 min=5774 p50=7420 p95=8496 max=8867 mean=7308

**Final quiesced verification** (ws2025/ws2025-postgres-reboot/reboot.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=369 final=369 interrupted_attempts=4 stale_results_rejected=0; drained in 13s

## sqlite

Files: ws2025/ws2025-sqlite-reboot/reboot.csv  
Seeds: 2025003  
Injections: 20

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| server_reboot | 20 | 0 | 0 | 0 | 0 | 0 | 26334 / 31550 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=20 min=2714 p50=3712 p95=4394 max=4518 mean=3635
- first step result accepted after restart: n=20 min=5316 p50=7734 p95=8445 max=8854 mean=7487

**Final quiesced verification** (ws2025/ws2025-sqlite-reboot/reboot.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=404 final=404 interrupted_attempts=21 stale_results_rejected=3; drained in 15s

Rows with any violation: 0
