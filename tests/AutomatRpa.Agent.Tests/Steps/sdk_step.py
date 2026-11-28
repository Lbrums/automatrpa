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
    if mode == "allowed":
        return {"allowed": [str(p) for p in ctx.allowed_paths]}
    if mode == "browsers":
        return {"browsers": [f"{b.name} {b.version} {b.path}" for b in ctx.browsers.values()]}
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
    if mode == "table":
        # RF-010, CA-010.3: rows well above the inline limit, written with ctx.table; one cell holds the secret.
        rows = int(ctx.inputs.get("rows", 3))
        token = ctx.credentials["auth"]["token"]
        lines = ([i, f"row {i} " + "x" * 40, token if i == 1 else "plain"] for i in range(1, rows + 1))
        (ctx.work_dir / "shot.png").write_bytes(bytes(range(256)) * 4)
        ctx.keep("shot.png", name="screen", media_type="image/png")
        (ctx.work_dir / "out").mkdir()
        (ctx.work_dir / "out" / "report.bin").write_bytes(b"\x00\x01binary")
        return {
            "rows": ctx.table("rows.jsonl", lines),
            "report": ctx.artifact("out/report.bin", media_type="application/octet-stream"),
        }
    if mode == "big_output":
        return {"text": "y" * (2 * 1024 * 1024), "small": 1}
    if mode == "escape":
        return {"report": {"path": ctx.inputs["escape_path"]}}
    if mode == "link":
        target = Path(ctx.inputs["outside"])
        (ctx.work_dir / "link.bin").symlink_to(target)
        return {"report": {"path": "link.bin"}}
    raise CancelledError  # an unknown mode: end without a result


if __name__ == "__main__":
    main(handle)
