# PoC-08 findings — vault cipher and master-key protection (ADR-012)

Disposable prototype (DEC-50). Runs on 2026-11-03: Linux (sandbox, file protector stand-in) and Azure
Windows Server 2019 (10.0.17763), 2022 (10.0.20348) and 2025 (10.0.26100), `Standard_B2s_v2` (2 vCPU) with
Trusted Launch vTPM. Raw results are in `results/`. Every secret, passphrase and account is fake.

## What was built

- **Key hierarchy:**
  - A **protector** wraps the **master key** (AES-256, one active).
  - The master key wraps one **data key** per secret version (AES-256-GCM).
  - The data key encrypts the **value** (AES-256-GCM).
  - The associated data binds every blob to the vault, secret, version, environment, kind and master key.
- **Protectors compared:**
  - A: a CNG RSA machine key, not exportable. Software KSP RSA-3072, or TPM RSA-2048. The DACL grants only the service account and SYSTEM.
  - B: DPAPI, machine scope.
  - C: DPAPI, user scope of the service's virtual account.
  - Linux: a file stand-in, for tests only.
- **Recovery key:** an RSA-3072 key pair created at setup.
  - The vault keeps a recovery copy of each master key, wrapped with the public key.
  - The private key leaves the server once, as an encrypted PKCS#8 file (PBKDF2-HMAC-SHA256, 600 000 iterations, AES-256-CBC). It is opened with a passphrase that arrives on stdin.
- **Operations:**
  - setup;
  - put and get;
  - master-key rotation: re-wraps the data keys in one transaction;
  - pending protector added by the administrator, then activated by the core;
  - restore from a backup with the recovery key;
  - online backup.
- **Dependencies:** the only package is `Microsoft.Data.Sqlite` 10.0.12 (MIT), the driver the product already uses (ADR-004). AES-GCM, RSA-OAEP, PBKDF2 and CNG come from the .NET 10 base library, and DPAPI is reached by P/Invoke.

## Suite results

18 cases, 0 failures on each platform:

- Linux: file protector, 1 000 and 10 000 secrets.
- Each of the three Windows versions: CNG protector with 1 000 and 10 000 secrets, and TPM protector with 1 000 secrets.

| Case | What it checks | Result |
| --- | --- | --- |
| V1 | Round trip of the seven kinds of RF-011 (plus the second factor) | Pass everywhere |
| V2 | CA-011.2: `vault.db`, `-wal` and `-shm` contain no value, in UTF-8 or UTF-16 | 0 hits everywhere |
| V3 / V3c | Replacing a secret leaves no copy of the old ciphertext with `secure_delete`. The control without it leaves one | Pass / control confirmed |
| V4 / V4b / V4c | Six tamperings refused by the GCM tag (bit flip, swapped value, swapped data key, environment, kind, version); a master key wrapped for another vault refused | Pass everywhere |
| V5a | Latency | Get p50 16–20 µs and p99 21–42 µs on Windows. Put 2.4–8.2 ms on Windows (`synchronous=FULL`, one fsync per write), 0.3–0.5 ms on Linux |
| V5b | CA-011.5: rotation with four concurrent readers | 0 failures in 65 000 to 136 000 reads per run. Rotating 10 000 secrets: 0.32–0.43 s on Windows (CNG), 0.53 s on Linux |
| V5c / V5d | After rotation every row uses the new key; the old key is retired, keeps its recovery copy and has no wrap; restart opens everything | Pass |
| V6 / V6b | Process killed (FailFast) halfway through the rotation transaction: the old key stays active, `integrity_check` is ok, all values open; the next rotation completes | Pass everywhere |
| V7a / V7b | Restore with the same recovery key on a server where the protector does not exist, from backups taken before and after a rotation; wrong passphrase refused | Pass |
| V8 | A pending protector is activated by the core and the old one retired | Pass |
| V9 | The recovery file is encrypted PKCS#8 and does not open without the passphrase; passphrases under 16 characters are refused | Pass. Opening takes 150–210 ms on Windows |
| V10 | Opening the vault (unwrapping the master key) | Median 6.3–9.2 ms with CNG, 34.5–35.2 ms with TPM |

## Findings

- **F-1. The CNG protector (option A) holds on all three versions.**
  - The service account and SYSTEM unwrap the master key.
  - A standard user gets `Keyset does not exist` with the software KSP and `Access denied` with the TPM.
  - The elevated local administrator is refused the same way, because it is not in the DACL.
  - These refusals came from the key alone: the vault file was deliberately left writable by Users.
  - The administrator owns the key and could rewrite its DACL. Administrators are inside the trust boundary, as in ADR-010.
