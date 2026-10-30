# PoC-04 findings — Windows execution isolation (ADR-006)

Run on Azure, 30/10/2026, Windows Server 2019 (17763), 2022 (20348) and 2025 (26100), one
`Standard_B2s_v2` VM each (2 vCPU, 8 GB, Intel Xeon Platinum 8370C, burstable), Microsoft Defender
real-time protection on, .NET 10.0.13, Python 3.13.7, Playwright 1.64.0 (Chromium headless shell
1248). Raw data in `results/azure-2026-10-30/<vm>/`; summary in `results/azure-2026-10-30/summary.md`.

**Scope.** Function and start-up cost of each mechanism, the identity the step gets, the per-slot
outbound rule and the end-of-attempt procedure. **Not measured:** the Track A violation suite (whether
each mechanism contains the ten violations), CPU caps and job memory/process limits under load,
Windows containers, the reference server (16 vCPU) and 20 concurrent attempts.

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

## Not verified

- The Track A violation suite (DEC-60, DEC-66) against M2.
- CPU hard caps, job memory and process limits under a real step (configured, not exercised).
- Windows containers (process or Hyper-V isolation).
- Reference server (16 vCPU, 32 GB) and 20 concurrent attempts with M2 (R-18).
- Agent as a Windows service (here a scheduled task under the agent account; see F-2).
