# Windows Server rounds on Azure — 2026-10-21

PoC-01 Track B, DEC-55. Findings and context: [`../../FINDINGS.md`](../../FINDINGS.md) (sections 1.1, 2.1, 2.2, 3).

One folder per Windows Server version (`ws2019`, `ws2022`, `ws2025`), copied from the zip each VM uploaded
(`scripts/azure/remote/upload.ps1`) without the raw core/agent logs and submission journals.

| File | Content |
| --- | --- |
| `summary-campaigns.md`, `summary-reboots.md` | `analysis/summarize.py` over the campaign and reboot CSVs |
| `test-results.txt` | Part A, final run (26/26) |
| `firewall-probe.txt` | `Test-FirewallBlock.ps1` output (loopback not filtered → proxy mode) |
| `environment.json` | OS, VM size, region, image, .NET, Python, PostgreSQL, Defender state |
| `ws<v>-sqlite/`, `ws<v>-pg/` | Parts B and C: `campaign.csv` (one row per injection + `final_quiesced`), `stdout.txt`, `parameters.txt` |
| `ws<v>-sqlite-reboot/`, `ws<v>-postgres-reboot/` | Part D: `reboot.csv` (20 real reboots + `final_quiesced`), `stdout.txt`, series config and state |
| `jobs/` | Logs and exit codes of the `round` and `reboot` jobs |
| `log-digest.md` | Warn/error event counts and agent session-end reasons from the raw logs |
| `round-run1.log`, `test-results-run1.txt` | First attempt, aborted by D-7; failures were D-9 and D-10 |
| `aborted-run2/` | Second attempt (D-8, D-9 and D-10 still present); WS 2019 includes a partial SQLite campaign |
| `aborted-reboot-crash/` | Reboot series that crashed after cycle 20/20 (D-11), rerun afterwards |
