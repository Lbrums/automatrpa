"""A step written with the Python SDK whose outputs are files (RF-010, CA-010.3): test.rows writes a table of
``rows`` rows with ``ctx.table``, keeps a fake screenshot, and returns a report artifact and a text of ``text_bytes``
characters, which the agent moves to a file when it goes over the inline limit. Values are obviously fake.
"""

import sys
from decimal import Decimal
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.step import StepContext, main  # noqa: E402


def handle(ctx: StepContext) -> dict[str, object]:
    rows = int(ctx.inputs["rows"])
    table = ctx.table(
        "out/rows.jsonl",
        ([i, f"fake customer {i} " + "z" * 40, Decimal(i) / 100, None if i % 7 == 0 else i % 2 == 0] for i in range(1, rows + 1)),
    )
    ctx.path("report.txt").write_text("fake report", encoding="utf-8")
    ctx.path("shot.png").write_bytes(b"\x89PNG fake")
    ctx.keep("shot.png", name="screen", media_type="image/png")
    return {"rows": table, "report": ctx.artifact("report.txt", media_type="text/plain"), "text": "t" * int(ctx.inputs["text_bytes"])}


if __name__ == "__main__":
    main(handle)
