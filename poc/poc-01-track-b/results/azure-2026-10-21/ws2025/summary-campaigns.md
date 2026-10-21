# PoC-01 Track B - campaign summary

## postgres

Files: ws2025/ws2025-pg/campaign.csv  
Seeds: 2025002  
Injections: 1000

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| agent_crash | 271 | 0 | 0 | 0 | 0 | 0 | 8032 / 15018 |
| core_crash | 245 | 0 | 0 | 0 | 0 | 0 | 1251 / 5815 |
| database_restart | 246 | 0 | 0 | 0 | 0 | 0 | 3568 / 6839 |
| network_loss | 238 | 0 | 0 | 0 | 0 | 0 | 7400 / 15795 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=245 min=715 p50=1162 p95=2113 max=5724 mean=1287
- first step result accepted after restart: n=245 min=1070 p50=1224 p95=2209 max=5790 mean=1366

**Final quiesced verification** (ws2025/ws2025-pg/campaign.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=5806 final=5806 interrupted_attempts=1301 stale_results_rejected=300; drained in 13s

## sqlite

Files: ws2025/ws2025-sqlite/campaign.csv  
Seeds: 2025001  
Injections: 1000

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| agent_crash | 349 | 0 | 0 | 0 | 0 | 0 | 8349 / 15881 |
| core_crash | 325 | 0 | 0 | 0 | 0 | 0 | 758 / 4881 |
| network_loss | 326 | 0 | 0 | 0 | 0 | 0 | 8388 / 15202 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=325 min=614 p50=667 p95=2121 max=4840 mean=835
- first step result accepted after restart: n=325 min=706 p50=734 p95=2696 max=4855 mean=971

**Final quiesced verification** (ws2025/ws2025-sqlite/campaign.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=6734 final=6734 interrupted_attempts=1859 stale_results_rejected=527; drained in 18s

Rows with any violation: 0
