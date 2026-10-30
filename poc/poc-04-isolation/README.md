# PoC-04 — Windows execution isolation (ADR-006)

Disposable prototype (DEC-50); never merged or referenced by product code. Results and findings are in
[FINDINGS.md](FINDINGS.md); the proposal is ADR-006 (on `main`).

## What it measures

Five ways to start a step attempt on Windows Server, all inside a Job Object (kill on close, job memory
and process limits, completion-port notifications, only the three pipe ends inherited):

| Id | Mechanism |
| --- | --- |
| M0 | Job Object only: the step runs as the agent account |
| M1 | M0 + one low-privilege local account per agent slot (batch logon) |
| M2 | M1 + the slot token lowered to Low integrity |
| M3 | M1 + per-slot AppContainer on the slot token |
| M4 | M0 + per-slot AppContainer on the agent token (no slot accounts) |

For each mechanism, on Windows Server 2019, 2022 and 2025: who the step runs as (user, integrity,
AppContainer, privileges), whether Python and Playwright Chromium work, start-up cost (interpreter and
browser), two concurrent browsers, Chromium's own sandbox with and without Job UI restrictions, the
per-slot outbound firewall rule (RF-029), and the end-of-attempt procedure (terminate the job, sweep
processes of the slot account, delete the attempt directory).

The Track A violation suite (DEC-60, DEC-66) is **not** part of this branch: whether each mechanism
contains the ten violations is not measured here.

## Layout

| Path | Content |
| --- | --- |
| `src/Poc.Isolation` | Launcher (`isolation.exe setup` as administrator, `isolation.exe run` as the agent account) |
| `steps/` | `hello.py` (start-up), `browser.py` (Chromium start, one local page), `net.py` (outbound check) |
| `scripts/azure/` | Provision three VMs, package, run, collect, tear down |
| `analysis/summarize.py` | Builds the Markdown summary from `results.json` of each VM |
| `results/azure-2026-10-30/` | Raw results and summary of the final run |

## Running

```bash
cd scripts/azure
bash provision.sh                       # three Standard_B2s_v2 VMs, no inbound port
DOTNET=~/.dotnet/dotnet bash package.sh # publishes the launcher and uploads the package
for vm in ws2019 ws2022 ws2025; do bash remote.sh $vm setup.ps1 HELLO=30 BROWSER=10 & done; wait
bash wait-collect.sh ../../results/raw ws2019 ws2022 ws2025
python3 ../../analysis/summarize.py ../../results/raw
bash teardown.sh
```

`setup.ps1` runs as SYSTEM through `az vm run-command`: installs Python 3.13.7 and the pinned
Playwright (`steps/requirements.txt`, hashes), builds `C:\arp` with protected ACLs, creates the agent
account and four slot accounts with random passwords (never printed or stored in clear), adds the
per-slot outbound rules and starts the run as the agent account through a scheduled task.
