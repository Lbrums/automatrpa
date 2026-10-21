"""Test web application and simulated API for PoC-01 Track C (disposable, DEC-50).

Runs on the support machine, never on the server being measured. Standard
library only, so the support machine needs nothing but Python.

  /page/1 .. /page/10  HTML pages with text, a table and links (W1)
  /form                form; POST /form returns a page with #confirmation (W1)
  /api/items?page=N    about 100 KB of JSON, deterministic per page (W2)
  /healthz             "ok"
  /stats               request counters as JSON

Usage: python test_server.py [--host 0.0.0.0] [--port 8080]
"""

import argparse
import html
import json
import random
import threading
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PAGES = 10
ITEMS_TARGET_BYTES = 100 * 1024

_counters = {"pages": 0, "forms": 0, "api": 0, "errors": 0}
_lock = threading.Lock()


def _count(key: str) -> None:
    with _lock:
        _counters[key] += 1


def _page(i: int) -> bytes:
    rng = random.Random(i)
    rows = "".join(
        f"<tr><td>{r}</td><td>Item {rng.randint(1000, 9999)}</td><td>{rng.uniform(1, 500):.2f}</td></tr>"
        for r in range(1, 101)
    )
    paragraphs = "".join(
        f"<p>Section {s} of page {i}. " + " ".join(f"word{rng.randint(1, 5000)}" for _ in range(120)) + "</p>"
        for s in range(1, 9)
    )
    nav = " ".join(f'<a href="/page/{n}">Page {n}</a>' for n in range(1, PAGES + 1))
    return (
        f"<!doctype html><html><head><meta charset='utf-8'><title>Test page {i}</title></head>"
        f"<body><nav>{nav} <a href='/form'>Form</a></nav><h1>Test page {i}</h1>{paragraphs}"
        f"<table><thead><tr><th>#</th><th>Name</th><th>Price</th></tr></thead><tbody>{rows}</tbody></table>"
        "</body></html>"
    ).encode()


FORM = (
    "<!doctype html><html><head><meta charset='utf-8'><title>Form</title></head><body>"
    "<h1>Registration</h1><form method='post' action='/form'>"
    "<label>Name <input id='name' name='name' required></label>"
    "<label>E-mail <input id='email' name='email' type='email' required></label>"
    "<label>Plan <select id='plan' name='plan'><option value='minimum'>Minimum</option>"
    "<option value='base'>Base</option><option value='high'>High</option></select></label>"
    "<label>Notes <textarea id='notes' name='notes'></textarea></label>"
    "<button id='submit' type='submit'>Send</button></form></body></html>"
).encode()


def _items(page: int) -> bytes:
    rng = random.Random(10_000 + page)
    items, size, n = [], 20, 0
    while size < ITEMS_TARGET_BYTES:
        n += 1
        item = {
            "id": page * 100_000 + n,
            "sku": f"SKU-{rng.randint(100000, 999999)}",
            "name": "Product " + " ".join(f"w{rng.randint(1, 999)}" for _ in range(6)),
            "price": round(rng.uniform(1, 999), 2),
            "qty": rng.randint(0, 500),
            "tags": [f"t{rng.randint(1, 50)}" for _ in range(4)],
            "description": "x" * rng.randint(200, 400),
        }
        items.append(item)
        size += len(json.dumps(item)) + 1
    return json.dumps({"page": page, "count": len(items), "items": items}, separators=(",", ":")).encode()


_PAGES = {i: _page(i) for i in range(1, PAGES + 1)}
_ITEMS_CACHE: dict = {}


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):  # keep the support machine quiet
        pass

    def _send(self, code: int, body: bytes, ctype: str) -> None:
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        url = urllib.parse.urlparse(self.path)
        parts = url.path.strip("/").split("/")
        if url.path == "/healthz":
            return self._send(200, b"ok", "text/plain")
        if url.path == "/stats":
            with _lock:
                return self._send(200, json.dumps(_counters).encode(), "application/json")
        if len(parts) == 2 and parts[0] == "page" and parts[1].isdigit() and int(parts[1]) in _PAGES:
            _count("pages")
            return self._send(200, _PAGES[int(parts[1])], "text/html; charset=utf-8")
        if url.path == "/form":
            _count("pages")
            return self._send(200, FORM, "text/html; charset=utf-8")
        if url.path == "/api/items":
            q = urllib.parse.parse_qs(url.query)
            page = int(q.get("page", ["1"])[0])
            if not 1 <= page <= 1000:
                _count("errors")
                return self._send(400, b'{"error":"page out of range"}', "application/json")
            body = _ITEMS_CACHE.get(page)
            if body is None:
                body = _ITEMS_CACHE.setdefault(page, _items(page))
            _count("api")
            return self._send(200, body, "application/json")
        _count("errors")
        return self._send(404, b"not found", "text/plain")

    def do_POST(self):
        if self.path != "/form":
            _count("errors")
            return self._send(404, b"not found", "text/plain")
        length = min(int(self.headers.get("Content-Length", "0")), 64 * 1024)
        fields = urllib.parse.parse_qs(self.rfile.read(length).decode("utf-8", "replace"))
        name = html.escape(fields.get("name", [""])[0][:200])
        _count("forms")
        body = (
            "<!doctype html><html><head><meta charset='utf-8'><title>Done</title></head><body>"
            f"<p id='confirmation'>Received: {name}</p></body></html>"
        ).encode()
        return self._send(200, body, "text/html; charset=utf-8")


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default="0.0.0.0")
    ap.add_argument("--port", type=int, default=8080)
    a = ap.parse_args()
    server = ThreadingHTTPServer((a.host, a.port), Handler)
    server.daemon_threads = True
    print(f"test server on {a.host}:{a.port}", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
