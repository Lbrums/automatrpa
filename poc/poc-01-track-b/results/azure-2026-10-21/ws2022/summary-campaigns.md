# PoC-01 Track B - campaign summary

## postgres

Files: ws2022/ws2022-pg/campaign.csv  
Seeds: 2022002  
Injections: 1000

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| agent_crash | 244 | 0 | 0 | 0 | 0 | 0 | 7800 / 16097 |
| core_crash | 268 | 0 | 0 | 0 | 0 | 0 | 751 / 4332 |
| database_restart | 255 | 0 | 0 | 0 | 0 | 0 | 3437 / 6864 |
| network_loss | 233 | 0 | 0 | 0 | 0 | 0 | 7378 / 15084 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=268 min=631 p50=664 p95=1951 max=4264 mean=859
- first step result accepted after restart: n=268 min=693 p50=732 p95=2479 max=4317 mean=1008

**Final quiesced verification** (ws2022/ws2022-pg/campaign.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=5812 final=5812 interrupted_attempts=1281 stale_results_rejected=326; drained in 13s

## sqlite

Files: ws2022/ws2022-sqlite/campaign.csv  
Seeds: 2022001  
Injections: 1000

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| agent_crash | 310 | 0 | 0 | 0 | 0 | 0 | 7504 / 16295 |
| core_crash | 332 | 0 | 0 | 0 | 0 | 0 | 735 / 5153 |
| network_loss | 358 | 0 | 0 | 0 | 0 | 0 | 7452 / 14999 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=332 min=620 p50=652 p95=1621 max=4355 mean=762
- first step result accepted after restart: n=332 min=681 p50=718 p95=2018 max=5134 mean=885

**Final quiesced verification** (ws2022/ws2022-sqlite/campaign.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=6525 final=6525 interrupted_attempts=1663 stale_results_rejected=461; drained in 14s

Rows with any violation: 0
