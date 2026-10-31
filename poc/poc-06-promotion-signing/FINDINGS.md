# PoC-06 findings — promotion package signing (ADR-010)

Disposable prototype (DEC-50) for the ADR-010 proposal: a ZIP with `manifest.json` (SHA-256 of every file)
signed in a DSSE envelope with ECDSA P-256/SHA-256, a non-exportable CNG machine key used by the core's
service account, origins pinned by public key through the local CLI, and a defensive import. Run on
31/10/2026 on Linux (sandbox, 4 vCPU) and on Azure Windows Server 2019 (10.0.17763), 2022 (10.0.20348) and
2025 (10.0.26100), Standard_B2s_v2 (2 vCPU, 8 GB), Trusted Launch with vTPM. All data, users, credentials
and secrets are fake. Raw results are in `results/`. Packages, public keys and the throwaway Linux private
keys were not committed.

## Summary by validation item

| Item | Result | Where |
| --- | --- | --- |
| 1. Export and import, same content hash (CA-027.4) | Pass on Linux and on the three Windows versions | suite `export-import`, `content-hash-equal` |
| 2. Non-exportable CNG key, used by a service virtual account, refused to another account, export fails | Pass on 2019, 2022 and 2025; one change needed for rotation (F-2) | `probe-*.json`, `export-*.json`, `rotation*/` |
| 3. Tampering, each refused with the right reason | 38 tampering cases refused with the expected reason, covering the 10 kinds the ADR lists and more (F-5 to F-8); 50 refusals and 63/63 suite cases in total, on every system and key provider | suite `cases` |
| 4. Repetition creates no version | Pass | suite, phase 2 |
| 5. Rotation and removal | Pass for the format and the trust store; deleting the retired key needs full control for the service (F-2) | suite, phase 2, `rotation*/` |
| 6. External verification without house code | Pass: OpenSSL, jq, sha256sum and unzip verify the packages, including the 9 signed on Windows (software KSP and TPM), and refuse the tampered ones | `scripts/interop.sh`, `results/linux/interop.txt`, `results/azure-2026-10-31/interop-windows-packages.txt` |
| 7. Windows Server 2019, 2022 and 2025, sign on one and verify on another; TPM | Pass: every VM verified the 9 packages of the three VMs; the Linux CLI also imported them. vTPM keys work on the three versions | `phase2/phase2.json`, `linux-imports-windows-packages.txt` |
| 8. Time to sign and verify a 50 MB package | Import 153–161 ms on Windows (2 vCPU), 346 ms on Linux; the signature itself is under 4 ms | F-15 |

## Findings

### F-1 The CNG key works as ADR-010 option I, on the three versions

The key is created by the local administrator's CLI with `CngKeyCreationOptions.MachineKey`,
`ExportPolicy = None`, `KeyUsage = Signing` and a protected DACL set at creation through the
`Security Descr` property (`DACL_SECURITY_INFORMATION`): SYSTEM full control, the service SID
(`NT SERVICE\PocCore`, `S-1-5-80-…`) read. Same results on 2019, 2022 and 2025:

| Account | Open the key | Sign | Export the private key |
| --- | --- | --- | --- |
| Core service, virtual account, not an administrator | ok | ok | refused, 6 ways (`EccPrivateBlob`, `Pkcs8PrivateBlob`, `OpaqueTransportBlob`, `ExportParameters(true)`, `ExportPkcs8PrivateKey`, `ExportEncryptedPkcs8PrivateKey`) |
| Standard local user | refused (`Keyset does not exist`) | — | — |
| Local administrator, elevated | refused (`Keyset does not exist`) | — | — |
| SYSTEM | ok | ok | refused, same 6 ways |

- A virtual service account needs no password and no privilege. The service in the PoC is a minimal host
  (P/Invoke to `StartServiceCtrlDispatcher`, no package).
- The administrator cannot use the key without changing its DACL first. Taking ownership was not tested.
  This is the T-14 case ADR-010 accepts: a Windows administrator controls the installation by design.
- **CNG reports a denied open as `Keyset does not exist` (NTE_BAD_KEYSET),** not as access denied. Only the
  TPM provider says `Access denied`. The product's messages must say "key not found or no access" and must not
  conclude that the key is gone (F-2: the PoC itself got this wrong at first).

### F-2 Deleting the retired key needs full control for the service

After `key rotate`, the CLI tried to delete the old key. Variants tested on the three versions:

| DACL of the key | Retired key deleted by the admin's CLI | by the service |
| --- | --- | --- |
| SYSTEM GA, service GR (ADR default) | no (`Keyset does not exist`) | no (`Access is denied`) |
| plus Administrators SD (delete) | no | no |
| service GR + SD | no | no |
| plus Administrators SD + RC + WD | no | no |
| **service GA** | no | **yes** |

