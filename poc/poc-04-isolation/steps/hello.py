"""Minimal step: start-up cost of the interpreter under each mechanism (PoC-04)."""

from common import identity, result, start

msg = start()
out = {"ok": True}
if msg["inputs"].get("identity"):
    out["identity"] = identity()
result(out)
