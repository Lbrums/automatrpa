# Release artifacts: build, SBOM and signature

Status: M8, provisional DEC-150. Requirement: RNF-012 (signed releases, an SBOM for each release, a
reproducible build). The commands below ran on Linux; the reproducibility check also runs in the
`reproducible` job of `.github/workflows/build.yml`. No release has been signed yet: the release key does
not exist until the maintainers create it (section 4).

## 1. What a release holds

`python3 eng/release.py build --out <new folder> --version <x.y.z>` writes:

- `automatrpa-core-<version>-win-x64.zip`, `automatrpa-agent-<version>-win-x64.zip` and
  `automatrpa-cli-<version>-win-x64.zip`: each host published for win-x64, framework-dependent (the
  server needs the .NET 10 runtime, as the installer expects). The web UI is the `web/dist` built before,
  next to the core;
- `automatrpa-sbom.cdx.json`: a CycloneDX 1.5 SBOM with every NuGet package of the product projects
  (from the `packages.lock.json` files, with the SHA-512 content hash) and every npm package of the web UI
  that is not a development dependency (from `web/package-lock.json`, with its license and integrity).
  The Python SDK uses the standard library only;
- `SHA256SUMS`: the SHA-256 of each file above;
- after signing, `SHA256SUMS.sig`: an ECDSA P-256 signature with SHA-256 of `SHA256SUMS`.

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

It exits 0 only when the signature of `SHA256SUMS` holds and every file matches its hash. Without
Python, `openssl dgst -sha256 -verify <key> -signature SHA256SUMS.sig SHA256SUMS` and
`sha256sum -c SHA256SUMS` (or `Get-FileHash` on Windows) check the same thing.

## 4. The release key (maintainers)

The private key never enters the repository, a command-line argument or an environment variable. To create
it, once, on a maintainer's machine:

```sh
openssl ecparam -name prime256v1 -genkey -noout -out release-signing-key.pem
openssl ec -in release-signing-key.pem -pubout -out eng/release-signing-key.pub.pem
```

Commit only the public key (`eng/release-signing-key.pub.pem`), in a pull request. Store the private key
as the repository secret `RELEASE_SIGNING_KEY` and keep an offline copy. The manual workflow
`.github/workflows/release.yml` then builds twice, compares, signs with that secret (written to a
temporary file only its process can read, and deleted at the end) and verifies with the public key.

The workflow publishes nothing and uploads no artifact. While R-11 is open (the name check and the
trademark filing), making a release available is the maintainers' decision.