With GA, the service still cannot export the key. Setting the `Export Policy` property to allow plaintext
export is refused (`Key not valid for use in specified state`), and every export stays refused. This is round
3, run on the three versions. Opening the key needs read access, and the software KSP does not let a
delete-only ACE open it.

**Recommendation (adjusts ADR-010 rule 3):** the service account gets full control on its own key (still
not exportable). The core deletes retired keys. The CLI's `key rotate` creates the new key and marks the old
one retired, and the core service deletes it when it next starts or on request. Without this, a retired key
would stay usable by the service until someone with SYSTEM rights removed it. The other path, the CLI
deleting as SYSTEM, would need a privileged helper, which the core does not have.

### F-3 The public key is recorded at creation

The administrator's CLI cannot open the key (F-1), so `key export-public` cannot read the public key from
CNG. The PoC records the SubjectPublicKeyInfo in the installation configuration when the key is created.
Being public, it needs no protection against reading, but it does need protection against replacement. If
someone swapped it, the fingerprint printed at the origin would be the wrong one. **Recommendation:** the
core service checks, at start and before exporting the public key, that the recorded SPKI matches the key it
signs with.

### F-4 The algorithm comes from the pinned key, not from an envelope field

DSSE has no algorithm field: a signature is only `keyid` and `sig`. The verifier uses the algorithm of the
pinned public key (the SPKI says ECDSA P-256) and refuses any other key size. Taking the algorithm from the
package would reopen the JWS `alg` confusion. **Adjustment to ADR-010 (decision item 2):** the algorithm is
identified by the format version (`payloadType` `…promotion.v1+json` means ECDSA P-256/SHA-256) and by the
pinned key, not by a field in the envelope. A move to ML-DSA is a new `payloadType` (v2) and a new pinned
key.

### F-5 `manifest.json` and the signed payload must be byte-identical

The DSSE envelope already carries the manifest (base64 payload). The readable `manifest.json` in the ZIP is
a second copy. The importer reads only the signed payload and refuses the package if the copy differs
(`manifest-mismatch`). Cases: the manifest edited with its hashes recomputed, and another package's
signature.

### F-6 Strict JSON closes parser-differential gaps

The envelope, the manifest and the origin key file are parsed with:

- duplicate members refused, using `.NET 10` `JsonDocumentOptions.AllowDuplicateProperties = false`
  (`System.Text.Json` keeps the last value by default);
- no BOM, strict UTF-8, no comments or trailing commas, depth ≤ 16;
- only the known members;
- standard base64 without whitespace (`Convert.FromBase64String` accepts whitespace).

A manifest with a duplicate member is refused even when correctly signed: a second parser could read the
other value.

### F-7 The ZIP is checked before `ZipArchive` reads it

