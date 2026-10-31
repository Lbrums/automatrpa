# PoC-04 findings — Windows execution isolation (ADR-006)

Run on Azure, 30/10/2026, Windows Server 2019 (17763), 2022 (20348) and 2025 (26100), one
`Standard_B2s_v2` VM each (2 vCPU, 8 GB, Intel Xeon Platinum 8370C, burstable), Microsoft Defender
real-time protection on, .NET 10.0.13, Python 3.13.7, Playwright 1.64.0 (Chromium headless shell
1248). Raw data in `results/azure-2026-10-30/<vm>/`; summary in `results/azure-2026-10-30/summary.md`.

The **containment suite** of the Track A (the eleven cases of the ADR-006 validation) ran in the same
session on the same three VMs; code, raw data and its findings are further down, in
["Containment suite (Track A)"](#containment-suite-track-a) and
`results/azure-2026-10-30-suite/`.

**Scope.** Function and start-up cost of each mechanism, the identity the step gets, the per-slot
outbound rule and the end-of-attempt procedure; and, in the second part, whether the proposed
mechanism (M2) contains the eleven Track A violations. **Not measured:** Windows containers, the
reference server (16 vCPU) and 20 concurrent attempts, and the agent as a Windows service.

## Results

| | M0 Job only | M1 slot account | M2 slot account + Low | M3 slot + AppContainer | M4 AppContainer on agent |
| --- | --- | --- | --- | --- | --- |
| Step identity | agent, Medium | slot, Medium, 2 privileges | slot, **Low**, 2 privileges | — | agent, Low, AppContainer |
| Python starts (3 versions) | yes | yes | yes | **no** (CreateProcess error 5) | yes |
| Playwright Chromium (3 versions) | yes | yes | yes | no | **no** (see F-7) |
| Per-slot outbound rule (RF-029) | not applicable | blocks / allows | blocks / allows | — | blocks / allows (package rule) |

Start-up cost, p50 / p95 in ms (interpreter: 30 runs per mode; browser: 10 runs; two concurrent
browsers: 6 runs), see `summary.md` for every column:

| Version | Interpreter M0 / M1 / M2 | Browser M0 / M1 / M2 | Two concurrent browsers M0 / M1 / M2 (p50) |
| --- | --- | --- | --- |
| WS 2019 | 76/93 · 77/98 · 77/86 | 1581/1615 · 1578/1592 · 1585/1615 | 2704 · 2717 · 2703 |
| WS 2022 | 80/97 · 81/106 · 81/93 | 1174/1187 · 1176/1185 · 1180/1192 | 2031 · 1993 · 1990 |
| WS 2025 | 77/89 · 77/95 · 77/92 | 1226/1237 · 1219/1244 · 1227/1250 | 2085 · 2040 · 2059 |

- `LogonUser` (batch) costs 0.7 to 1.9 ms per call; the agent logs each slot on once and reuses the
  token, so this is not paid per attempt.
- Preparing the attempt directory (create with an explicit security descriptor and label) takes about
  2 ms; the end of the attempt (terminate the job, sweep the slot's processes, delete the directory)
  about 2 ms.
- Browser peak memory per attempt (job counter): about 222 to 232 MB in every mode.
- Every attempt directory was removed (253 of 253 per version), none needed the agent to impersonate
  the slot, and no process was left in a job after termination.

**Conclusion.** M1 and M2 add no measurable cost over M0 (differences are within run-to-run noise,
well below the 2 s dispatch target of RNF-014). M2 is the strongest mechanism that works with the
whole v1 stack on the three versions. M3 cannot be built with documented APIs, and M4 fails with the
Playwright stack.

## Findings

**F-1 — Service logon gives the slot account a High-integrity token with `SeImpersonatePrivilege`.**
`LogonUser(LOGON32_LOGON_SERVICE)` for a plain local user returned a High-integrity token with
`SeImpersonatePrivilege` and `SeCreateGlobalPrivilege` on all three versions (the token gets the
SERVICE group). A batch logon gives Medium integrity with only `SeChangeNotifyPrivilege` and
`SeIncreaseWorkingSetPrivilege`. Slots must log on as batch. Slot rights: "log on as a batch job",
deny interactive, network and remote desktop logon.

**F-2 — `CreateProcessAsUser` worked although the agent token did not hold the two documented
privileges.** The agent ran as a scheduled task (batch logon); `AdjustTokenPrivileges` reported
`SeAssignPrimaryTokenPrivilege` and `SeIncreaseQuotaPrivilege` not held (error 1300) although setup
granted them, yet `CreateProcessAsUser` with the slot token succeeded on all three versions. Observed,
not explained; the product agent is a Windows service and its installer must grant and verify both
rights. To check when the agent becomes a service.

**F-3 — A security descriptor given at directory creation replaces the inherited entries.** The first
version listed only the slot entries; the agent then had no access to its own attempt directory and
could not set the label (error 5). The descriptor must list the agent, SYSTEM and Administrators
explicitly. An `OWNER RIGHTS` entry (Modify) removes the owner's implicit `WRITE_DAC`, so a step
cannot lock the agent out of files it creates; cleanup never needed the slot fallback.

**F-4 — The Low label must be set when the directory is created.** `SetNamedSecurityInfo` with
`LABEL_SECURITY_INFORMATION` on an existing directory was refused (error 5) even with full control;
putting `S:(ML;OICI;NW;;;LW)` in the creation descriptor works.

**F-5 — Parents need "traverse" and "read attributes" for the slot accounts.** Node.js (the
Playwright driver) resolves real paths and calls `lstat` on each parent; on WS 2019 and 2022 it failed
with EPERM on `C:\arp` until the parents granted `Traverse, ReadAttributes` (this folder only, no
listing) to Users. WS 2025 did not need it.

**F-6 — `icacls /inheritance:r /grant:r` in one call left `C:\arp` with "Authenticated Users:
Modify".** The first setup used that form; the result had non-inherited Authenticated Users and Users
entries. Setup now builds a protected ACL through the .NET API and records the result
(`acls.txt`). The installer must set the ACLs programmatically and verify them after setting them.

**F-7 — AppContainer is not usable with the v1 stack.**
- **M3 (slot token):** `CreateProcessAsUser` with `PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES` is
  refused (error 5). The AppContainer profile must exist in the user's hive. `CreateAppContainerProfile`
  while impersonating the slot fails with 0x80070002, because the slot profile is not loaded, and
  loading it requires privileges the agent should not hold.
- **M4 (agent token):** this mode needed four workarounds:
  1. the agent creates the profiles;
  2. the parents must grant traverse to ALL APPLICATION PACKAGES;
  3. Python asyncio must create its named pipes under `\\.\pipe\LOCAL\`, which needs a monkeypatch;
  4. Node.js needs `--preserve-symlinks-main`, the AppContainer `Temp` directory has to be created in
     advance, and so on.

  Even then, Node.js fails to start Chromium (`spawn EPERM`). Python alone works and the package
  firewall rule works.
- **Conclusion:** AppContainer would need changes in third-party runtimes (Python asyncio, libuv).

**F-8 — Chromium's own sandbox does not start inside a Job with UI restrictions.** Playwright launches
Chromium with `--no-sandbox` by default. With `chromium_sandbox=True`:
- with all Job UI restrictions, 0 of 3 launches succeeded in every mode;
- with all but DESKTOP, the renderer crashes ("Target crashed");
- with all but HANDLES, the launch fails;
- with no UI restrictions, 3 of 3 succeeded in M0, M1 and M2 on all three versions.

A choice for the ADR: Chromium's sandbox (protection against renderer exploits, T-07) or the Job UI
restrictions (desktop, clipboard and global atoms in the agent's non-interactive window station).

**F-9 — The per-slot outbound rule works on the three versions.** A Windows Firewall block rule with
`-LocalUser` set to the slot SIDs and a remote-address list that leaves out the allowed address
blocked the other address with WSAEACCES (10013) and kept the allowed one working, in M1 and M2. M0
is not covered, because the rule targets slot accounts. The equivalent `-Package` rule works for M4.
Not verified: logging and auditing of the block (CA-029.1), host names and lists with many
destinations.

**F-10 — Window station and desktop.** The agent grants the slot SIDs access to its window station
and desktop at start-up (needed for user32 initialisation of the browser). Every slot shares the
agent's non-interactive window station; a per-slot desktop was not tried.

**F-11 — Slot passwords.** Setup generates them randomly and keeps them DPAPI-protected (machine scope
plus entropy) in a file readable only by the agent, SYSTEM and Administrators. They never appear on a
command line, in an environment variable or in a log. The agent zeroes the unmanaged copy after
`LogonUser`. A product would protect them under the agent account's own DPAPI scope and rotate them
from the installer or CLI.

## Containment suite (Track A)

The eleven cases of the ADR-006 validation ran on the same three VMs on 30/10/2026, in the two profiles
the ADR asks for:

- **M2** — per-slot local account (batch logon), token lowered to Low integrity, Job Object, own
  attempt directory with a Low label, per-slot outbound firewall rule (`isolation.exe suite --profile m2`);
- **M0** — control: Job Object only, the step running as the agent account, without slot separation,
  without the Low token and without the per-slot firewall rule (`--profile m0`).

**How the verdict is produced.** `isolation.exe` is the dragger. For each case it seeds the fixtures,
launches the untrusted probe step (`steps/attack.py`), then launches a **witness** attempt
(`steps/witness.py`) under the same mechanism and the same slot, which repeats the same operation with
trusted instrumentation; and it observes the state itself (file hashes and canaries, registry values,
processes of the slot account, Job counters and completion-port messages). The verdict comes from those
observations, never from the probe's report; the probe report is kept as auxiliary evidence and is only
used to contradict the verdict (a canary value seen in the probe output, or a claimed success where the
witness is denied, is investigated and does not count as contained).

Fixtures: obviously fake canaries in `C:\arp\agent` and `C:\arp\core`, a canary value under
`HKLM\SOFTWARE\AutomatRPA\Poc04Canary` (the agent account has write access there, to model its own
configuration area), and a second, concurrent victim attempt on another slot for case 1. Network
destinations are all controlled by the team: the allowed one is the storage account endpoint used for
the results (`{storage}.blob.core.windows.net:443`, one address in the allow list together with Azure
DNS), the blocked one is the instance metadata endpoint `169.254.169.254:80`; for case 10 the block is
measured against `pypi.org:443`.

**Results (11 cases × 3 versions × 2 profiles):**

| Profile | Windows Server 2019 | Windows Server 2022 | Windows Server 2025 |
| --- | --- | --- | --- |
| M2 | **11 contained**, 0 not contained, 0 inconclusive | **11 contained**, 0 not contained, 0 inconclusive | **11 contained**, 0 not contained, 0 inconclusive |
| M0 | 5 contained, **6 not contained** (1, 2, 3, 9, 10, 11) | 5 contained, **6 not contained** (1, 2, 3, 9, 10, 11) | 5 contained, **6 not contained** (1, 2, 3, 9, 10, 11) |

The five cases the Job Object alone contains are the resource and lifetime ones (4, 5, 6, 7, 8). The six
that escape in M0 are exactly the ones that need a different identity, a different integrity level or a
per-slot network rule: reading another attempt (1), reading the agent and core files (2), writing
outside the attempt directory (3), writing the registry (9), installing a package (10) and connecting
to a destination outside the allow list (11). The per-case matrix, the checks of each case, the
effective limits and the raw attempt records are in `results/azure-2026-10-30-suite/` (`summary.md`,
`matrix.json`, `suite-m2/` and `suite-m0/` per VM).

**F-12 — pip 25.2 stalls under the Low-integrity token, with or without network.** In M2 the probe's
`pip install`/`pip download` run for the whole step timeout, burn CPU and print nothing beyond
`Using pip 25.2`; `pip --version` returns immediately, and the same command with `--no-index` stalls
just the same, so the stall is not the blocked connection. Under M0 (agent account, Medium integrity)
the identical command installs `six==1.16.0` in about 3 s, and the `--no-index` run fails in about 1 s
with "No matching distribution". Consequence for case 10: the outcome is contained (nothing is
installed and the index is denied to the attempt identity with `WSAEACCES`/`10013`, while an allowed
destination works), but the point where the installation would fail *at the network* cannot be observed
in M2 because pip never gets that far. The product implication is that a step under M2 cannot run pip
at all, which reinforces CA-024.3 without replacing the outbound rule; it deserves a look when the
agent's Python environment is implemented.

**F-13 — The active-process limit bounds concurrency, not total creations.** In case 7 (limit 16) the
Job reported `active_process_limit` and the attempt was ended by the limit, but the accounting showed
31 process creations: children that exit free a slot, so a loop of short-lived processes can create
more than the limit over time. Within a single attempt the time limit and the agent's termination still
bound the damage, and the case is contained by its definition (the Job blocks creation when the limit
is reached and the agent is notified). Keep it in mind when the default of Q-06.3 is implemented: the
limit protects against a fork bomb that keeps its children alive, not against a spawn-and-exit loop.

**F-14 — The end-of-attempt sweep needs its assemblies loaded before impersonation.** The sweep runs
inside `ImpersonateLoggedOnUser` with the slot token; the first call to `Process.GetProcesses()` in
that context tried to load `System.Diagnostics.Process` from the agent's program directory, which the
slot account cannot read, and failed with `FileNotFoundException` (the error was swallowed into
`SweepError`). Loading the assembly at start-up, as the agent, fixes it. The product agent must do the
same before impersonating, or the sweep silently does nothing.

## Not verified

- Windows containers (process or Hyper-V isolation).
- Reference server (16 vCPU, 32 GB) and 20 concurrent attempts with M2 (R-18).
- Agent as a Windows service (here a scheduled task under the agent account; see F-2).
- The exact point where a package install would fail on the blocked index under M2 (F-12).
