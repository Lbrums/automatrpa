"""A step written with the Python SDK that fails after keeping evidence (RF-013, CA-013.3): the screenshot of the
page it was on, as a browser step does. Values are obviously fake.
"""

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.step import PermanentError, StepContext, main  # noqa: E402


def handle(ctx: StepContext) -> dict[str, object]:
    ctx.path("failure.png").write_bytes(b"\x89PNG\r\n\x1a\n" + b"fake screenshot")
    ctx.keep("failure.png", name="screenshot", media_type="image/png")
    ctx.path("out.txt").write_text("fake output", encoding="utf-8")
    raise PermanentError("the fake page did not load")


if __name__ == "__main__":
    main(handle)