| Check | Why |
| --- | --- |
| End-of-central-directory record exactly in the last 22 bytes, no comment, no ZIP64, single disk, central directory ending at the EOCD, entry count ≤ limit + 2 | Refuses trailing or prepended data (self-extractor style), comments and huge entry lists before .NET builds its entry list |
| Names: `[A-Za-z0-9._-/]` only, no empty, `.` or `..` segment, no leading `/`, no segment ending in `.`, no Windows device name (`CON`, `NUL`, `COM1`…), length ≤ 240 | Covers `..`, absolute paths, drive letters and `\` (refused by the alphabet), alternate data streams (`:`), names Windows rewrites, and lookalike Unicode |
| Duplicates compared without case | `MAIN.PY` and `main.py` are the same file on NTFS |
| No directory entry, no symbolic link (Unix mode in the external attributes), only regular files | |
| Sum of declared sizes ≤ 200 MB, each entry read with a bound and the size checked against the manifest | Decompression bomb (300 MB of zeros, refused) and a declared size that lies (refused) |

### F-8 The manifest's origin must match the pinned origin of the signing key

A correctly signed manifest that names another installation is refused (`origin-mismatch`). Without this, a
key pinned for origin A could sign packages that the audit trail would attribute to origin B.

### F-9 Repetition is decided by flow, version and content hash, across origins

- The same package id, or the same flow version with the same content hash, creates no version
  (`already-imported`, still audited).
- The same flow version with other content is refused (`version-conflict`).
- The signature is always verified first: a known package from a removed key is refused (`removed-key`).

**Open point for implementation:** in phase 2 the three VMs exported identical content. Each production
installation accepted the first one and treated the others as already imported, although they came from
other origins. The flow id namespace is global per installation. Whether two origins may publish the same
flow id is a product rule to state in RF-027. The safe default is `version-conflict` for different content
and no new version for identical content, as in the PoC.

### F-10 Rotation and removal behave as ADR-010 says

On Linux and on the three VMs:

- a new key is refused until pinned (`unknown-key`);
- once pinned under the same origin, it is accepted;
- after the old key is removed, packages it signed are refused (`removed-key`), including one already
  imported;
- versions already imported stay intact and keep the id of the key that signed them.

### F-11 ECDSA signature malleability is harmless here

`(r, n − s)` is also a valid signature. Nothing is keyed on the signature bytes (repetition uses the
package id and the content hash), so a malleated signature on a known package gives `already-imported`.

### F-12 The export's secret scan is a backstop

The export refuses content that contains the value of any credential of the origin's vault, in UTF-8 or
UTF-16 (`secret-in-content`). The message names the file and the credential, never the value. It is a
backstop: RF-011 still rests on credentials being referenced by name.

### F-13 External verification needs only standard tools

`scripts/interop.sh` verifies a package with unzip, jq, base64, OpenSSL 3.0 and sha256sum. It rebuilds the
PAE, checks the ECDSA signature with the origin's PEM, computes the key id as the SHA-256 of the DER SPKI,
checks each file's hash, refuses extra or missing files and recomputes the content hash. The content hash is
defined as the SHA-256 of `sha256sum` output sorted by path, so any tool can recompute it. The 9 packages
signed on Windows (software KSP and vTPM, three versions) verify. The tampered packages (a changed byte, or a
new payload with the old signature) and a key from another origin are refused.

### F-14 TPM (vTPM) works as an installation option

The `Microsoft Platform Crypto Provider` creates ECDSA P-256 machine keys on the vTPM of the three versions:

- the same DACL applies;
- the export-policy property must not be set (the provider refuses it, and TPM keys are never exportable);
- a standard user gets `Access denied`;
- signing takes 3.3–3.5 ms, against 0.20–0.25 ms in software; verification is the same;
- the full suite passes with the TPM key.

A TPM key cannot move to another machine, which is the same as ADR-010's no-backup rule.

### F-15 Measurements

Median of 5 runs (3 for TPM), reference project plus 50 MB of incompressible data in 55 files, and a
project with 10 000 files. Windows: Standard_B2s_v2 (2 vCPU). Linux: sandbox (4 vCPU).

| System, key | Sign | Verify | 50 MB export | 50 MB import | 10 000 files export | 10 000 files import |
| --- | --- | --- | --- | --- | --- | --- |
| Linux, in memory | 0.07 ms | 0.47 ms | 1 762 ms | 346 ms | 420 ms | 350 ms |
| WS 2019, software KSP | 0.25 ms | 0.47 ms | 1 560 ms | 160 ms | 4 730 ms | 190 ms |
| WS 2019, TPM | 3.28 ms | 0.63 ms | 1 659 ms | 159 ms | 4 736 ms | 223 ms |
| WS 2022, software KSP | 0.25 ms | 0.56 ms | 1 545 ms | 156 ms | 4 427 ms | 180 ms |
| WS 2022, TPM | 3.36 ms | 0.63 ms | 1 588 ms | 153 ms | 4 406 ms | 189 ms |
| WS 2025, software KSP | 0.20 ms | 0.42 ms | 1 645 ms | 161 ms | 4 874 ms | 183 ms |
| WS 2025, TPM | 3.45 ms | 0.59 ms | 1 719 ms | 161 ms | 4 940 ms | 186 ms |

- The 50 MB import is SHA-256 of the whole ZIP for the audit trail (~80 ms) plus the file hashes (~70 ms).
  The signature check is about 1 ms.
- The export time is mostly Deflate at the optimal level over incompressible data. Storing
  already-compressed files without compression would cut it.
- On Windows, the 10 000-file export is dominated by opening small files.
- The provisional limits of Q-10.7 (100 MB, 10 000 files) are comfortable. The PoC added two bounds, both
  configurable: 200 MB uncompressed in total and 8 MB for the manifest.

### F-16 Smaller points

- The fingerprint check must normalize carefully. The PoC first extracted the hex digits from the typed
  text, so the `a` in `sha256:` was counted. The CLI now strips the prefix and spaces and compares the rest
  exactly.
- A standard local user needs the batch logon right to run a scheduled task (test harness only, as in
  PoC-05).
- The `az vm run-command` client lost its connection once (connection reset) while the command finished on
  the VM. The phase was run again.

## What this changes in ADR-010

1. Rule 3 (key): the service account gets full control on its key, still not exportable (F-2). The core
   deletes retired keys. The public key is recorded at creation and checked by the core (F-3).
2. Decision item 2 (algorithm): identified by the format version and by the pinned key; the envelope has no
   algorithm field (F-4).
3. Decision item 5 (import): add the ZIP checks of F-7, strict JSON (F-6), payload equal to `manifest.json`
   (F-5) and origin binding (F-8). Add the bounds on uncompressed size and manifest size to Q-10.7.
4. Messages: a denied CNG open reads as "not found" (F-1).
5. RF-027 (proposal for the maintainers): state whether two origins may publish the same flow id (F-9).

Nothing in the "what would reopen the decision" list happened: the non-exportable key is usable by a service
account without privilege, the envelope verifies with standard tools, and no PKI integration was asked for.
