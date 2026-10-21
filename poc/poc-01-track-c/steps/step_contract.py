"""Shared helpers for the PoC-01 Track C load steps (disposable, DEC-50).

Implements the agent <-> step contract of ADR-007 Part 2 (proposed) the same
way as the Track B test step, plus a resource sampler:

* the first stdin line is the agent's start message (protocol version,
  per-attempt marker, context, inputs);
* protocol lines on stdout are "<marker> <json>"; anything else is a log line;
* stdin EOF or a cancel message stops the step immediately;
* like the Track B test step, the step appends "start" and "effect" records to
  the ledger file the agent names (fsynced), so the invariant verifier also
  runs under load.

The sampler measures the step's own process tree (Python plus children such
as the browser) with psutil. It complements, and does not replace, the
server-wide counters the Track C runbook collects.
"""

import json
import os
import sys
import threading
import time

PROTOCOL_VERSION = 1

try:
    import psutil  # pinned in steps/requirements.txt
except ImportError:  # the steps still run; resource figures are then omitted
    psutil = None


class Step:
    def __init__(self) -> None:
        self.start = json.loads(sys.stdin.readline())
        self._marker = self.start["marker"]
        self.inputs = self.start.get("inputs") or {}
        self.context = self.start["context"]
        self.work_dir = self.context["work_dir"]
        self.send({"type": "hello", "protocol": PROTOCOL_VERSION})
        if self.start.get("protocol") != PROTOCOL_VERSION:
            self.fail("permanent", "incompatible protocol version")
            sys.exit(2)
        threading.Thread(target=self._watch_stdin, daemon=True).start()
        self._sampler = _TreeSampler()
        self._t0 = time.monotonic()
        self._ledger("start")

    def _ledger(self, kind: str) -> None:
        path = self.start.get("ledger")
        if not path:
            return
        c = self.context
        record = {"run_id": c["run_id"], "step_key": c["step_key"], "attempt": c["attempt"], "agent_id": c["agent_id"],
                  "pid": os.getpid(), "kind": kind, "t": int(time.time() * 1000)}
        with open(path, "a", encoding="utf-8") as f:
            f.write(json.dumps(record, separators=(",", ":")) + "\n")
            f.flush()
            os.fsync(f.fileno())

    def _watch_stdin(self) -> None:
        # EOF means the agent is gone: never keep running as an orphan.
        for line in sys.stdin:
            try:
                if json.loads(line).get("type") == "cancel":
                    break
            except ValueError:
                continue
        os._exit(70)

    def send(self, msg: dict) -> None:
        sys.stdout.write(self._marker + " " + json.dumps(msg, separators=(",", ":")) + "\n")
        sys.stdout.flush()

    def resources(self) -> dict:
        """Resource use so far. Call before closing child processes (browser)."""
        return {"duration_ms": int((time.monotonic() - self._t0) * 1000), **self._sampler.snapshot()}

    def succeed(self, outputs: dict) -> None:
        self._sampler.stop()
        self._ledger("effect")
        self.send({"type": "result", "outputs": outputs})

    def fail(self, category: str, message: str) -> None:
        self.send({"type": "error", "category": category, "message": message[:1000]})


def run(body) -> int:
    """Runs body(step) -> outputs; any exception becomes a transient error result."""
    step = Step()
    try:
        outputs = body(step)
    except Exception as e:  # reported through the contract, never as a silent exit
        step.fail("transient", f"{type(e).__name__}: {e}")
        return 1
    step.succeed({**outputs, **{k: v for k, v in step.resources().items() if k not in outputs}})
    return 0


class _TreeSampler:
    """Peak resident memory and CPU time of this process and its descendants."""

    def __init__(self, interval_s: float = 0.25) -> None:
        self._peak_rss = 0
        self._cpu = {}  # pid -> last seen user+system seconds (keeps exited children)
        self._stop = threading.Event()
        self._lock = threading.Lock()
        if psutil is not None:
            self._me = psutil.Process()
            threading.Thread(target=self._run, args=(interval_s,), daemon=True).start()

    def _sample(self) -> None:
        procs = [self._me]
        try:
            procs += self._me.children(recursive=True)
        except psutil.Error:
            pass
        rss = 0
        with self._lock:
            for p in procs:
                try:
                    rss += p.memory_info().rss
                    t = p.cpu_times()
                    self._cpu[p.pid] = t.user + t.system
                except psutil.Error:
                    continue
            self._peak_rss = max(self._peak_rss, rss)

    def _run(self, interval_s: float) -> None:
        while not self._stop.wait(interval_s):
            self._sample()

    def snapshot(self) -> dict:
        if psutil is None:
            t = os.times()
            return {"cpu_ms": int((t.user + t.system) * 1000), "tree_measured": False}
        self._sample()
        with self._lock:
            return {
                "cpu_ms": int(sum(self._cpu.values()) * 1000),
                "peak_rss_mb": round(self._peak_rss / 1048576, 1),
                "processes_seen": len(self._cpu),
                "tree_measured": True,
            }

    def stop(self) -> None:
        self._stop.set()
