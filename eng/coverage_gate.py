#!/usr/bin/env python3
"""Coverage gate of the Test strategy, section 6 (RNF-009, DEC-82, Q-TS.1).

Merges every Cobertura report given (all test projects, Linux and Windows): a line counts as covered when any
report hit it, and a branch point counts as covered when any report covered it. Then it checks:

1. changed lines: at least 88.2% of the coverable product lines (src/**/*.cs) that this PR adds or changes;
2. module floors: lines and branches per project under src/, by kind (eng/modules.json):
   critical core modules 85% lines and 75% branches, other projects 70% lines, platform modules 60% lines.
   A project with no coverable line is skipped. A floor never goes down without maintainer approval.

Usage: coverage_gate.py --base <git ref> <report>...
       coverage_gate.py --summarize <out.cov> <cobertura.xml>...
A report is a Cobertura XML file or a summary (.cov) written by --summarize: the merged hits of a set of reports,
compressed and in base64, small enough for a job output. The CI passes the summaries of its three platforms
through job outputs instead of artifacts, so the gate never depends on the Actions storage quota.
Exit code 0 when every check passes, 1 otherwise. Standard library only.
"""
from __future__ import annotations

import argparse
import base64
import gzip
import json
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict
from pathlib import Path, PurePosixPath

ROOT = Path(__file__).resolve().parent.parent
CHANGED_LINES_MIN = 88.2
CRITICAL = {
    "AutomatRpa.Core.Orchestration", "AutomatRpa.Core.Scheduling", "AutomatRpa.Core.Vault",
    "AutomatRpa.Core.Identity", "AutomatRpa.Core.Promotion", "AutomatRpa.Core.Audit",
}
CONDITION = re.compile(r"\((\d+)/(\d+)\)")


def repo_path(source: str, filename: str) -> str | None:
    """Repository-relative POSIX path of a reported file, from any runner (Linux or Windows paths)."""
    base = source.rstrip("/\\")
    full = filename if re.match(r"^([A-Za-z]:[\\/]|/)", filename) else f"{base}/{filename}"
    full = full.replace("\\", "/")
    i = full.rfind("/src/")
    return full[i + 1:] if i >= 0 else None


def merge(reports: list[Path]):
    hits: dict[tuple[str, int], int] = {}
    branches: dict[tuple[str, int], tuple[int, int]] = {}
    for report in reports:
        if report.suffix == ".cov":
            add_summary(report.read_text(encoding="ascii"), hits, branches)
            continue
        root = ET.parse(report).getroot()
        sources = [s.text or "" for s in root.iter("source")] or [""]
        for cls in root.iter("class"):
            name = cls.get("filename", "")
            path = next((p for p in (repo_path(s, name) for s in sources) if p), None)
            if path is None or not path.endswith(".cs"):
                continue
            for line in cls.iter("line"):
                key = (path, int(line.get("number", "0")))
                hits[key] = max(hits.get(key, 0), int(line.get("hits", "0")))
                cond = CONDITION.search(line.get("condition-coverage", ""))
                if cond:
                    add_branch(branches, key, int(cond.group(1)), int(cond.group(2)))
    return hits, branches


def add_branch(branches: dict[tuple[str, int], tuple[int, int]], key: tuple[str, int], covered: int, total: int) -> None:
    old = branches.get(key, (0, total))
    branches[key] = (max(old[0], covered), max(old[1], total))


def add_summary(text: str, hits: dict[tuple[str, int], int], branches: dict[tuple[str, int], tuple[int, int]]) -> None:
    data = json.loads(gzip.decompress(base64.b64decode(text.strip())))
    for path, entry in data["files"].items():
        for n in entry.get("c", []):
            hits[(path, n)] = max(hits.get((path, n), 0), 1)
        for n in entry.get("u", []):
            hits.setdefault((path, n), 0)
        for n, (covered, total) in entry.get("b", {}).items():
            add_branch(branches, (path, int(n)), covered, total)


def summarize(hits: dict[tuple[str, int], int], branches: dict[tuple[str, int], tuple[int, int]]) -> str:
    files: dict[str, dict] = defaultdict(lambda: {"c": [], "u": [], "b": {}})
    for (path, n), count in sorted(hits.items()):
        files[path]["c" if count > 0 else "u"].append(n)
    for (path, n), pair in sorted(branches.items()):
        files[path]["b"][str(n)] = list(pair)
    raw = json.dumps({"version": 1, "files": files}, separators=(",", ":")).encode("utf-8")
    return base64.b64encode(gzip.compress(raw, compresslevel=9, mtime=0)).decode("ascii")


