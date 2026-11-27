"""A step written with the Python SDK (RF-004, DEC-13): the SDK side of the conformance suite (CA-004.1).

It behaves like minimal_step.py for every mode the suite shares, so the agent sees the same contract from a
step with the SDK and from one without it. Test fixture: the token it logs is fake.
"""

import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.step import CancelledError, PermanentError, StepContext, TransientError, main  # noqa: E402


def handle(ctx: StepContext) -> dict[str, object] | None:
    mode = ctx.inputs.get("mode", "echo")
    if mode == "echo":
        token = ctx.credentials["auth"]["token"]
        ctx.log("token is " + token, attempt=ctx.attempt_number)
        ctx.progress(0.5, "half")
        print("a plain stdout line")
        print("a stderr line with " + token, file=sys.stderr)
        sys.stderr.flush()
        (ctx.work_dir / "scratch.txt").write_text("left by the step", encoding="utf-8")
        return {"echo": ctx.inputs.get("value"), "work_dir_known": ctx.work_dir.is_dir(), "leak": token}
    if mode == "error_transient":
        raise TransientError("the fake service said try later")
    if mode == "error_permanent":
        raise PermanentError("the fake service refused the input")
    if mode == "error_secret":
        raise PermanentError("login refused for " + ctx.credentials["auth"]["token"])
    if mode == "crash":
        raise RuntimeError("the step code broke")
    if mode == "slow":
        time.sleep(float(ctx.inputs.get("seconds", 2)))  # the SDK keeps the heartbeat going
        return {"done": True}
    if mode in ("busy", "graceful"):
        ctx.log("running " + mode)
        while True:
            if ctx.wait_cancelled(0.1) and mode == "graceful":
                ctx.raise_if_cancelled()
    raise CancelledError  # an unknown mode: end without a result


if __name__ == "__main__":
    main(handle)
