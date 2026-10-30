"""Summarises PoC-04 results (one results.json per VM) into a Markdown report.

usage: python3 summarize.py <dir with ws2019/ ws2022/ ws2025/> > summary.md
"""

import json
import pathlib
import statistics
import sys

MODES = ["m0-job", "m1-slot", "m2-slot-low", "m3-slot-appcontainer", "m4-appcontainer"]


def pct(values, p):
    if not values:
        return None
    values = sorted(values)
    k = (len(values) - 1) * p / 100
    lo, hi = int(k), min(int(k) + 1, len(values) - 1)
    return values[lo] + (values[hi] - values[lo]) * (k - lo)


def fmt(v, digits=0):
    return "–" if v is None else f"{v:.{digits}f}"


def ok(r):
    return r["Outcome"] == "exited" and bool((r.get("Result") or {}).get("ok"))


def load(root):
    out = {}
    for vm in sorted(pathlib.Path(root).iterdir()):
        f = next(vm.rglob("results.json"), None)
        if f:
            out[vm.name] = json.loads(f.read_text(encoding="utf-8-sig"))
    return out


def main(root):
    data = load(root)
    print("# PoC-04 results\n")
    for vm, d in data.items():
        env = d["environment"]
        runs = d["runs"]
        print(f"## {vm} — {env['os']}, {env['processors']} vCPU\n")
        print(f"LogonUser (batch), 10 calls: median {fmt(statistics.median(env['logon_ms']), 1)} ms, "
              f"max {fmt(max(env['logon_ms']), 1)} ms.\n")
        notes = {k: v for k, v in env.get("notes", {}).items()}
        if notes:
            print("Notes: " + "; ".join(f"`{k}` = {v}" for k, v in notes.items()) + "\n")

        print("| Mode | Identity (user, integrity, AppContainer, privileges) |")
        print("| --- | --- |")
        for r in runs:
            if r["phase"].startswith("identity"):
                res = r.get("Result") or {}
                ident = res.get("identity")
                text = (f"{ident['user']}, {ident['integrity']}, {ident['appcontainer']}, {', '.join(ident['privileges'])}"
                        if ident else f"failed: {r.get('StartError') or (r['Stderr'] or [''])[-1]}")
                label = r["Mode"] + (" (service logon)" if r["phase"] == "identity-service-logon" else "")
                print(f"| {label} | {text} |")
        print()

        print("| Mode | hello ok | hello p50 / p95 ms | prep p50 ms | end p50 ms | browser ok | browser p50 / p95 ms "
              "| browser peak MB p50 | 2 concurrent browsers p50 ms | Chromium sandbox: all UI limits / none |")
        print("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |")
        for m in MODES:
            mr = [r for r in runs if r["Mode"] == m]
            if not mr:
                continue
            hello = [r for r in mr if r["phase"] == "hello"]
            hello_ok = [r["FirstLineMs"] for r in hello if ok(r)]
            browser = [r for r in mr if r["phase"] == "browser"]
            browser_ok = [r for r in browser if ok(r)]
            btime = [r["RunMs"] for r in browser_ok]
            conc = [r["RunMs"] for r in mr if r["phase"] == "browser-concurrent" and ok(r)]
            sb = [r for r in mr if r["phase"] == "browser-sandbox"]
            sbn = [r for r in mr if r["phase"] == "browser-sandbox-noui"]
            print(f"| {m} | {len(hello_ok)}/{len(hello)} | {fmt(pct(hello_ok, 50))} / {fmt(pct(hello_ok, 95))} "
                  f"| {fmt(pct([r['PrepMs'] for r in hello], 50), 1)} | {fmt(pct([r['EndMs'] for r in hello], 50), 1)} "
                  f"| {len(browser_ok)}/{len(browser)} | {fmt(pct(btime, 50))} / {fmt(pct(btime, 95))} "
                  f"| {fmt(pct([r['PeakJobMemoryMb'] for r in browser_ok], 50))} | {fmt(pct(conc, 50))} "
                  f"| {sum(ok(r) for r in sb)}/{len(sb)} / {sum(ok(r) for r in sbn)}/{len(sbn)} |")
        print()

        cleanup = [r for r in runs if r["Outcome"] != "start_failed"]
        print(f"Attempt directories removed: {sum(r['CleanupOk'] for r in cleanup)}/{len(cleanup)}; "
              f"needed impersonation: {sum(r['CleanupNeededImpersonation'] for r in cleanup)}; "
              f"processes left in the job after terminate: {sum(r['ActiveAfterTerminate'] for r in cleanup)}.\n")

        net = [r for r in runs if r["phase"] == "net"]
        if net:
            print("| Mode | Outbound connections (allowed 1.1.1.1:443, not allowed 9.9.9.9:443) |")
            print("| --- | --- |")
            for r in net:
                targets = (r.get("Result") or {}).get("targets")
                text = ", ".join(f"{t}: {'connected' if v['ok'] else 'blocked (' + v['error'][:60] + ')'}"
                                 for t, v in targets.items()) if targets else f"failed: {r.get('StartError')}"
                print(f"| {r['Mode']} | {text} |")
            print()


if __name__ == "__main__":
    main(sys.argv[1])
