# PoC-09 findings — local administration channel (ADR-013)

Disposable prototype (DEC-50). Runs on 2026-11-04:

- Linux (sandbox, Unix socket, development stand-in).
- Azure Windows Server 2019 (10.0.17763), 2022 (10.0.20348) and 2025 (10.0.26100), `Standard_B2s_v2`, on one subnet, with UAC on (`EnableLUA=1`).

Raw results are in `results/`. Accounts and values are fake.

## What was built

- **Core side.** A Windows service under its virtual account (`NT SERVICE\PocAdminCore`) hosts a Kestrel server bound only to the named pipe `automatrpa-admin-poc`, with HTTP/2 and gRPC on top. These are the gRPC packages and versions of ADR-007 (PoC-01). The named pipe transport and the identity APIs come from the .NET 10 shared framework.
- **Authorization.** On every call the core reads the pipe client's token at the identification level and refuses unless one of these holds:
  - the token has the Administrators group enabled, at high integrity;
  - the caller is SYSTEM.

  It writes one audit line per call (user, SID, logon kind, elevation, integrity, client process id and session, outcome) and never writes the payload.
- **Two DACL options.**
  - *Narrow:* only Administrators and SYSTEM may open the pipe.
  - *Wide:* any authenticated user may connect, and the core decides.

  In both, the service account owns the pipe and the default mandatory label applies.
- **CLI side.**
  - Before sending anything it checks the pipe's server process against the process id the SCM reports for the core's service.
  - It connects at the identification impersonation level.
  - Commands:
    - `whoami`;
    - `rotate`, a stand-in for an exclusive command that streams progress;
    - `submit`, a payload marked secret, read from stdin;
    - `bench`.
- **Linux.** The same service over a Unix socket in a 0700 directory, with the caller from `SO_PEERCRED`, accepting only `root`.

## Results

Identical on the three Windows versions unless stated.

| Case | Narrow DACL | Wide DACL |
| --- | --- | --- |
| SYSTEM | Allowed | Allowed |
| Elevated administrator (scheduled task, Highest) | Allowed | Allowed |
| Administrator in a scheduled task, Limited | **Allowed: full token** (F-2) | Allowed |
| Administrator with a filtered token (`runas /trustlevel:0x20000`, Administrators deny-only) | Refused by Windows, at open | Refused by the core, audited |
| Standard user | Refused by Windows, at open | Refused by the core, audited |
| Elevated administrator at **Low** integrity (Low-labeled executable) | Refused by Windows | Refused by Windows |
| Standard user at Low integrity | Refused by Windows | Refused by Windows |
| Client on another VM over SMB, authenticated as the target's administrator with a full token | Refused by Windows (`ERROR_INVALID_FUNCTION`) | Not run |
| Same SMB session, control: a standard pipe (`srvsvc`) on the target | Connected | — |
| CLI on the target over WinRM, from another VM (network logon, full token) | Allowed, logon `network` | Not run |

| Measure | Linux | WS 2019 | WS 2022 | WS 2025 |
| --- | --- | --- | --- | --- |
| Connect plus one call, p50 / p95 (ms, 100 runs) | 0.8 / 5.1 | 1.6 / 5.1 | 2.0 / 7.8 | 2.3 / 4.9 |
| Call on an open connection, p50 / p95 (ms, 500 runs) | 0.6 / 0.9 | 1.0 / 1.1 | 1.0 / 1.3 | 1.1 / 3.5 |
| First connection of a process (p99 of connect plus call, ms) | 114 | 158 | 281 | 143 |

Other checks, on all platforms:

- A second `rotate` while one runs is refused with `FAILED_PRECONDITION`. The first streams five progress messages about 400 ms apart.
- The fake secret sent with `submit` reached the core (its SHA-256 came back) and appears in no audit line.
- With the core stopped, the CLI reports `CoreUnreachable` after its connect timeout (about 2.1 s on Windows with the 2 s timeout), and does nothing else.
- The applied DACL, read by the core from its own pipe handle (narrow):

  ```text
  O:<core service SID>D:(A;;0x1f019f;;;SY)(A;;0x12019b;;;BA)(A;;0x1f019f;;;<core service SID>)
  ```

  The wide DACL adds `(A;;0x12019b;;;AU)`. `0x12019b` is read and write without `FILE_CREATE_PIPE_INSTANCE`: administrators and users cannot add instances to the core's pipe.

