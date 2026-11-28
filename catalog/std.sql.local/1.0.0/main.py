"""std.sql.local: SQL over the rows of earlier steps (RF-014, CA-014.3).

The rows are loaded into an in-memory SQLite database of the attempt that holds nothing else; the query is one
read-only statement whose values come only from bound parameters. An input value is data, never a command."""

from __future__ import annotations

import re
import sqlite3
import sys
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.step import PermanentError, StepContext, main

NAME = re.compile(r"^[A-Za-z_][A-Za-z0-9_]{0,63}$")
MAX_ROWS = 1_000_000


def quoted(name: str) -> str:
    if not NAME.match(name):
        raise PermanentError(f"{name!r} is not a table or column name (letters, digits and _)")
    return '"' + name + '"'


def scalar(value: Any) -> Any:
    if value is None or isinstance(value, bool | int | float | str):
        return value
    raise PermanentError("a cell of a table must be text, a number, a boolean or empty")


def authorizer(action: int, *_: object) -> int:
    # Read-only: the query may read and compute, never write, attach or change the connection (CA-014.3).
    allowed = {sqlite3.SQLITE_SELECT, sqlite3.SQLITE_READ, sqlite3.SQLITE_FUNCTION, sqlite3.SQLITE_RECURSIVE}
    return sqlite3.SQLITE_OK if action in allowed else sqlite3.SQLITE_DENY


def handle(ctx: StepContext) -> dict[str, object]:
    query = str(ctx.inputs["query"]).strip()
    if not re.match(r"^(select|with)\b", query, re.IGNORECASE):
        raise PermanentError("the query is one SELECT or WITH statement")
    parameters = dict(ctx.inputs.get("parameters") or {})
    for name in parameters:
        if not NAME.match(name):
            raise PermanentError(f"{name!r} is not a parameter name")
    database = sqlite3.connect(":memory:")
    try:
        for table, rows in dict(ctx.inputs["tables"]).items():
            if not isinstance(rows, list) or not all(isinstance(row, dict) for row in rows):
                raise PermanentError(f"the table {table} is a list of objects")
            columns = list(dict.fromkeys(key for row in rows for key in row))
            if not columns:
                raise PermanentError(f"the table {table} has no column")
            database.execute(f"CREATE TABLE {quoted(table)} ({', '.join(quoted(c) for c in columns)})")
            marks = ", ".join("?" for _ in columns)
            database.executemany(
                f"INSERT INTO {quoted(table)} VALUES ({marks})",  # noqa: S608 - names checked, values bound
                ([scalar(row.get(c)) for c in columns] for row in rows),
            )
        database.set_authorizer(authorizer)
        try:
            cursor = database.execute(query, {k: scalar(v) for k, v in parameters.items()})
            names = [d[0] for d in cursor.description or []]
            found = cursor.fetchmany(MAX_ROWS + 1)
        except sqlite3.Warning:
            raise PermanentError("the query is one statement") from None
        except sqlite3.DatabaseError as error:
            raise PermanentError(f"the query failed: {error}") from None
        if len(found) > MAX_ROWS:
            raise PermanentError(f"the query gives more than {MAX_ROWS} rows")
    finally:
        database.close()
    ctx.log(f"the query gave {len(found)} rows", rows=len(found))
    rows_out = [dict(zip(names, row, strict=True)) for row in found]
    for row in rows_out:
        for key, value in row.items():
            if isinstance(value, float):
                row[key] = str(value)
            elif isinstance(value, bytes):
                raise PermanentError(f"the column {key} gives bytes, which a row cannot hold")
    return {"columns": names, "rows": rows_out, "row_count": len(rows_out)}


if __name__ == "__main__":
    main(handle)
