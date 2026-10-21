"""W2 API workload (PoC-01 Track C, disposable, DEC-50).

Makes 50 HTTP calls to the simulated service (about 100 KB of JSON each) and
writes every item into a table of a SQLite file in the attempt directory,
the way run tabular data is kept (AP-07). Standard library only.
"""

import json
import os
import sqlite3
import sys
import urllib.request

from step_contract import run


def body(step) -> dict:
    base = step.inputs["base_url"].rstrip("/")
    calls = int(step.inputs.get("calls", 50))
    db = sqlite3.connect(os.path.join(step.work_dir, "output.sqlite"))
    db.execute("CREATE TABLE items (call INTEGER, id INTEGER, sku TEXT, name TEXT, price REAL, qty INTEGER, tags TEXT)")
    received = rows = 0
    for call in range(1, calls + 1):
        with urllib.request.urlopen(f"{base}/api/items?page={call}", timeout=30) as r:
            payload = r.read()
        received += len(payload)
        items = json.loads(payload)["items"]
        db.executemany(
            "INSERT INTO items VALUES (?, ?, ?, ?, ?, ?, ?)",
            [(call, it["id"], it["sku"], it["name"], it["price"], it["qty"], ",".join(it["tags"])) for it in items],
        )
        rows += len(items)
    db.commit()
    db.close()
    return {"workload": "w2", "calls": calls, "bytes_received": received, "rows_written": rows}


if __name__ == "__main__":
    sys.exit(run(body))