- **F-2. DPAPI machine scope (option B) is unfit.**
  - Every account on the machine unwrapped the master key on all three versions: the standard user, the administrator, SYSTEM and the service.
  - Under it, any account that reads the file, a slot account included (ADR-006), reads every secret. The file ACL would be the only barrier.
- **F-3. DPAPI user scope of the virtual account (option C) works, with costs.**
  - Only the service unwrapped the key. SYSTEM, the administrator and the standard user were refused on all three versions.
  - The setup must run inside the service, so the administrator's CLI cannot create the vault.
  - There is no TPM or HSM option.
  - The key depends on the DPAPI material of the service's profile.
  - It is a second key-management path, beside the CNG keys of ADR-010.
- **F-4. The private key cannot be exported.** Five ways to export it failed on all three versions, and the export policy reads `None`.
- **F-5. Rotation needs no downtime and is crash-safe.**
  - The data keys are re-wrapped in one SQLite transaction, and the values are never re-encrypted.
  - Readers keep the retired key in memory for a grace period, so a read that started before the commit still succeeds.
  - A rotation is about 30–40 ms per 1 000 secrets with CNG.
  - With the TPM protector it takes 98–279 ms for 1 000 secrets, because the TPM wraps the new master key.
- **F-6. Opening the vault is cheap.** It happens once, when the core starts: under 10 ms with CNG and about 35 ms with the TPM. The CLI probe, including process start, took 41–111 ms.
- **F-7. Writes cost a few milliseconds on Windows** (one fsync per transaction). Secret writes are rare (RF-011), so no batching is needed.
- **F-8. `secure_delete` must stay on.**
  - Deleting the data key already makes an old value unreadable: crypto-shredding.
  - Without `secure_delete`, the old ciphertext stays in free pages (V3c). Keeping it on is defense in depth for definitive erasure (RNF-016).
- **F-9. Restore on a clean server works across versions** (2025 to 2019, 2019 to 2022, 2022 to 2025). The service on the target saw the same five values, compared by SHA-256.
  - Before the restore, the backup did not open there (`Keyset does not exist`).
  - A wrong passphrase was refused.
  - After the restore, a standard user was still refused, and a rotation succeeded.
  - The recovery file and passphrase came from the origin.
- **F-10. A recovery copy per master key makes rotation hands-free.**
  - The core writes the copy with the recovery public key, so no passphrase reaches the core.
  - Older backups stay restorable with the same recovery key (V7a and V7b).
  - Replacing the recovery key re-wraps the copies of the live master keys. That command is not prototyped.
- **F-11. Only the core can rotate or activate a protector.** The administrator's CLI cannot unwrap the master key (`rotate` as administrator: `Keyset does not exist`).
  - The RF-018 commands for master-key rotation and protector change therefore reach the core through the local administration channel.
  - That channel still has no ADR (Q-DM.2 of the data model). This is an input to that ADR, not a gap in this one.
- **F-12. An interrupted run leaves an orphan CNG key.** The first, aborted run on WS 2019 left `AutomatRPA-Vault-p-e5eb6b45` in the machine key store.
  - The product needs a diagnostic (RF-018 "diagnóstico") that lists vault keys not referenced by the vault.
  - The vault should record a protector before relying on it.
- **F-13. SQLite in WAL mode needs write access to `-shm` even to read.** The vault directory must grant the service modify and give no other account access (only SYSTEM and Administrators besides).
- **F-14. Memory protection is limited.**
  - Keys live in pinned arrays and are zeroed on dispose, and values are `byte[]` zeroed after use.
  - .NET cannot guarantee that no copy survives (GC, strings).
  - SYSTEM and administrators can dump the core's memory, which is inside the trust boundary.
  - Masking values in logs (CA-011.4) is the agent's job and is not covered here.
- **F-15. PoC shortcut, not for the product.** A Windows service has no stdin, so the remote scripts passed fake values to commands run inside the service through a file they deleted afterwards (`--stdin-file`). In the product, values reach the core only through the API, and the recovery passphrase only reaches the administrator's CLI.

## Not verified

- An HSM vendor's KSP, which is the same CNG interface as the TPM.
- A domain-joined server, a gMSA service account and a failover between servers.
- Load beyond 10 000 secrets.
- Long-term TPM behaviour (clearing the TPM, firmware updates). Restore covers the loss of the TPM key.
- The local administration channel (Q-DM.2).
