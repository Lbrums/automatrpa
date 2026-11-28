"""std.table.read: rows of a CSV file or an XLSX sheet (RF-014, CA-014.5, RNF-008)."""

from __future__ import annotations

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.files import resolve
from automatrpa.step import PermanentError, StepContext, main
from automatrpa.tabular import read_csv, read_xlsx, table_rows


def handle(ctx: StepContext) -> dict[str, object]:
    path = resolve(ctx.work_dir, ctx.allowed_paths, str(ctx.inputs["path"]))
    kind = str(ctx.inputs.get("format", "csv"))
    header = bool(ctx.inputs.get("header", True))
    if kind == "csv":
        columns, rows = read_csv(
            path,
            encoding=str(ctx.inputs.get("encoding", "utf-8")),
            delimiter=str(ctx.inputs.get("delimiter", ",")),
            quote=str(ctx.inputs.get("quote", '"')),
            header=header,
            types={str(k): str(v) for k, v in (ctx.inputs.get("types") or {}).items()},
        )
    elif kind == "xlsx":
        sheet: str | int = (
            str(ctx.inputs["sheet"]) if ctx.inputs.get("sheet") else int(ctx.inputs.get("sheet_index", 1))
        )
        grid = read_xlsx(path, sheet, ctx.inputs.get("range"))
        if header and grid:
            columns = ["" if c is None else str(c) for c in grid[0]]
            rows = grid[1:]
        else:
            columns = [f"column_{i + 1}" for i in range(max((len(r) for r in grid), default=0))]
            rows = grid
        if len(set(columns)) != len(columns) or "" in columns:
            raise PermanentError("the header row has an empty or repeated column name")
    else:
        raise PermanentError("format must be csv or xlsx")
    ctx.log(f"read {len(rows)} rows", rows=len(rows))
    return {"columns": columns, "rows": table_rows(columns, rows), "row_count": len(rows)}


if __name__ == "__main__":
    main(handle)
