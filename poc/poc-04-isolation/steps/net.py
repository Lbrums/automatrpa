"""Outbound connection check (RF-029, CA-029.1/2): tries a TCP connection to each target."""

import socket

from common import attempt, result, start

msg = start()
out = {"ok": True, "targets": {}}
for target in msg["inputs"]["targets"]:
    host, port = target.rsplit(":", 1)
    out["targets"][target] = attempt(lambda: socket.create_connection((host, int(port)), timeout=4).close())
result(out)
