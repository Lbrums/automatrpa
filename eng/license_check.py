#!/usr/bin/env python3
"""License check of the NuGet dependencies (RNF-012, CLAUDE.md section 6).

Reads every packages.lock.json under src/, tests/ and installer/ (direct and transitive packages), finds each package's
nuspec in the NuGet global packages folder (after a restore) and accepts only SPDX expressions made of the
licenses compatible with Apache-2.0 listed below. A package without an SPDX expression fails the check unless
eng/license-reviews.json holds a review of that exact version and license file (by SHA-256); a package with any
other license fails. Adding a license to the list, or a review to the file, needs maintainer approval.

The installers' packages (installer/, ADR-014) may also carry the licenses of INSTALLER_ALLOWED: the WiX Toolset
is MS-RL, a file-level reciprocal license whose files ship unmodified inside the installers with their notice
(installer/THIRD-PARTY-NOTICES.txt) and never link into the product. Its 7.x packages ship the Open Source
Maintenance Fee EULA as their license file, reviewed as MS-RL in eng/license-reviews.json (DEC-163). A package also
used by the product keeps the product's list.

Usage: license_check.py [--packages <global packages folder>]
Standard library only. Exit code 0 when every package passes.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ALLOWED = {"MIT", "Apache-2.0", "BSD-2-Clause", "BSD-3-Clause", "ISC", "Zlib", "0BSD", "Unicode-3.0", "PostgreSQL"}
INSTALLER_ALLOWED = ALLOWED | {"MS-RL"}
TOKEN = re.compile(r"[A-Za-z0-9.+-]+")


def lock_packages() -> dict[tuple[str, str], set[str]]:
    found: dict[tuple[str, str], set[str]] = {}
    for top in ("src", "tests", "installer"):
        for lock in (ROOT / top).rglob("packages.lock.json"):
            if any(part in ("bin", "obj") for part in lock.parts):
                continue
            data = json.loads(lock.read_text(encoding="utf-8-sig"))
            for deps in data.get("dependencies", {}).values():
                for name, info in deps.items():
                    if info.get("type") == "Project":
                        continue
                    found.setdefault((name.lower(), info["resolved"]), set()).add(str(lock.parent.relative_to(ROOT)))
    return found


def reviews() -> dict[tuple[str, str], dict]:
    path = ROOT / "eng" / "license-reviews.json"
    if not path.exists():
        return {}
    data = json.loads(path.read_text(encoding="utf-8"))
    return {(r["package"].lower(), r["version"]): r for r in data.get("reviews", []) if r.get("ecosystem", "nuget") == "nuget"}


def license_of(packages: Path, name: str, version: str, reviewed: dict[tuple[str, str], dict]) -> str | None:
    folder = packages / name / version.lower()
    nuspecs = list(folder.glob("*.nuspec"))
    if not nuspecs:
        raise FileNotFoundError(f"{name} {version} not in {packages}: run dotnet restore first")
    text = nuspecs[0].read_text(encoding="utf-8-sig")
    m = re.search(r'<license\s+type="expression"[^>]*>([^<]+)</license>', text)
    if m:
        return m.group(1).strip()
    review = reviewed.get((name.lower(), version))
    u = re.search(r'<licenseUrl>([^<]+)</licenseUrl>', text)
    if review is not None and "license_url" in review and re.search(r'<license\s', text) is None:
        # An old package that names its license only by URL: the review holds that exact URL and is for a build
        # tool that is never shipped.
        return review["expression"] if u is not None and u.group(1).strip() == review["license_url"] and review.get("scope") == "development" else None
    f = re.search(r'<license\s+type="file"[^>]*>([^<]+)</license>', text)
    if review is None or f is None or f.group(1).strip() != review["license_file"]:
        return None
    license_file = folder / review["license_file"]
    if not license_file.exists() or hashlib.sha256(license_file.read_bytes()).hexdigest() != review["sha256"]:
        return None
    return review["expression"]


def accepted(expression: str, allowed: set[str] = ALLOWED) -> bool:
    """Every license id of the expression must be allowed. The id right after WITH is an exception (for example
    LLVM-exception), which only adds permissions, so it is not checked."""
    tokens = TOKEN.findall(expression)
    ids = [t for i, t in enumerate(tokens) if t not in ("AND", "OR", "WITH") and (i == 0 or tokens[i - 1] != "WITH")]
    return bool(ids) and all(t in allowed for t in ids)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--packages", type=Path, default=Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget" / "packages")))
    args = parser.parse_args()
    failures = []
    reviewed = reviews()
    for (name, version), users in sorted(lock_packages().items()):
        expression = license_of(args.packages, name, version, reviewed)
        installer_only = all(user.split(os.sep)[0].split("/")[0] == "installer" for user in users)
        ok = expression is not None and accepted(expression, INSTALLER_ALLOWED if installer_only else ALLOWED)
        print(f"{'ok  ' if ok else 'FAIL'} {name} {version}: {expression or 'no SPDX expression'}")
        if not ok:
            failures.append(f"{name} {version} ({expression or 'no SPDX expression'}) used by {', '.join(sorted(users))}")
    for f in failures:
        print(f"FAIL {f}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
