"""Test steps of the end-to-end run tests (RF-002), speaking the step contract by hand (DEC-89).

test.echo: outputs the message and its length; a message "boom" fails as permanent. With the credential "auth",
it logs the token through the protocol and on plain stdout, so the tests can check the agent masks it (CA-011.4).
test.add: adds two decimals exactly.
test.slow: records that it started (a file named after its step run and attempt in the folder given as the
first argument), works for the given milliseconds and outputs n + 1; the fault-injection tests (CA-009.1) count
these files to prove that no completed step ran again. Standard library only; values are obviously fake.
"""
import json
import os
import sys
import time
from decimal import Decimal


def main() -> int:
    start = json.loads(sys.stdin.readline())
    marker = start["marker"]

    def send(message: dict) -> None:
        sys.stdout.write(marker + " " + json.dumps(message) + "\n")
        sys.stdout.flush()

    send({"type": "hello", "protocol_version": 1})
    inputs = start["inputs"]
    kind = start["context"]["step_type"]
    if kind == "test.echo":
        if inputs["message"] == "boom":
            send({"type": "error", "category": "permanent", "message": "the fake step was told to fail"})
            return 0
        send({"type": "log", "level": "info", "message": "echoing"})
        auth = start.get("credentials", {}).get("auth")
        if auth is not None:
            send({"type": "log", "level": "info", "message": "using token " + auth["token"]})
            sys.stdout.write("stdout token " + auth["token"] + "\n")
            sys.stdout.flush()
        send({"type": "result", "outputs": {"echo": inputs["message"], "length": len(inputs["message"])}})
    elif kind == "test.slow":
        context = start["context"]
        name = context["step_run_id"] + "." + context["attempt_id"]
        with open(os.path.join(sys.argv[1], name), "x", encoding="utf-8"):
            pass
        time.sleep(inputs["work_ms"] / 1000)
        send({"type": "result", "outputs": {"n": inputs["n"] + 1}})
    elif kind == "test.add":
        send({"type": "result", "outputs": {"total": str(Decimal(inputs["a"]) + Decimal(inputs["b"]))}})
    else:
        send({"type": "error", "category": "permanent", "message": "unknown test step " + kind})
    return 0


if __name__ == "__main__":
    sys.exit(main())
