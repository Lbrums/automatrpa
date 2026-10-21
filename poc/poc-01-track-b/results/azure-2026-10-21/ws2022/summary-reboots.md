# PoC-01 Track B - campaign summary

## postgres

Files: ws2022/ws2022-postgres-reboot/reboot.csv  
Seeds: 2022004  
Injections: 20

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| server_reboot | 20 | 0 | 0 | 0 | 0 | 0 | 21038 / 22797 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=20 min=1391 p50=2286 p95=2673 max=2714 mean=2208
- first step result accepted after restart: n=20 min=4279 p50=5098 p95=5766 max=6078 mean=5160

**Final quiesced verification** (ws2022/ws2022-postgres-reboot/reboot.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=389 final=389 interrupted_attempts=4 stale_results_rejected=0; drained in 18s

## sqlite

Files: ws2022/ws2022-sqlite-reboot/reboot.csv  
Seeds: 2022003  
Injections: 20

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| server_reboot | 20 | 0 | 0 | 0 | 0 | 0 | 19490 / 22653 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=20 min=1519 p50=1929 p95=2613 max=2971 mean=1968
- first step result accepted after restart: n=20 min=3256 p50=4666 p95=5346 max=6193 mean=4578

**Final quiesced verification** (ws2022/ws2022-sqlite-reboot/reboot.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=382 final=382 interrupted_attempts=9 stale_results_rejected=0; drained in 12s

Rows with any violation: 0
