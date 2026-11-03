# PoC-08 — vault cipher and master-key protection (ADR-012)

Disposable prototype (DEC-50) for ADR-012:

- an envelope-encrypted vault in SQLite;
- a master key protected by a non-exportable CNG machine key that only the core's service account and SYSTEM can use;
- a recovery key for restores;
- rotation without downtime.

It is never merged and never referenced by product code. Results and conclusions are in [`FINDINGS.md`](FINDINGS.md).

## Contents

| Path | What it is |
| --- | --- |
| `src/Poc.Vault` | `Vault.cs` holds the format, put and get, master-key rotation, pending protectors, restore and backup. `Protectors.cs` holds the CNG RSA machine key (software KSP or TPM), DPAPI machine and user scope, the Linux file stand-in and AES-GCM. `Recovery.cs` holds the recovery key pair and the encrypted PKCS#8 file |
| `src/Poc.Vault.Cli` | `arp-vault-poc`. Commands: `init`, `probe`, `put`, `get` (prints a SHA-256, never a value), `rotate`, `protector-add`, `protector-activate`, `restore`, `backup`, `hashes`, `exports` and `suite` (cases V1 to V10). `service` runs it as a Windows service |
| `scripts/azure/` | Provisions three Windows Server VMs with a vTPM, packages the CLI, then runs `phase1.ps1` (identities, protectors, suite) and `phase2.ps1` (restore of another VM's backup), collects the results and tears everything down |
| `results/` | Raw results: `linux/`, plus `azure-2026-11-03/<vm>/` and `<vm>-restore/` |

Secrets, passphrases and accounts are fake. No vault file, recovery file or key is committed.

## Run on Linux

```sh
dotnet build Poc8.slnx -c Release
src/Poc.Vault.Cli/bin/Release/net10.0/arp-vault-poc suite --work /tmp/poc08 --secrets 1000
```

## Run on Windows Server (Azure)

```sh
bash scripts/azure/provision.sh
DOTNET=~/.dotnet/dotnet bash scripts/azure/package.sh
for vm in ws2019 ws2022 ws2025; do bash scripts/azure/remote.sh $vm phase1.ps1 & done; wait
bash scripts/azure/remote.sh ws2022 phase2.ps1 FROM=ws2019 &
bash scripts/azure/remote.sh ws2025 phase2.ps1 FROM=ws2022 &
bash scripts/azure/remote.sh ws2019 phase2.ps1 FROM=ws2025; wait
bash scripts/azure/fetch-results.sh /tmp/poc08-results
bash scripts/azure/teardown.sh
```
