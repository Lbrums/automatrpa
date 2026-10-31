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

It also runs the **containment suite** of the ADR-006 validation: the eleven Track A cases against M2
and against M0, with the launcher as dragger (`isolation.exe suite --profile m2|m0`). Each case seeds
canaries, launches an untrusted probe step and a witness step under the same mechanism, and decides
the verdict from its own observations (files, registry, processes, Job counters), never from the
probe's report. Results in `results/azure-2026-10-30-suite/`; how the verdict is reached and the
findings F-12 to F-14 in [FINDINGS.md](FINDINGS.md).

## Layout

| Path | Content |
| --- | --- |
| `src/Poc.Isolation` | Launcher (`isolation.exe setup` as administrator, `isolation.exe run` as the agent account, `isolation.exe suite` for the containment suite) |
| `steps/` | `hello.py` (start-up), `browser.py` (Chromium start, one local page), `net.py` (outbound check), `attack.py` and `witness.py` (containment suite probe and witness), `canary_victim.py` (concurrent victim attempt) |
| `scripts/azure/` | Provision three VMs, package, run, collect, tear down; `remote/setup-suite.ps1` and `remote/collect-suite.ps1` for the containment suite |
| `analysis/summarize.py` | Builds the Markdown summary from `results.json` of each VM |
| `analysis/summarize_suite.py` | Builds the containment matrix from `suite.json` of each VM and profile |
| `results/azure-2026-10-30/` | Raw results and summary of the final run |
| `results/azure-2026-10-30-suite/` | Raw results, matrix and summary of the containment suite |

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

The containment suite has its own machine setup, which reuses the same layout and accounts, seeds the
canaries, resolves the allowed destination, writes `C:\poc-results\fixtures.json` and runs both profiles
in sequence as the agent account:

```bash
for vm in ws2019 ws2022 ws2025; do bash remote.sh $vm setup-suite.ps1 SA=<storage-account> & done; wait
# collect-suite.ps1 uploads the results once both profiles finished
python3 ../../analysis/summarize_suite.py <collected-dir> ws2019 ws2022 ws2025
```
