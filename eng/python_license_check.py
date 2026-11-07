#!/usr/bin/env python3
"""License check of the Python packages (RNF-012, CLAUDE.md section 6): the PyPI side of license_check.py.

Run it in the environment where the pinned requirements are installed. For every package pinned in each file
given, it reads the installed distribution's metadata (the version must match the pin) and takes its SPDX
expression from License-Expression, or from the older License field when that is a plain SPDX id. The expression
must use only the licenses that license_check.py allows. A package that cannot pass that way needs an entry in
eng/license-reviews.json with "ecosystem": "pypi": the exact version, the SHA-256 of its license file and the
expression a person read in it. An entry with "scope": "development" covers a tool that is never shipped (tests,
lint, type checks), and only such an entry may carry a license outside the allowed list. Every entry needs
maintainer approval in its PR.

Usage: python_license_check.py <requirements.txt>...
Standard library only. Exit code 0 when every package passes.
"""

from __future__ import annotations

import hashlib
import json
import re
import sys
from importlib.metadata import PackageNotFoundError, distribution
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from license_check import ROOT, TOKEN, accepted  # noqa: E402

PIN = re.compile(r"^([A-Za-z0-9][A-Za-z0-9._-]*)==([^\s;\\]+)(?:\s*;\s*([^\\]+?))?\s*\\?$")


def pins(requirements: Path) -> list[tuple[str, str, str | None]]:
    found = []
    for line in requirements.read_text(encoding="utf-8").splitlines():
        m = PIN.match(line.strip())
        if m:
            found.append((m.group(1), m.group(2), m.group(3)))
    return found


def applies(marker: str | None) -> bool:
    """Only the environment markers uv writes for these files: platform and implementation."""
    if marker is None:
        return True
    values = {"sys_platform": sys.platform, "platform_python_implementation": sys.implementation.name.capitalize()}
    values["platform_python_implementation"] = {"Cpython": "CPython", "Pypy": "PyPy"}.get(
        values["platform_python_implementation"], values["platform_python_implementation"]
    )
    for clause in marker.split(" and "):
        m = re.fullmatch(r"\s*(\w+)\s*(==|!=)\s*'([^']*)'\s*", clause)
        if m is None or m.group(1) not in values:
            raise ValueError(f"unsupported environment marker: {marker}")
        if (values[m.group(1)] == m.group(3)) != (m.group(2) == "=="):
            return False
    return True


def reviews() -> dict[tuple[str, str], dict]:
    data = json.loads((ROOT / "eng" / "license-reviews.json").read_text(encoding="utf-8"))
    return {
        (normalize(r["package"]), r["version"]): r for r in data.get("reviews", []) if r.get("ecosystem") == "pypi"
    }


def normalize(name: str) -> str:
    return re.sub(r"[-_.]+", "-", name).lower()


def check(name: str, version: str, reviewed: dict[tuple[str, str], dict]) -> tuple[bool, str]:
    try:
        dist = distribution(name)
    except PackageNotFoundError:
        return False, "not installed: install the requirements first"
    if dist.version != version:
        return False, f"installed {dist.version}, pinned {version}"
    review = reviewed.get((normalize(name), version))
    if review is not None:
        files = {str(f).split("/", 1)[-1]: f for f in dist.files or []}
        license_file = files.get(review["license_file"])
        if license_file is None or hashlib.sha256(license_file.locate().read_bytes()).hexdigest() != review["sha256"]:
            return False, f"reviewed license file {review['license_file']} is missing or changed"
        expression = review["expression"]
        if review.get("scope") == "development":
            return True, f"{expression} (reviewed, development tool only)"
        return accepted(expression), f"{expression} (reviewed)"
    expression = dist.metadata.get("License-Expression")
    if not expression:
        legacy = (dist.metadata.get("License") or "").strip()
        expression = legacy if TOKEN.fullmatch(legacy) else ""
    if not expression:
        return False, "no SPDX expression"
    return accepted(expression), expression


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__)
        return 64
    reviewed = reviews()
    failures = []
    for requirements in map(Path, sys.argv[1:]):
        for name, version, marker in pins(requirements):
            if not applies(marker):
                print(f"skip {name} {version}: not for this platform ({marker})")
                continue
            ok, detail = check(name, version, reviewed)
            print(f"{'ok  ' if ok else 'FAIL'} {name} {version}: {detail}")
            if not ok:
                failures.append(f"{name} {version} ({detail}) in {requirements}")
    for f in failures:
        print(f"FAIL {f}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
