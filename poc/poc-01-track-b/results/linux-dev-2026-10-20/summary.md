# PoC-01 Track B - campaign summary

## postgres

Files: campaign-postgres.csv  
Seeds: 20261021  
Injections: 1000

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| agent_crash | 266 | 0 | 0 | 0 | 0 | 0 | 7586 / 14890 |
| core_crash | 233 | 0 | 0 | 0 | 0 | 0 | 1313 / 2857 |
| database_restart | 255 | 0 | 0 | 0 | 0 | 0 | 2347 / 3435 |
| network_loss | 246 | 0 | 0 | 0 | 0 | 0 | 7968 / 14941 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=233 min=984 p50=1200 p95=1266 max=2796 mean=1211
- first step result accepted after restart: n=233 min=1125 p50=1294 p95=1367 max=2804 mean=1303

**Final quiesced verification** (campaign-postgres.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=6674 final=6674 interrupted_attempts=1334 stale_results_rejected=336; drained in 18s

## sqlite

Files: campaign-sqlite.csv  
Seeds: 20261020  
Injections: 1000

| Fault | Injections | INV1 | INV2 | INV3 | INV4 | INV5 | Duration ms (p50 / max) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| agent_crash | 322 | 0 | 0 | 0 | 0 | 0 | 7856 / 15012 |
| core_crash | 326 | 0 | 0 | 0 | 0 | 0 | 1274 / 1533 |
| network_loss | 352 | 0 | 0 | 0 | 0 | 0 | 8411 / 14943 |

Cells count injections after which the verifier reported at least one violation of that invariant.

**Recovery after core crash / reboot** (ms, from the kill to the event):

- core ready (state restored, accepting agents): n=326 min=866 p50=1194 p95=1271 max=1459 mean=1172
- first step result accepted after restart: n=326 min=871 p50=1256 p95=1355 max=1493 mean=1241

**Final quiesced verification** (campaign-sqlite.csv): inv1_completed_not_rerun=ok, inv2_no_lost_run=ok, inv3_no_duplicate_request=ok, inv4_interrupted_handled=ok, inv5_no_unowned_result=ok; runs=7919 final=7919 interrupted_attempts=1732 stale_results_rejected=530; drained in 14s

Rows with any violation: 0
