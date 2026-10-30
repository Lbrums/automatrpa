# PoC-04 — Windows execution isolation (ADR-006), work in progress

Disposable prototype (DEC-50); never merged or referenced by product code.

Compares four mechanisms for running a step attempt on Windows Server:

| Id | Mechanism |
| --- | --- |
| M0 | Job Object only (step runs as the agent account) |
| M1 | Job Object + one low-privilege local account per slot |
| M2 | M1 + Low integrity token |
| M3 | M1 + per-slot AppContainer |

State: launcher library (`src/Poc.Isolation`) compiles for `net10.0-windows`; nothing has run on
Windows yet. `steps/hello.py` and `steps/browser.py` measure interpreter and Chromium start-up cost.
The Track A violation suite is not part of this branch (see DEC-60, DEC-66).
