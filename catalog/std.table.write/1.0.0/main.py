"""std.table.write: rows to a CSV file or an XLSX sheet (RF-014, CA-014.5, RNF-008)."""

from __future__ import annotations

import os
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.files import resolve
from automatrpa.step import PermanentError, StepContext, main
from automatrpa.tabular import Cell, from_text, write_csv, write_xlsx


def cell(value: object, kind: str | None) -> Cell:
    if value is None or isinstance(value, bool | int | str):
        if kind and isinstance(value, str):
            return from_text(value, kind)
        return value
    raise PermanentError(f"a cell must be text, a number or a boolean, not {type(value).__name__}")


def handle(ctx: StepContext) -> dict[str, object]:
    rows = list(ctx.inputs["rows"])
    if not all(isinstance(row, dict) for row in rows):
        raise PermanentError("rows is a list of objects")
    columns = [str(c) for c in (ctx.inputs.get("columns") or (list(rows[0]) if rows else []))]
    if not columns:
        raise PermanentError("give the columns, or at least one row")
    types = {str(k): str(v) for k, v in (ctx.inputs.get("types") or {}).items()}
    unknown = sorted({key for row in rows for key in row} - set(columns))
    if unknown:
        raise PermanentError("the rows have keys that are not columns: " + ", ".join(unknown))
    grid = [[cell(row.get(c), types.get(c)) for c in columns] for row in rows]
    path = resolve(ctx.work_dir, ctx.allowed_paths, str(ctx.inputs["path"]))
    if path.exists() and not ctx.inputs.get("overwrite", False):
        raise PermanentError(f"{ctx.inputs['path']} exists; set overwrite to replace it")
    kind = str(ctx.inputs.get("format", "csv"))
    header = bool(ctx.inputs.get("header", True))
    if kind == "csv":
        write_csv(
            path,
            columns,
            grid,
            encoding=str(ctx.inputs.get("encoding", "utf-8")),
            delimiter=str(ctx.inputs.get("delimiter", ",")),
            quote=str(ctx.inputs.get("quote", '"')),
            header=header,
        )
    elif kind == "xlsx":
        write_xlsx(path, {str(ctx.inputs.get("sheet", "Sheet1")): ([columns] if header else []) + grid})
    else:
        raise PermanentError("format must be csv or xlsx")
    ctx.log(f"wrote {len(grid)} rows", rows=len(grid))
    outputs: dict[str, object] = {"path": str(path), "row_count": len(grid)}
    work = os.path.realpath(ctx.work_dir)
    if os.path.commonpath([os.path.normcase(str(path)), os.path.normcase(work)]) == os.path.normcase(work):
        outputs["file"] = ctx.artifact(Path(os.path.relpath(path, work)).as_posix())
    return outputs


if __name__ == "__main__":
    main(handle)
