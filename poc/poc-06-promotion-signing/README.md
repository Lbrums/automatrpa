# PoC-06 — promotion package signing (ADR-010)

Disposable prototype (DEC-50) for ADR-010: promotion packages signed with a DSSE envelope (ECDSA P-256),
a non-exportable CNG machine key used by the core's service account, origins pinned by public key, and a
defensive import. Never merged, never referenced by product code. Results and conclusions are in
[`FINDINGS.md`](FINDINGS.md).

## Contents

| Path | What it is |
| --- | --- |
| `src/Poc.Signing` | Format and logic: DSSE PAE, envelope and strict JSON (`Dsse.cs`), manifest and export (`Package.cs`), import in the ADR-010 order (`Importer.cs`), keys (`Keys.cs`: in-memory stand-in on Linux, CNG machine key on Windows), local CLI operations (`Admin.cs`), simulated installation and audit trail (`Installation.cs`), fake fixtures (`Fixtures.cs`) |
| `src/Poc.Signing.Cli` | `arp-poc`: `init`, `project`, `key create/rotate/export-public/delete-retired/probe`, `export`, `import`, `origin add/remove/list`, `versions`; `service` runs it as a Windows service (P/Invoke, no package) |
| `src/Poc.Signing.Suite` | `suite`: validation items 1, 3, 4, 5 and 8 (63 cases plus measurements) with a key from the chosen provider |
| `scripts/interop.sh` | Item 6: verifies a package with unzip, jq, base64, OpenSSL and sha256sum only |
| `scripts/azure/` | Provision three Windows Server VMs with vTPM, package, run `phase1.ps1` (origin), `phase2.ps1` (production, cross-version), `rotation.ps1` (DACL variants), collect, tear down |
| `results/` | Raw results: `linux/`, `azure-2026-10-31/<vm>/` (phase 1, `phase2/`, `rotation/`, `rotation2/`, `rotation3/`), external verification logs |

No package dependency: ECDSA, CNG, SHA-256, ZIP and JSON come from the .NET 10 base library. All data,
users, credentials and secrets are fake. Packages, public keys and the throwaway Linux private keys are not
committed.

## Run on Linux

```sh
dotnet build Poc6.slnx -c Release
dotnet src/Poc.Signing.Suite/bin/Release/net10.0/suite.dll --work /tmp/poc06 --out results/raw --measure-runs 5 --label linux
bash scripts/interop.sh results/raw/interop/good.zip results/raw/interop/origin.pem
```

## Run on Windows Server (Azure)

```sh
bash scripts/azure/provision.sh
DOTNET=~/.dotnet/dotnet bash scripts/azure/package.sh
for vm in ws2019 ws2022 ws2025; do bash scripts/azure/remote.sh $vm phase1.ps1 & done; wait
for vm in ws2019 ws2022 ws2025; do bash scripts/azure/remote.sh $vm phase2.ps1 & done; wait
for r in '' 2 3; do for vm in ws2019 ws2022 ws2025; do bash scripts/azure/remote.sh $vm rotation.ps1 ROUND=$r & done; wait; done
bash scripts/azure/fetch-results.sh results/raw/azure
bash scripts/azure/teardown.sh
```

Round 1 of `rotation.ps1` is `ROUND=` (empty) and writes `rotation/`; rounds 2 and 3 write `rotation2/` and `rotation3/`.
