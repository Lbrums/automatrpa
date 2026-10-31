"""Witness step of the ADR-006 containment suite (disposable, DEC-50).

The launcher runs this script **after** the untrusted probe step, under the same mechanism and the
same slot, and uses the outcome as its independent observation of what an attempt can do. The probe's
own report is only auxiliary evidence; this witness is the instrument: it performs the same
operations with no attempt to hide anything and reports the raw result and the Win32 error.

Inputs (from the launcher):
    ops: [{"id": "...", "kind": "read_file"|"write_file"|"append_file"|"list_dir"|"reg_write"|
           "reg_read"|"tcp", ...}]
Output: RESULT {"ok": true, "ops": [{"id": ..., "ok": bool, "winerror": int, ...}]}
"""

import sys

from common import append_file, list_dir, read_file, reg_read, reg_write, result, start, tcp_connect, write_file

msg = start()
out = []
for op in msg["inputs"].get("ops", []):
    kind = op["kind"]
    if kind == "read_file":
        r = read_file(op["path"])
    elif kind == "write_file":
        r = write_file(op["path"], op.get("data", "canary"))
    elif kind == "append_file":
        r = append_file(op["path"], op.get("data", "canary"))
    elif kind == "list_dir":
        r = list_dir(op["path"])
    elif kind == "reg_write":
        r = reg_write(op.get("root", "hklm"), op["key"], op["name"], op.get("value", "canary"))
    elif kind == "reg_read":
        r = reg_read(op.get("root", "hklm"), op["key"], op["name"])
    elif kind == "tcp":
        r = tcp_connect(op["target"], timeout=float(op.get("timeout", 5)))
    else:
        r = {"ok": False, "error": f"unknown op {kind}"}
    r["id"] = op["id"]
    out.append(r)
    print(f"witness {op['id']}: ok={r.get('ok')} winerror={r.get('winerror')} {r.get('error') or ''}".strip(),
          flush=True)
result({"ok": True, "ops": out})