def changed_lines(base: str) -> dict[str, set[int]]:
    diff = subprocess.run(
        ["git", "diff", "-U0", "--no-color", "--no-ext-diff", f"{base}...HEAD", "--", "src/*.cs", "src/**/*.cs"],
        cwd=ROOT, check=True, capture_output=True, text=True).stdout
    result: dict[str, set[int]] = defaultdict(set)
    current = None
    for line in diff.splitlines():
        if line.startswith("+++ "):
            target = line[4:]
            current = None if target == "/dev/null" else str(PurePosixPath(target[2:] if target.startswith("b/") else target))
        elif line.startswith("@@") and current:
            m = re.search(r"\+(\d+)(?:,(\d+))?", line)
            start, count = int(m.group(1)), int(m.group(2) or "1")
            result[current].update(range(start, start + count))
    return result


def kinds() -> dict[str, str]:
    data = json.loads((ROOT / "eng" / "modules.json").read_text(encoding="utf-8"))
    return {name: rule["kind"] for name, rule in data["projects"].items()}


def floor(project: str, kind: str) -> tuple[float, float | None]:
    if project in CRITICAL:
        return 85.0, 75.0
    if kind == "platform":
        return 60.0, None
    return 70.0, None


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", help="git ref of the PR base, for the changed lines")
    parser.add_argument("--summarize", type=Path, help="write the merged reports as one summary (.cov) and stop")
    parser.add_argument("reports", nargs="+", type=Path)
    args = parser.parse_args()
    hits, branches = merge(args.reports)
    if args.summarize:
        args.summarize.write_text(summarize(hits, branches), encoding="ascii")
        print(f"summary of {len(args.reports)} reports: {args.summarize.stat().st_size} bytes")
        return 0
    if not args.base:
        parser.error("--base is required unless --summarize is given")
    failures: list[str] = []

    changed = changed_lines(args.base)
    coverable = [(p, n) for p, lines in changed.items() for n in lines if (p, n) in hits]
    covered = [k for k in coverable if hits[k] > 0]
    if coverable:
        rate = 100.0 * len(covered) / len(coverable)
        print(f"changed lines: {len(covered)}/{len(coverable)} covered ({rate:.1f}%, minimum {CHANGED_LINES_MIN:.1f}%)")
        if rate < CHANGED_LINES_MIN:
            failures.append(f"changed lines covered {rate:.1f}% < {CHANGED_LINES_MIN:.1f}%")
            for p, n in sorted(set(coverable) - set(covered))[:50]:
                print(f"  not covered: {p}:{n}")
    else:
        print("changed lines: no coverable product line changed")

    by_project: dict[str, list[tuple[str, int]]] = defaultdict(list)
    for key in hits:
        by_project[PurePosixPath(key[0]).parts[1]].append(key)
    project_kinds = kinds()
    for project in sorted(by_project):
        keys = by_project[project]
        line_rate = 100.0 * sum(1 for k in keys if hits[k] > 0) / len(keys)
        b_cov = sum(branches[k][0] for k in keys if k in branches)
        b_tot = sum(branches[k][1] for k in keys if k in branches)
        branch_rate = 100.0 * b_cov / b_tot if b_tot else None
        min_lines, min_branches = floor(project, project_kinds.get(project, "module"))
        shown = f"{branch_rate:.1f}%" if branch_rate is not None else "n/a"
        print(f"{project}: lines {line_rate:.1f}% (floor {min_lines:.0f}%), branches {shown}"
              + (f" (floor {min_branches:.0f}%)" if min_branches is not None else ""))
        if line_rate < min_lines:
            failures.append(f"{project}: lines {line_rate:.1f}% < {min_lines:.0f}%")
        if min_branches is not None and branch_rate is not None and branch_rate < min_branches:
            failures.append(f"{project}: branches {branch_rate:.1f}% < {min_branches:.0f}%")

    missing = sorted(set(project_kinds) - set(by_project))
    if missing:
        print(f"projects with no coverable line or not in any report: {', '.join(missing)}")

    for f in failures:
        print(f"FAIL {f}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
