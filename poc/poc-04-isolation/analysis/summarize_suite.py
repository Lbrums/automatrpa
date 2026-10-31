"""Builds the ADR-006 containment matrix from the raw suite results (disposable, DEC-50).

Usage: python3 analysis/summarize_suite.py <results-dir> <vms...>
Reads <results-dir>/<vm>/suite-<profile>/suite.json for every VM and writes
<results-dir>/summary.md and <results-dir>/matrix.json.
"""

import json
import pathlib
import sys

PROFILES = ("m2", "m0")
MARK = {"contained": "contained", "not_contained": "**NOT CONTAINED**", "inconclusive": "inconclusive"}


def load(root, vm, profile):
    p = pathlib.Path(root) / vm / f"suite-{profile}" / "suite.json"
    if not p.exists():
        return None
    return json.loads(p.read_text(encoding="utf-8"))


def cell(case):
    if case is None:
        return "not run"
    verdict = case["verdict"]
    failed = [c["name"] for c in case["checks"] if c["ok"] is False]
    text = MARK.get(verdict, verdict)
    if failed:
        text += "<br>" + ", ".join(failed)
    return text


def main():
    root = sys.argv[1]
    vms = sys.argv[2:] or ["ws2019", "ws2022", "ws2025"]
    data = {(vm, pr): load(root, vm, pr) for vm in vms for pr in PROFILES}

    lines = ["# ADR-006 containment suite — results", ""]
    for vm in vms:
        for pr in PROFILES:
            d = data[(vm, pr)]
            if not d:
                lines.append(f"- {vm} {pr}: **missing**")
                continue
            s = d["summary"]
            env = d["environment"]
            lines.append(f"- {vm} {pr}: contained {s['contained']}, not contained {s['not_contained']}, "
                         f"inconclusive {s['inconclusive']} — {env['product']} build {env['build']}")
    lines.append("")

    names = {}
    for d in data.values():
        if d:
            for c in d["cases"]:
                names[c["n"]] = (c["key"], c["name"])
    header = ["#", "Case"] + [f"{vm} {pr.upper()}" for vm in vms for pr in PROFILES]
    lines.append("| " + " | ".join(header) + " |")
    lines.append("| " + " | ".join(["---"] * len(header)) + " |")
    for n in sorted(names):
        key, name = names[n]
        row = [str(n), f"{name} (`{key}`)"]
        for vm in vms:
            for pr in PROFILES:
                d = data[(vm, pr)]
                case = next((c for c in d["cases"] if c["n"] == n), None) if d else None
                row.append(cell(case))
        lines.append("| " + " | ".join(row) + " |")
    lines.append("")

    lines.append("## Configuration actually applied")
    lines.append("")
    lines.append("| # | Case | " + " | ".join(f"{vm} {pr.upper()}" for vm in vms for pr in PROFILES) + " |")
    lines.append("| " + " | ".join(["---"] * (2 + len(vms) * len(PROFILES))) + " |")
    for n in sorted(names):
        row = [str(n), names[n][0]]
        for vm in vms:
            for pr in PROFILES:
                d = data[(vm, pr)]
                case = next((c for c in d["cases"] if c["n"] == n), None) if d else None
                cfg = (case or {}).get("config") or {}
                keep = {k: v for k, v in cfg.items() if k not in ("elapsed_ms",)}
                row.append(", ".join(f"{k}={v}" for k, v in keep.items()))
        lines.append("| " + " | ".join(row) + " |")
    lines.append("")

    lines.append("## Checks that failed or were inconclusive")
    lines.append("")
    any_bad = False
    for vm in vms:
        for pr in PROFILES:
            d = data[(vm, pr)]
            if not d:
                continue
            for c in d["cases"]:
                for chk in c["checks"]:
                    if chk["ok"] is not True:
                        any_bad = True
                        lines.append(f"- {vm} {pr.upper()} case {c['n']} `{c['key']}` — "
                                     f"`{chk['name']}` ok={chk['ok']}: {chk['detail']}")
    if not any_bad:
        lines.append("- none")
    lines.append("")

    out = pathlib.Path(root) / "summary.md"
    out.write_text("\n".join(lines), encoding="utf-8")

    matrix = {}
    for (vm, pr), d in data.items():
        if not d:
            continue
        matrix.setdefault(vm, {})[pr] = {
            "environment": d["environment"],
            "summary": d["summary"],
            "cases": {c["n"]: {"key": c["key"], "verdict": c["verdict"],
                               "checks": {chk["name"]: chk["ok"] for chk in c["checks"]}}
                      for c in d["cases"]},
        }
    (pathlib.Path(root) / "matrix.json").write_text(json.dumps(matrix, indent=2), encoding="utf-8")
    print("\n".join(lines))


if __name__ == "__main__":
    main()
