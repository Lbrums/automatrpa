"""Summarise PoC-01 Track B campaign CSV files (standard library only).

Usage: python summarize.py <campaign.csv> [<campaign.csv> ...] [--out summary.md]

For each (database, fault) it reports the number of injections, invariant
violations and, for core crashes, the recovery time distribution. The final
"final_quiesced" row of each file is the drained, full verification.
"""

import csv
import statistics
import sys
from collections import defaultdict

INVARIANTS = [
    "inv1_completed_not_rerun",
    "inv2_no_lost_run",
    "inv3_no_duplicate_request",
    "inv4_interrupted_handled",
    "inv5_no_unowned_result",
]


def pct(values, p):
    if not values:
        return None
    s = sorted(values)
    k = (len(s) - 1) * p / 100
    lo, hi = int(k), min(int(k) + 1, len(s) - 1)
    return s[lo] + (s[hi] - s[lo]) * (k - lo)


def fmt(v):
    return "-" if v is None else f"{v:.0f}"


def dist(values):
    if not values:
        return "-"
    return (f"n={len(values)} min={fmt(min(values))} p50={fmt(pct(values, 50))} "
            f"p95={fmt(pct(values, 95))} max={fmt(max(values))} mean={fmt(statistics.mean(values))}")


def main(argv):
    out = None
    if "--out" in argv:
        i = argv.index("--out")
        out = argv[i + 1]
        argv = argv[:i] + argv[i + 2:]
    if not argv:
        print(__doc__)
        return 2

    rows = []
    for path in argv:
        with open(path, newline="", encoding="utf-8") as f:
            for r in csv.DictReader(f):
                r["_file"] = path
                rows.append(r)

    lines = ["# PoC-01 Track B - campaign summary", ""]
    by_db = defaultdict(list)
    for r in rows:
        by_db[r["db"]].append(r)

    total_violations = 0
    for db, items in sorted(by_db.items()):
        injections = [r for r in items if r["fault"] not in ("final_quiesced",)]
        finals = [r for r in items if r["fault"] == "final_quiesced"]
        seeds = sorted({r["seed"] for r in items})
        lines += [f"## {db}", "", f"Files: {', '.join(sorted({r['_file'] for r in items}))}  ",
                  f"Seeds: {', '.join(seeds)}  ", f"Injections: {len(injections)}", ""]

        lines += ["| Fault | Injections | " + " | ".join(i.split("_", 1)[0].upper() for i in INVARIANTS)
                  + " | Duration ms (p50 / max) |",
                  "| --- | --- |" + " --- |" * len(INVARIANTS) + " --- |"]
        faults = defaultdict(list)
        for r in injections:
            faults[r["fault"]].append(r)
        for fault, rs in sorted(faults.items()):
            counts = [sum(1 for r in rs if r[i] != "ok") for i in INVARIANTS]
            durs = [float(r["duration_ms"]) for r in rs if r["duration_ms"]]
            lines.append(f"| {fault} | {len(rs)} | " + " | ".join(str(c) for c in counts)
                         + f" | {fmt(pct(durs, 50))} / {fmt(max(durs) if durs else None)} |")
        lines.append("")
        lines.append("Cells count injections after which the verifier reported at least one violation of that invariant.")
        lines.append("")

        failing = [r for r in items if any(r[i] != "ok" for i in INVARIANTS)]
        total_violations += len(failing)
        core = [r for r in injections if r["fault"] in ("core_crash", "server_reboot")]
        ready = [float(r["recovery_ready_ms"]) for r in core if r["recovery_ready_ms"]]
        progress = [float(r["recovery_first_progress_ms"]) for r in core if r["recovery_first_progress_ms"]]
        lines += ["**Recovery after core crash / reboot** (ms, from the kill to the event):", "",
                  f"- core ready (state restored, accepting agents): {dist(ready)}",
                  f"- first step result accepted after restart: {dist(progress)}", ""]

        for r in finals:
            lines += [f"**Final quiesced verification** ({r['_file']}): " + ", ".join(
                f"{i}={r[i]}" for i in INVARIANTS) + f"; runs={r['runs']} final={r['runs_final']} "
                f"interrupted_attempts={r['attempts_interrupted']} stale_results_rejected={r['results_rejected_stale']}; {r['detail']}", ""]
        if failing:
            lines += ["**Rows with violations:**", ""]
            for r in failing[:50]:
                lines.append(f"- seq {r['seq']} {r['fault']} {r['target']}: {r['detail']}")
            lines.append("")

    lines.append(f"Rows with any violation: {total_violations}")
    text = "\n".join(lines) + "\n"
    if out:
        with open(out, "w", encoding="utf-8") as f:
            f.write(text)
    print(text)
    return 0 if total_violations == 0 else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
