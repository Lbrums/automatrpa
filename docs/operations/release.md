# Release artifacts: build, SBOM and signature

Status: M8, DEC-150 and DEC-153; installers and asset names: ADR-014 and DEC-164 (proposed). Requirement: RNF-012 (signed releases, an SBOM for each release, a
reproducible build). The commands below ran on Linux; the reproducibility check also runs in the
`reproducible` job of `.github/workflows/build.yml`. The release key is in Azure Key Vault (section 4).

## 1. What a release holds

`python3 eng/release.py build --out <new folder> --version <x.y.z>` writes:

- `automatrpa-core-<version>-win-x64.zip`, `automatrpa-agent-<version>-win-x64.zip` and
  `automatrpa-cli-<version>-win-x64.zip`: each host published for win-x64, framework-dependent (the
  server needs the .NET 10 runtime, as the installer expects). The web UI is the `web/dist` built before,
  next to the core;
- `SBOM.json`: a CycloneDX 1.5 SBOM with every NuGet package of the product projects
  (from the `packages.lock.json` files, with the SHA-512 content hash) and every npm package of the web UI
  that is not a development dependency (from `web/package-lock.json`, with its license and integrity).
  The Python SDK uses the standard library only. It also lists what the installers add: the WiX Toolset files they
  carry and the pinned .NET runtime installers and Python of `installer/prerequisites.json`;
- `SHA256SUMS.txt`: the SHA-256 of each file above;
- after signing, `SHA256SUMS.txt.sig`: an ECDSA P-256 signature with SHA-256 of `SHA256SUMS.txt`.

The release workflow then adds the installers built on Windows from these same ZIPs by `installer/build.ps1`
(`AutomatRPA-Setup-x64.exe`, `AutomatRPA-Server-x64.msi`, `AutomatRPA-Runtime-x64.msi` and
`AutomatRPA-Portable-x64.zip`, [installer.md](installer.md)) and rewrites the sums over every file with
`python3 eng/release.py sums --dir <release folder>`, which refuses a folder without the four installers. The ZIPs are
reproducible; the installers are not (the MSI and the signatures carry their build time).

`python3 eng/release.py sbom --out <new file> --version <x.y.z>` writes only the SBOM.

## 2. Reproducible build

The ZIP entries are sorted, and each has the same time and mode. The time is `SOURCE_DATE_EPOCH` when
it is set, otherwise the time of the commit. The binaries are built with `ContinuousIntegrationBuild`
and `Deterministic`, so no machine path and no build time goes into them. Two builds of the same commit
give the same bytes:

```sh
python3 eng/release.py build --out ../rel-a --version 0.6.0
git clean -xdf -e global.json
python3 eng/release.py build --out ../rel-b --version 0.6.0
python3 eng/release.py compare ../rel-a ../rel-b   # exit 0: same SHA-256 for every file
```

## 3. Verify a release

Anyone who receives a release checks it with the published public key:

```sh
python3 eng/release.py verify --dir <release folder> --public-key eng/release-signing-key.pub.pem
```

It exits 0 only when the signature of `SHA256SUMS.txt` holds and every file matches its hash. Without
Python, `openssl dgst -sha256 -verify <key> -signature SHA256SUMS.txt.sig SHA256SUMS.txt` and
`sha256sum -c SHA256SUMS.txt` (or `Get-FileHash` on Windows) check the same thing. Releases before 1.1 name these
files `SHA256SUMS`, `SHA256SUMS.sig` and `automatrpa-sbom.cdx.json`.

## 4. The release key

DEC-153 replaces the stored key of DEC-150. The release key is an EC P-256 key named `release-signing` in the
Azure Key Vault `kv-arp-rel-6f7tr6ku` (resource group `rg-automatrpa-release`). It cannot be exported, so the
private key never exists outside the vault: not in the repository, not in a GitHub secret, not on a machine.

- The manual workflow `.github/workflows/release.yml` builds twice and compares, builds the installers and runs
  every installation scenario on Windows Server 2022 and 2025 (`.github/workflows/installer.yml`), and only when they
  all pass writes and signs `SHA256SUMS.txt` through the vault (`python3 eng/release.py sign-key-vault ...`). The job signs in as the managed identity
  `id-automatrpa-github` by OpenID Connect: the identity trusts this repository's `main` branch through a
  federated credential, and holds the Key Vault Crypto User role on that vault only. The vault returns the
  ES256 signature as `r || s`; the script writes it as DER, which `openssl` and `release.py verify` read.
- The public key is `eng/release-signing-key.pub.pem`. The manual workflow
  `.github/workflows/release-public-key.yml` reads it from the vault and compares it with the committed
  file.
- Recovery: the vault keeps deleted keys for 90 days and refuses a purge (purge protection). A new key
  means a new public key file in a pull request. Releases signed before stay verifiable with the old file,
  from the repository's history.

By default the workflow publishes nothing and uploads no artifact. Publishing a version is the maintainers' act
(DEC-152, DEC-161), in two steps:

1. Create the annotated tag `v<version>` at the commit of `main` to release: run the `tag` workflow with the tag,
   the full commit and a one-line message, or push it from a maintainer's clone. The workflow creates it through
   the REST API with the repository secret `ARP_TAG_TOKEN` (a fine-grained token for this repository only, with
   Contents and Workflows read and write), because GitHub refuses the job's own token a ref to commits that
   carry workflow files.
2. Run `release.yml` from `main`, at that commit, with the version and `publish` on. It builds, tests the
   installers, signs and verifies as above, then creates the GitHub release on the tag with the notes `docs/releases/<version>.md`
   and attaches the verified files. It refuses when the tag is missing or points to another commit.
