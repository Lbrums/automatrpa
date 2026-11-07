"""A minimal step without any SDK (CA-004.2): it speaks the step contract by hand (ADR-007 Part 2, DEC-89).

The mode input picks a behaviour, so one file covers the agent's cases. Standard library only. Test fixture: the
token it prints is fake.
"""
import json
import os
import sys
import threading
import time


def main() -> int:
    start = json.loads(sys.stdin.readline())
    marker = start["marker"]
    inputs = start.get("inputs", {})
    mode = inputs.get("mode", "echo")
    cancelled = threading.Event()

    def send(message: dict) -> None:
        sys.stdout.write(marker + " " + json.dumps(message) + "\n")
        sys.stdout.flush()

    def watch_stdin() -> None:
        for line in sys.stdin:
            if json.loads(line).get("type") == "cancel":
                cancelled.set()
        cancelled.set()  # stdin closed: stop now

    if mode == "no_hello":
        send({"type": "result", "outputs": {}})
        return 0
    if mode == "garbage":
        send({"type": "hello", "protocol_version": 1})
        sys.stdout.write(marker + " this is not json\n")
        sys.stdout.flush()
        time.sleep(30)
        return 0

    send({"type": "hello", "protocol_version": 2 if mode == "wrong_version" else 1, "sdk": {"name": "none", "version": "0"}})
    if mode == "wrong_version":
        time.sleep(30)
        return 0

    threading.Thread(target=watch_stdin, daemon=True).start()

    if mode == "echo":
        token = start.get("credentials", {}).get("auth", {}).get("token", "")
        send({"type": "log", "level": "info", "message": "token is " + token, "fields": {"attempt": start["context"]["attempt_number"]}})
        send({"type": "progress", "fraction": 0.5, "message": "half"})
        send({"type": "heartbeat"})
        print("a plain stdout line")
        print("a stderr line with " + token, file=sys.stderr)
        sys.stderr.flush()
        sys.stdout.flush()
        with open(os.path.join(start["context"]["work_dir"], "scratch.txt"), "w", encoding="utf-8") as scratch:
            scratch.write("left by the step")
        send({"type": "result", "outputs": {"echo": inputs.get("value"), "work_dir_known": bool(start["context"]["work_dir"]), "leak": token}})
        return 0
    if mode == "error_transient":
        send({"type": "error", "category": "transient", "message": "the fake service said try later"})
        return 0
    if mode == "error_permanent":
        send({"type": "error", "category": "permanent", "message": "the fake service refused the input"})
        return 0
    if mode == "slow":
        # Heartbeats by hand while it works (CA-004.5): the SDK does this on its own.
        deadline = time.monotonic() + float(inputs.get("seconds", 2))
        while time.monotonic() < deadline:
            send({"type": "heartbeat"})
            time.sleep(0.1)
        send({"type": "result", "outputs": {"done": True}})
        return 0
    if mode == "error_internal":
        send({"type": "error", "category": "internal", "message": "a step may not say internal"})
        return 0
    if mode == "crash":
        return 3
    if mode == "silent":
        time.sleep(30)
        return 0
    if mode in ("busy", "graceful"):
        # Heartbeats until cancelled; graceful exits on cancel, busy ignores it.
        send({"type": "log", "level": "info", "message": "running " + mode})
        while True:
            send({"type": "heartbeat"})
            if cancelled.wait(0.1):
                if mode == "graceful":
                    return 0
                time.sleep(0.1)
    if mode == "result_then_linger":
        send({"type": "result", "outputs": {"done": True}})
        cancelled.wait(30)
        return 0
    return 2


if __name__ == "__main__":
    sys.exit(main())
