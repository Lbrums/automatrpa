#!/usr/bin/env python3
"""License check of the npm packages of the web interface (RNF-012, CLAUDE.md section 6): the npm side of
license_check.py.

Reads web/package-lock.json (lockfile v2 or v3, written by npm with the integrity hash of every package) and
takes each package's license from the lockfile, as npm copied it from the package's package.json. Every
package, direct and transitive, production and development, must carry an SPDX expression made only of the
licenses that license_check.py allows. A package that cannot pass that way needs an entry in
eng/license-reviews.json with "ecosystem": "npm": the exact version, the lockfile "integrity" (SHA-512) of the
reviewed tarball, the license expression of its package metadata as the lockfile records it
("metadata_license") and the SPDX expression accepted for it. An entry with "scope": "development" covers a
package that is only a development dependency (lockfile "dev": true: build, test and lint tools that are never
shipped in the static files), and only such an entry may carry a license outside the allowed list. A changed
version or tarball fails the check until it is reviewed again. Every entry needs maintainer approval in its PR.

No installation is needed: the lockfile alone is read.

Usage: npm_license_check.py [<package-lock.json>]   (default: web/package-lock.json)
Standard library only. Exit code 0 when every package passes.
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from license_check import ROOT, accepted  # noqa: E402


def reviews() -> dict[tuple[str, str], dict]:
    data = json.loads((ROOT / "eng" / "license-reviews.json").read_text(encoding="utf-8"))
    return {(r["package"], r["version"]): r for r in data.get("reviews", []) if r.get("ecosystem") == "npm"}


def package_name(key: str, info: dict) -> str:
    """The lockfile key is the install path (node_modules/a/node_modules/@s/b); the name is its last part."""
    if "name" in info:
        return info["name"]
    tail = key.rsplit("node_modules/", 1)[-1]
    return tail


def license_text(info: dict) -> str | None:
    value = info.get("license")
    if isinstance(value, str) and value.strip():
        return value.strip()
    # Very old packages may still use the deprecated object or array forms.
    if isinstance(value, dict) and isinstance(value.get("type"), str):
        return value["type"]
    return None


def check(name: str, info: dict, reviewed: dict[tuple[str, str], dict]) -> tuple[bool, str]:
    version = info.get("version", "")
    dev = bool(info.get("dev"))
    review = reviewed.get((name, version))
    if review is not None:
        if review.get("integrity") != info.get("integrity"):
            return False, "reviewed tarball changed (integrity differs from the review)"
        if review.get("metadata_license") != license_text(info):
            return False, f"metadata license {license_text(info)!r} differs from the review"
        expression = review["expression"]
        if review.get("scope") == "development":
            if not dev:
                return False, f"{expression} reviewed for development only, but shipped (not dev)"
            return True, f"{expression} (reviewed, development tool only)"
        return accepted(expression), f"{expression} (reviewed)"
    expression = license_text(info)
    if expression is None:
        return False, "no SPDX expression"
    # npm writes compound expressions with parentheses; the allowed-list check reads the ids.
    return accepted(expression.strip("()")), expression


def main() -> int:
    lock = Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT / "web" / "package-lock.json"
    data = json.loads(lock.read_text(encoding="utf-8"))
    if data.get("lockfileVersion") not in (2, 3):
        print(f"FAIL {lock}: unsupported lockfileVersion {data.get('lockfileVersion')}")
        return 1
    reviewed = reviews()
    failures = []
    seen: set[tuple[str, str]] = set()
    for key, info in sorted(data.get("packages", {}).items()):
        if key == "" or info.get("link"):
            continue  # the project itself, or a workspace link
        name = package_name(key, info)
        version = info.get("version", "")
        if (name, version) in seen:
            continue
        seen.add((name, version))
        if not info.get("integrity"):
            failures.append(f"{name} {version}: no integrity hash in the lockfile")
            print(f"FAIL {name} {version}: no integrity hash")
            continue
        ok, detail = check(name, info, reviewed)
        kind = "dev " if info.get("dev") else "prod"
        print(f"{'ok  ' if ok else 'FAIL'} {kind} {name} {version}: {detail}")
        if not ok:
            failures.append(f"{name} {version} ({detail})")
    for f in failures:
        print(f"FAIL {f}")
    print(f"{len(seen)} packages checked, {len(failures)} failed")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
