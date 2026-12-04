#!/usr/bin/env python3
"""Release artifacts of AutomatRPA (RNF-012, DEC-150, DEC-153): a reproducible build, an SBOM and a signature.

Commands:

  release.py build --out <new folder> --version <x.y.z>
      Publishes the core, the agent and the CLI for win-x64 (framework-dependent, as the installer expects) with
      a deterministic build, packs each into a ZIP whose entries are sorted and carry a fixed time and mode, and
      writes SHA256SUMS.txt. Two builds of the same commit give the same bytes (the check of `compare`).
  release.py sbom --out <new file> --version <x.y.z>
      Writes a CycloneDX 1.5 SBOM of what the release ships: every NuGet package of the product projects, from
      their packages.lock.json (version and content hash), and every npm package of the web UI that is not a
      development dependency, from web/package-lock.json (version and integrity). The Python SDK uses the
      standard library only. It also lists what the installers add (ADR-014): the WiX Toolset files they carry
      (installer/*/packages.lock.json) and the pinned .NET runtime installers and Python of
      installer/prerequisites.json.
  release.py sums --dir <release folder>
      Rewrites SHA256SUMS.txt once installer/build.ps1 added the installers (AutomatRPA-Setup-x64.exe, the two
      .msi packages and AutomatRPA-Portable-x64.zip) to the folder; refuses a folder without them.
  release.py compare <folder A> <folder B>
      Exit 1 when the SHA256SUMS.txt of two builds differ, with the files that differ.
  release.py sign --dir <release folder> --key <private key file (PEM)>
      Signs SHA256SUMS.txt with the release key (ECDSA P-256 and SHA-256, through openssl) into SHA256SUMS.txt.sig. The
      key is read from a file, never from an argument or the environment, and never written anywhere.
  release.py verify --dir <release folder> --public-key <public key file (PEM)>
      Checks SHA256SUMS.txt.sig against SHA256SUMS.txt and every file against SHA256SUMS.txt. Exit 0 only when both hold.
  release.py sign-key-vault --dir <release folder> --vault <name> --key <name> --tenant <id> --client-id <id>
      Signs SHA256SUMS.txt with the release key kept in Azure Key Vault (EC P-256, not exportable; DEC-153), from a GitHub Actions job with id-token: write: the job's OIDC token is exchanged for a token
      of the managed identity, Key Vault signs the SHA-256 digest (ES256) and the signature is written as DER,
      the format openssl verifies. No key or secret exists outside the vault.
  release.py public-key-key-vault --vault <name> --key <name> --tenant <id> --client-id <id> --out <new file>
      Writes the public half of the Key Vault release key as PEM (the file eng/release-signing-key.pub.pem).

The time of every ZIP entry and of the SBOM is SOURCE_DATE_EPOCH when it is set, otherwise the time of the
commit (git log -1 --format=%ct). Standard library only; `build` needs the .NET SDK of global.json and
`sign`/`verify` need openssl on the PATH.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import uuid
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

# What a release ships: the project, the name of its ZIP.
HOSTS = [
    ("src/AutomatRpa.Core.Host/AutomatRpa.Core.Host.csproj", "automatrpa-core"),
    ("src/AutomatRpa.Agent/AutomatRpa.Agent.csproj", "automatrpa-agent"),
    ("src/AutomatRpa.Cli/AutomatRpa.Cli.csproj", "automatrpa-cli"),
]
RUNTIME = "win-x64"
# The names of the release assets (ADR-014; DEC-150 and DEC-153 for the content, the names since the installers).
SUMS = "SHA256SUMS.txt"
SIGNATURE = "SHA256SUMS.txt.sig"
SBOM_NAME = "SBOM.json"
# The installers' files, built on Windows by installer/build.ps1 and added to the release before the sums.
INSTALLERS = ["AutomatRPA-Setup-x64.exe", "AutomatRPA-Server-x64.msi", "AutomatRPA-Runtime-x64.msi", "AutomatRPA-Portable-x64.zip"]
# A namespace of our own for the SBOM's serial number, derived from its content (uuid5).
SBOM_NAMESPACE = uuid.UUID("6f0b8f1e-6a52-5d2b-9d6e-6b9b6c1a0f50")


def source_date_epoch() -> int:
    value = os.environ.get("SOURCE_DATE_EPOCH")
    if value:
        return int(value)
    out = subprocess.run(["git", "log", "-1", "--format=%ct"], cwd=ROOT, check=True, capture_output=True, text=True)
    return int(out.stdout.strip())


def zip_time(epoch: int) -> tuple[int, int, int, int, int, int]:
    # ZIP times start in 1980 and have a two-second resolution.
    t = time.gmtime(max(epoch, 315532800))
    return (t.tm_year, t.tm_mon, t.tm_mday, t.tm_hour, t.tm_min, t.tm_sec - t.tm_sec % 2)


def deterministic_zip(folder: Path, target: Path, epoch: int) -> None:
    """Every file under folder, sorted by its path with forward slashes, with one time and one mode."""
    files = sorted((p for p in folder.rglob("*") if p.is_file()), key=lambda p: p.relative_to(folder).as_posix())
    with zipfile.ZipFile(target, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for path in files:
            info = zipfile.ZipInfo(path.relative_to(folder).as_posix(), date_time=zip_time(epoch))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.create_system = 3
            info.external_attr = (stat.S_IFREG | 0o644) << 16
            archive.writestr(info, path.read_bytes(), compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def write_sums(folder: Path) -> None:
    lines = [f"{sha256(p)}  {p.name}\n" for p in sorted(folder.iterdir(), key=lambda p: p.name) if p.is_file() and p.name not in (SUMS, SIGNATURE)]
    (folder / SUMS).write_text("".join(lines), encoding="utf-8", newline="\n")


def read_sums(folder: Path) -> dict[str, str]:
    sums: dict[str, str] = {}
    for line in (folder / SUMS).read_text(encoding="utf-8").splitlines():
        digest, name = line.split("  ", 1)
        sums[name] = digest
    return sums


def numeric(version: str) -> str:
    """The x.y.z of a version such as 1.2.3 or 1.2.3-rc.1: a file version holds numbers only."""
    core = version.split("-", 1)[0].split("+", 1)[0]
    parts = core.split(".")
    if len(parts) != 3 or not all(p.isdigit() for p in parts):
        raise SystemExit(f"{version} is not a version x.y.z[-label]")
    return core


def build(out: Path, version: str) -> int:
    numeric(version)
    out.mkdir(parents=False, exist_ok=False)
    epoch = source_date_epoch()
    with tempfile.TemporaryDirectory(prefix="arp-release-") as work:
        for project, name in HOSTS:
            publish = Path(work) / name
            subprocess.run(
                ["dotnet", "publish", str(ROOT / project), "-c", "Release", "-r", RUNTIME, "--self-contained", "false",
                 "-o", str(publish), "-p:ContinuousIntegrationBuild=true", "-p:Deterministic=true", # The version goes into the assemblies' file and informational versions only: the package version
                 # of the projects stays as the lock files have it, so the locked restore holds.
                 f"-p:InformationalVersion={version}", f"-p:FileVersion={numeric(version)}.0",
                 # The commit is the source: no machine path or build time in the binaries.
                 f"-p:SourceRevisionId={commit()}", "-p:IncludeSourceRevisionInInformationalVersion=true", "--nologo"],
                cwd=ROOT, check=True)
            deterministic_zip(publish, out / f"{name}-{version}-{RUNTIME}.zip", epoch)
    sbom(out / SBOM_NAME, version)
    write_sums(out)
    print((out / SUMS).read_text(encoding="utf-8"), end="")
    return 0


def commit() -> str:
    return subprocess.run(["git", "rev-parse", "HEAD"], cwd=ROOT, check=True, capture_output=True, text=True).stdout.strip()


def nuget_components() -> dict[str, dict]:
    components: dict[str, dict] = {}
    for lock in sorted((ROOT / "src").glob("*/packages.lock.json")):
        data = json.loads(lock.read_text(encoding="utf-8"))
        for framework, packages in sorted(data.get("dependencies", {}).items()):
            for name, info in sorted(packages.items()):
                if info.get("type") == "Project" or "resolved" not in info:
                    continue
                version = info["resolved"]
                ref = f"pkg:nuget/{name}@{version}"
                component = components.setdefault(ref, {"type": "library", "bom-ref": ref, "name": name, "version": version, "purl": ref})
                if "contentHash" in info:
                    # NuGet's content hash is the SHA-512 of the package, in base64.
                    component["hashes"] = [{"alg": "SHA-512", "content": base64.b64decode(info["contentHash"]).hex()}]
    return components


def installer_components() -> dict[str, dict]:
    """What the installers add (ADR-014): the WiX Toolset files they carry, the .NET runtime installers and Python."""
    components: dict[str, dict] = {}
    for lock in sorted((ROOT / "installer").glob("*/packages.lock.json")):
        data = json.loads(lock.read_text(encoding="utf-8"))
        for framework, packages in sorted(data.get("dependencies", {}).items()):
            for name, info in sorted(packages.items()):
                if not name.startswith("WixToolset.") or "resolved" not in info:
                    continue
                ref = f"pkg:nuget/{name}@{info['resolved']}"
                component = components.setdefault(ref, {"type": "library", "bom-ref": ref, "name": name, "version": info["resolved"], "purl": ref,
                                                        "licenses": [{"license": {"id": "MS-RL"}}]})
                if "contentHash" in info:
                    component["hashes"] = [{"alg": "SHA-512", "content": base64.b64decode(info["contentHash"]).hex()}]
    prerequisites = json.loads((ROOT / "installer" / "prerequisites.json").read_text(encoding="utf-8"))
    for file in prerequisites["dotnet"]["files"]:
        name = file["name"].rsplit("-", 2)[0]
        ref = f"pkg:generic/microsoft/{name}@{prerequisites['dotnet']['version']}?download_url={file['url']}"
        components[ref] = {"type": "application", "bom-ref": ref, "name": name, "version": prerequisites["dotnet"]["version"], "purl": ref,
                           "licenses": [{"license": {"id": "MIT"}}], "hashes": [{"alg": "SHA-512", "content": file["sha512"]}]}
    python = prerequisites["python"]
    for file in python["files"]:
        ref = f"pkg:generic/python/python-embed-amd64@{python['version']}?download_url={file['url']}"
        components[ref] = {"type": "application", "bom-ref": ref, "name": "python-embed-amd64", "version": python["version"], "purl": ref,
                           "licenses": [{"license": {"id": python["license"]}}], "hashes": [{"alg": "SHA-256", "content": file["sha256"]}]}
    return components


def npm_components() -> dict[str, dict]:
    components: dict[str, dict] = {}
    lock = ROOT / "web" / "package-lock.json"
    data = json.loads(lock.read_text(encoding="utf-8"))
    for key, info in sorted(data.get("packages", {}).items()):
        if not key or info.get("dev") or info.get("link"):
            continue
        name = info.get("name") or key.rsplit("node_modules/", 1)[-1]
        version = info["version"]
        ref = f"pkg:npm/{name.replace('@', '%40', 1) if name.startswith('@') else name}@{version}"
        component = {"type": "library", "bom-ref": ref, "name": name, "version": version, "purl": ref}
        if info.get("license"):
            component["licenses"] = [{"expression": info["license"]}]
        integrity = info.get("integrity", "")
        if integrity.startswith("sha512-"):
            component["hashes"] = [{"alg": "SHA-512", "content": base64.b64decode(integrity[7:]).hex()}]
        components[ref] = component
    return components


def sbom(out: Path, version: str) -> int:
    components = {**nuget_components(), **npm_components(), **installer_components()}
    body = {
        "bomFormat": "CycloneDX",
        "specVersion": "1.5",
        "version": 1,
        "metadata": {
            "timestamp": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(source_date_epoch())),
            "component": {"type": "application", "bom-ref": f"automatrpa@{version}", "name": "AutomatRPA", "version": version,
                          "licenses": [{"license": {"id": "Apache-2.0"}}]},
            "properties": [{"name": "automatrpa:commit", "value": commit()}],
        },
        "components": [components[k] for k in sorted(components)],
    }
    text = json.dumps(body, indent=2, sort_keys=True, ensure_ascii=False)
    body["serialNumber"] = "urn:uuid:" + str(uuid.uuid5(SBOM_NAMESPACE, text))
    out.write_text(json.dumps(body, indent=2, sort_keys=True, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")
    print(f"{out}: {len(components)} components")
    return 0


def sums(folder: Path) -> int:
    """Rewrites the sums of a release folder once the installers are in it; every installer must be there."""
    missing = [name for name in INSTALLERS if not (folder / name).is_file()]
    if missing:
        raise SystemExit(f"missing installers in {folder}: {', '.join(missing)}")
    (folder / SIGNATURE).unlink(missing_ok=True)
    write_sums(folder)
    print((folder / SUMS).read_text(encoding="utf-8"), end="")
    return 0


def compare(a: Path, b: Path) -> int:
    first, second = read_sums(a), read_sums(b)
    differ = sorted(n for n in set(first) | set(second) if first.get(n) != second.get(n))
    for name in differ:
        print(f"differs: {name} ({first.get(name, 'missing')} / {second.get(name, 'missing')})", file=sys.stderr)
    if not differ:
        print(f"reproducible: {len(first)} files with the same SHA-256")
    return 1 if differ else 0


def openssl() -> str:
    found = shutil.which("openssl")
    if not found:
        raise SystemExit("openssl is not on the PATH")
    return found


def sign(folder: Path, key: Path) -> int:
    if not key.is_file():
        raise SystemExit(f"no release key at {key}: the maintainers keep it (DEC-150)")
    subprocess.run([openssl(), "dgst", "-sha256", "-sign", str(key), "-out", str(folder / SIGNATURE), str(folder / SUMS)], check=True)
    print(f"signed: {folder / SIGNATURE}")
    return 0


def verify(folder: Path, public_key: Path) -> int:
    checked = subprocess.run([openssl(), "dgst", "-sha256", "-verify", str(public_key), "-signature", str(folder / SIGNATURE), str(folder / SUMS)],
                             capture_output=True, text=True)
    if checked.returncode != 0:
        print(f"the signature of {SUMS} does not verify with this key", file=sys.stderr)
        return 1
    bad = [name for name, digest in read_sums(folder).items() if not (folder / name).is_file() or sha256(folder / name) != digest]
    for name in bad:
        print(f"changed or missing: {name}", file=sys.stderr)
    if bad:
        return 1
    print("verified: the signature and every file")
    return 0


def _azure() -> object:
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    import azure_oidc  # noqa: PLC0415 - only these commands need it

    return azure_oidc


def sign_key_vault(folder: Path, vault: str, key: str, tenant: str, client_id: str) -> int:
    azure = _azure()
    token = azure.access_token(tenant, client_id, azure.KEY_VAULT_SCOPE)
    digest = hashlib.sha256((folder / SUMS).read_bytes()).digest()
    raw = azure.key_vault_sign_sha256(vault, key, digest, token)
    (folder / SIGNATURE).write_bytes(azure.ecdsa_raw_to_der(raw))
    print(f"signed with the Key Vault key {key}: {folder / SIGNATURE}")
    return 0


def public_key_key_vault(vault: str, key: str, tenant: str, client_id: str, out: Path) -> int:
    if out.exists():
        raise SystemExit(f"{out} exists: the public key goes to a new file")
    azure = _azure()
    token = azure.access_token(tenant, client_id, azure.KEY_VAULT_SCOPE)
    out.write_text(azure.p256_jwk_to_pem(azure.key_vault_public_key(vault, key, token)), encoding="ascii")
    print(out.read_text(encoding="ascii"), end="")
    return 0


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n", 1)[0])
    commands = parser.add_subparsers(dest="command", required=True)
    b = commands.add_parser("build")
    b.add_argument("--out", type=Path, required=True)
    b.add_argument("--version", required=True)
    s = commands.add_parser("sbom")
    s.add_argument("--out", type=Path, required=True)
    s.add_argument("--version", required=True)
    u = commands.add_parser("sums")
    u.add_argument("--dir", type=Path, required=True)
    c = commands.add_parser("compare")
    c.add_argument("first", type=Path)
    c.add_argument("second", type=Path)
    g = commands.add_parser("sign")
    g.add_argument("--dir", type=Path, required=True)
    g.add_argument("--key", type=Path, required=True)
    v = commands.add_parser("verify")
    v.add_argument("--dir", type=Path, required=True)
    v.add_argument("--public-key", type=Path, required=True)
    for name in ("sign-key-vault", "public-key-key-vault"):
        k = commands.add_parser(name)
        if name == "sign-key-vault":
            k.add_argument("--dir", type=Path, required=True)
        else:
            k.add_argument("--out", type=Path, required=True)
        k.add_argument("--vault", required=True)
        k.add_argument("--key", required=True)
        k.add_argument("--tenant", required=True)
        k.add_argument("--client-id", required=True)
    args = parser.parse_args(argv)
    if args.command == "sign-key-vault":
        return sign_key_vault(args.dir, args.vault, args.key, args.tenant, args.client_id)
    if args.command == "public-key-key-vault":
        return public_key_key_vault(args.vault, args.key, args.tenant, args.client_id, args.out)
    if args.command == "build":
        return build(args.out, args.version)
    if args.command == "sbom":
        if args.out.exists():
            raise SystemExit(f"{args.out} exists: the SBOM goes to a new file")
        return sbom(args.out, args.version)
    if args.command == "compare":
        return compare(args.first, args.second)
    if args.command == "sums":
        return sums(args.dir)
    if args.command == "sign":
        return sign(args.dir, args.key)
    return verify(args.dir, args.public_key)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
