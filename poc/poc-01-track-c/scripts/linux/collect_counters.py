"""Server counters for Track C development runs on Linux (disposable, DEC-50).

Writes the same CSV as scripts/windows/Collect-Counters.ps1, every interval:
  t_ms,cpu_pct,mem_used_pct,disk_queue,processes,handles
Linux numbers are for checking the tooling only; they are not Track C results.

Usage: python3 collect_counters.py <out.csv> [--interval 5]
"""

import argparse
import os
import time


def cpu_times():
    with open("/proc/stat") as f:
        v = [int(x) for x in f.readline().split()[1:]]
    idle = v[3] + v[4]
    return sum(v), idle


def mem_used_pct():
    m = {}
    with open("/proc/meminfo") as f:
        for line in f:
            k, v = line.split(":")
            m[k] = int(v.split()[0])
    return 100.0 * (1 - m["MemAvailable"] / m["MemTotal"])


def disk_in_flight():
    total = 0
    with open("/proc/diskstats") as f:
        for line in f:
            p = line.split()
            if len(p) > 11 and not p[2].startswith(("loop", "ram")):
                total += int(p[11])
    return total


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("out")
    ap.add_argument("--interval", type=float, default=5)
    a = ap.parse_args()
    with open(a.out, "w", buffering=1) as out:
        out.write("t_ms,cpu_pct,mem_used_pct,disk_queue,processes,handles\n")
        prev = cpu_times()
        while True:
            time.sleep(a.interval)
            cur = cpu_times()
            busy = 100.0 * (1 - (cur[1] - prev[1]) / max(1, cur[0] - prev[0]))
            prev = cur
            procs = sum(1 for d in os.listdir("/proc") if d.isdigit())
            with open("/proc/sys/fs/file-nr") as f:
                handles = int(f.read().split()[0])
            out.write(f"{int(time.time() * 1000)},{busy:.1f},{mem_used_pct():.1f},{disk_in_flight()},{procs},{handles}\n")


if __name__ == "__main__":
    main()
