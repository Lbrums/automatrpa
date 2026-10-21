"""Test step for PoC-01 Track B (disposable, DEC-50).

Implements the minimal agent <-> step contract of the PROPOSED ADR-007 Part 2,
without an SDK (standard library only):

* the first stdin line is the agent's start message; it carries the protocol
  version, the per-attempt marker, the context and the inputs;
* every protocol line on stdout is "<marker> <json>"; anything else printed is
  just a log line;
* if stdin reaches EOF (the agent died) or a cancel message arrives, the step
  stops immediately without producing its effect.

The "external effect" is simulated by appending a line to a ledger file, which
the invariant verifier reads to detect re-execution of completed steps.
"""

import json
import os
import sys
import threading
import time

PROTOCOL_VERSION = 1

_stop = threading.Event()


def _watch_stdin() -> None:
    # EOF means the agent is gone: never keep running as an orphan.
    for line in sys.stdin:
        try:
            if json.loads(line).get("type") == "cancel":
                break
        except ValueError:
            continue
    _stop.set()
    os._exit(70)


def _ledger(path: str, record: dict) -> None:
    with open(path, "a", encoding="utf-8") as f:
        f.write(json.dumps(record, separators=(",", ":")) + "\n")
        f.flush()
        os.fsync(f.fileno())


def main() -> int:
    start = json.loads(sys.stdin.readline())
    marker = start["marker"]

    def send(msg: dict) -> None:
        sys.stdout.write(marker + " " + json.dumps(msg, separators=(",", ":")) + "\n")
        sys.stdout.flush()

    send({"type": "hello", "protocol": PROTOCOL_VERSION})
    if start.get("protocol") != PROTOCOL_VERSION:
        send({"type": "error", "category": "permanent", "message": "incompatible protocol version"})
        return 2

    threading.Thread(target=_watch_stdin, daemon=True).start()

    ctx = start["context"]
    base = {
        "run_id": ctx["run_id"],
        "step_key": ctx["step_key"],
        "attempt": ctx["attempt"],
        "agent_id": ctx["agent_id"],
        "pid": os.getpid(),
    }
    ledger = start["ledger"]
    _ledger(ledger, {**base, "kind": "start", "t": int(time.time() * 1000)})
    print(f"working on {ctx['step_key']} attempt {ctx['attempt']}")  # plain log line

    deadline = time.monotonic() + start["inputs"].get("sleep_ms", 500) / 1000.0
    while time.monotonic() < deadline:
        if _stop.wait(0.02):
            return 70

    if _stop.is_set():
        return 70
    _ledger(ledger, {**base, "kind": "effect", "t": int(time.time() * 1000)})
    send({"type": "result", "outputs": {"step": ctx["step_key"], "attempt": ctx["attempt"]}})
    return 0


if __name__ == "__main__":
    sys.exit(main())
