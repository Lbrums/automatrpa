# PoC-01 Track B - campaign summary

## postgres

Files: ws2019/ws2019-pg/campaign.csv  
Seeds: 2019002  
Injections: 1000

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| agent_crash | 245 | 0 | 0 | 0 | 0 | 0 | 7575 / 15993 |
| core_crash | 257 | 0 | 0 | 0 | 0 | 0 | 1250 / 5178 |
| database_restart | 267 | 0 | 0 | 0 | 0 | 0 | 3636 / 5353 |
| network_loss | 231 | 0 | 0 | 0 | 0 | 0 | 8819 / 17016 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=257 min=674 p50=1161 p95=2017 max=5156 mean=1226
- first step result accepted after restart: n=257 min=746 p50=1221 p95=2163 max=5158 mean=1333

**Final quiesced verification** (ws2019/ws2019-pg/campaign.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=5899 final=5899 interrupted_attempts=1260 stale_results_rejected=349; drained in 17s

## sqlite

Files: ws2019/ws2019-sqlite/campaign.csv  
Seeds: 2019001  
Injections: 1000

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| agent_crash | 334 | 0 | 0 | 0 | 0 | 0 | 8045 / 14987 |
| core_crash | 333 | 0 | 0 | 0 | 0 | 0 | 752 / 5220 |
| network_loss | 333 | 0 | 0 | 0 | 0 | 0 | 7306 / 15741 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=333 min=636 p50=667 p95=2133 max=5060 mean=842
- first step result accepted after restart: n=333 min=694 p50=735 p95=2229 max=5201 mean=940

**Final quiesced verification** (ws2019/ws2019-sqlite/campaign.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=6515 final=6515 interrupted_attempts=1678 stale_results_rejected=449; drained in 12s

Rows with any violation: 0
