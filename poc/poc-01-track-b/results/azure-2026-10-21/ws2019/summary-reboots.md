# PoC-01 Track B - campaign summary

## postgres

Files: ws2019/ws2019-postgres-reboot/reboot.csv  
Seeds: 2019004  
Injections: 20

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| server_reboot | 20 | 0 | 0 | 0 | 0 | 0 | 24108 / 25957 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=20 min=2126 p50=3084 p95=3573 max=3816 mean=3017
- first step result accepted after restart: n=20 min=5614 p50=6394 p95=7395 max=7629 mean=6530

**Final quiesced verification** (ws2019/ws2019-postgres-reboot/reboot.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=365 final=365 interrupted_attempts=1 stale_results_rejected=0; drained in 13s

## sqlite

Files: ws2019/ws2019-sqlite-reboot/reboot.csv  
Seeds: 2019003  
Injections: 20

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| server_reboot | 20 | 0 | 0 | 0 | 0 | 0 | 24562 / 26730 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=20 min=1936 p50=2718 p95=3857 max=4065 mean=2766
- first step result accepted after restart: n=20 min=4286 p50=5614 p95=7468 max=7759 mean=5772

**Final quiesced verification** (ws2019/ws2019-sqlite-reboot/reboot.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=349 final=349 interrupted_attempts=11 stale_results_rejected=1; drained in 12s

Rows with any violation: 0
