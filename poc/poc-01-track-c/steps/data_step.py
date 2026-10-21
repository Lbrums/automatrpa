"""W3 data workload (PoC-01 Track C, disposable, DEC-50).

Reads the 100,000-row CSV dataset, loads it into an in-memory SQLite
database, runs an aggregate query and writes the result to an XLSX file in
the attempt directory with openpyxl.
"""

import csv
import os
import sqlite3
import sys

from step_contract import run

QUERY = """
SELECT region, product, substr(day, 1, 7) AS month,
       COUNT(*) AS orders, SUM(qty) AS units, ROUND(SUM(qty * price), 2) AS revenue
FROM sales
GROUP BY region, product, month
ORDER BY revenue DESC
"""


def body(step) -> dict:
    from openpyxl import Workbook  # pinned in steps/requirements.txt

    db = sqlite3.connect(":memory:")
    db.execute("CREATE TABLE sales (id INTEGER, day TEXT, region TEXT, product TEXT, qty INTEGER, price REAL)")
    with open(step.inputs["dataset"], newline="", encoding="utf-8") as f:
        reader = csv.reader(f)
        next(reader)
        db.executemany("INSERT INTO sales VALUES (?, ?, ?, ?, ?, ?)", reader)
    rows_in = db.execute("SELECT COUNT(*) FROM sales").fetchone()[0]
    result = db.execute(QUERY).fetchall()
    db.close()

    wb = Workbook(write_only=True)
    ws = wb.create_sheet("summary")
    ws.append(["region", "product", "month", "orders", "units", "revenue"])
    for row in result:
        ws.append(list(row))
    out = os.path.join(step.work_dir, "summary.xlsx")
    wb.save(out)
    return {"workload": "w3", "rows_in": rows_in, "rows_out": len(result), "xlsx_bytes": os.path.getsize(out)}


if __name__ == "__main__":
    sys.exit(run(body))
