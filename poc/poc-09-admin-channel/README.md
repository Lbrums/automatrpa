# PoC-09 — local administration channel between the CLI and the core (ADR-013)

Disposable prototype (DEC-50) for ADR-013. It answers Q-DM.2 of the data model: how does the local-admin CLI
(RF-018) reach the core, which is the single writer (AP-04) and the only process that can open the vault's
master key (ADR-012)?

The prototype is a named pipe served by the core's Windows service, with HTTP/2 and gRPC on top (the stack
of ADR-007). The core authorizes each call from the operating-system identity of the pipe client: an
elevated administrator or SYSTEM, never a remote client. The CLI checks that the pipe is served by the core's
service before it sends anything.

It is never merged and never referenced by product code. Results and conclusions are in
[`FINDINGS.md`](FINDINGS.md).

## Contents

| Path | What it is |
| --- | --- |
| `src/Poc.Admin` | `arp-admin-poc`. `serve` and `service` (Windows service) run the core side; `client whoami`, `rotate`, `submit` and `bench` run the CLI side. `Server.cs` holds the pipe host, the DACL options and the caller identity; `Client.cs` holds the server check and the commands; `Win32.cs` holds the P/Invoke calls .NET does not wrap |
| `scripts/azure/` | Provisions three Windows Server VMs, packages the exe, runs `phase1.ps1` (identities, DACLs, WinRM, exclusive command, secret payload, latency, core stopped) and `phase2.ps1` (a client on another VM over SMB), collects the results and tears everything down |
| `results/` | Raw results: `linux/` (Unix socket, development stand-in) and `azure-2026-11-04/<vm>/` |

Accounts and values are fake. No password, key or secret is committed.

## Run on Linux (Unix socket, development only)

```sh
dotnet publish src/Poc.Admin -c Release -r linux-x64 --self-contained -o /tmp/poc09-pub
/tmp/poc09-pub/arp-admin-poc serve --endpoint /tmp/poc09/run/admin.sock --audit /tmp/poc09/audit.jsonl &
/tmp/poc09-pub/arp-admin-poc client whoami --endpoint /tmp/poc09/run/admin.sock
```

## Run on Windows Server (Azure)

```sh
bash scripts/azure/provision.sh
DOTNET=~/.dotnet/dotnet bash scripts/azure/package.sh
bash scripts/azure/run-all.sh
bash scripts/azure/fetch-results.sh /tmp/poc09-results
bash scripts/azure/teardown.sh
```
