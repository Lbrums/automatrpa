"""std.data.csv_sum: the exact sum of one column of CSV text (the data scenario of M3)."""

import csv
import io
import sys
from decimal import Decimal, InvalidOperation
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.step import PermanentError, StepContext, main  # noqa: E402


def handle(ctx: StepContext) -> dict[str, object]:
    reader = csv.DictReader(io.StringIO(str(ctx.inputs["csv"]), newline=""))
    column = str(ctx.inputs["column"])
    if reader.fieldnames is None or column not in reader.fieldnames:
        raise PermanentError(f"the CSV has no column {column!r}")
    total = Decimal(0)
    rows = 0
    for line, row in enumerate(reader, start=2):
        try:
            total += Decimal((row[column] or "").strip())
        except InvalidOperation:
            raise PermanentError(f"line {line}: {column} is not a number") from None
        rows += 1
    ctx.log(f"summed {rows} rows")
    return {"rows": rows, "total": total}


if __name__ == "__main__":
    main(handle)