## Findings

- **F-1. Windows itself refuses, before the core, every account the narrow DACL leaves out.** This covers the standard user, the administrator with a filtered token and any Low integrity process.
  - The CLI sees `UnauthorizedAccessException`. The core never sees the attempt, so it is not in the product's audit trail (Q-13.1).
  - With the wide DACL, the core refuses the standard user and the filtered administrator and audits both. Low integrity processes stay out in both cases, because the default mandatory label blocks them even when the DACL admits them. That label is what keeps slot accounts away (ADR-006).
- **F-2. A batch logon gets no split token.** An administrator's scheduled task with "Limited" still runs with the Administrators group enabled ("default" elevation type), and the core accepts it. The filtered token that UAC gives to an administrator who did not elevate was reproduced with `runas /trustlevel:0x20000`, which has the same effect: Administrators deny-only. It is refused.
  - Consequence: "administrator of the operating system" means any process with the Administrators group enabled, from any logon kind, including scheduled tasks and services. This is the trust boundary of T-14, not a gap.
- **F-3. Remote clients are refused by the pipe, not by the network.**
  - From another VM, with an SMB session authenticated as the target's administrator holding a full token (`LocalAccountTokenFilterPolicy=1`), the core's pipe fails with `ERROR_INVALID_FUNCTION`.
  - A standard Windows pipe on the same target opens over the same session.
  - This matches .NET always creating server pipes with `PIPE_REJECT_REMOTE_CLIENTS`. The prototype did not create a pipe without that flag to compare, so the attribution to the flag is an inference from the control.
  - The core also refuses a client whose computer name is set, as a second check that was not reached.
- **F-4. WinRM works and is a local client.** The CLI runs on the server under a network logon, so the core sees the logon kind `network` and a full administrator token and accepts it.
  - For local accounts other than the built-in Administrator this needs `LocalAccountTokenFilterPolicy=1`; otherwise UAC remote restrictions filter the token.
  - Whether to accept network logons is Q-13.3. The audit records the logon kind either way.
- **F-5. The CLI's server check works and fails closed.**
  - For administrators and SYSTEM, the process serving the pipe matched the service's process id from the SCM on every call.
  - A standard user cannot query the service's status, so its check ends with "service not running" and sends nothing. Only administrators run the local commands, so this is the desired behavior.
  - Not verified here: a process other than the core holding the pipe name while the core is down. The check is designed for that case, and the product's N3 tests must cover it.
- **F-6. The identification level is enough for the core.** The core read the token (user, groups, elevation, integrity, logon kind) of clients that connected at the identification level, the CLI's default.
  - A client that asked for impersonation was also accepted, and the core logged the level.
  - The product's CLI always asks for identification, so no server can act as the administrator.
- **F-7. The core cannot read the client's executable path.** The service account cannot open an administrator's or SYSTEM's process (`OpenProcess`: access denied). The audit has the process id and the session, which is what CA-020.5 needs (the operating-system user), but not the image path.
- **F-8. The cost is negligible.**
  - A command opens one connection and makes one call: 2 to 8 ms at p95.
  - The first connection of a new process takes up to about 0.3 s (runtime and HTTP/2 setup), well below the time of the commands it carries.
- **F-9. Exclusive commands and progress work as designed.** The refusal of a concurrent exclusive command and streamed progress need nothing beyond gRPC. A real rotation (ADR-012, F-5 of PoC-08) takes under 0.5 s per 10 000 secrets, so progress matters mostly for backup and restore.
- **F-10. Core stopped.** The CLI cannot tell "core stopped" from "pipe name not present". Both end in a connect timeout, and the product's CLI reports them together. The SCM status, which an administrator can query, tells them apart.
- **F-11. Linux works as a development stand-in.** It allows `root` and refuses `nobody` at the socket directory's permissions. The rest of the behavior, including exclusive commands and the secret payload, matches Windows.

## Not verified

- A domain-joined server, domain administrators and a gMSA service account.
- SSH sessions (OpenSSH for Windows).
- A process holding the pipe name while the core is down (F-5).
- The maintenance mode, a real rotation, restore or backup through the channel.
- An agent-server channel (Q-R7.3 of the Stage 7 review).
