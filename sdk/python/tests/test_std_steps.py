"""Tests of the standard step library (RF-014, RNF-008) with doubles of the integrations: a local HTTP server, a
local SMTP server and files in temporary folders. Each step runs as a process through the local runner, as on an
agent. Credentials and addresses are obviously fake."""

from __future__ import annotations

import base64
import importlib.util
import json
import os
import shutil
import socket
import socketserver
import ssl
import subprocess
import tempfile
import threading
import zipfile
from collections.abc import Callable, Iterator
from dataclasses import dataclass
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

import pytest

from automatrpa import local

CATALOG = Path(__file__).resolve().parents[3] / "catalog"


def step(name: str) -> Path:
    return CATALOG / name / "1.0.0"


@pytest.fixture(autouse=True)
def no_proxy(monkeypatch: pytest.MonkeyPatch) -> None:
    # The doubles listen on the loopback; a proxy of the machine running the tests must not stand in between.
    for name in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy", "ALL_PROXY", "all_proxy"):
        monkeypatch.delenv(name, raising=False)


# -- CA-014.1: documentation with an example, and tests ---------------------------------------------------------


def test_ca_014_1_every_standard_step_type_has_documentation_with_an_example_and_tests() -> None:
    tested = Path(__file__).read_text(encoding="utf-8")
    folders = sorted(CATALOG.glob("std.*/*/manifest.json"))
    assert len(folders) >= 9
    for manifest_path in folders:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        readme = (manifest_path.parent / "README.md").read_text(encoding="utf-8")
        assert f"# {manifest['name']}" in readme, manifest_path
        assert "## Example" in readme, manifest_path
        assert f"uses: {manifest['name']}@{manifest['version']}" in readme, manifest_path
        for name in manifest.get("inputs") or {}:
            assert f"`{name}`" in readme, (manifest_path, name)
        # Tested here, or in the product's tests for the steps of the M3 demonstration (DEC-116).
        assert manifest["name"] in tested or manifest["name"] in DEMONSTRATION_STEPS, manifest["name"]


DEMONSTRATION_STEPS = {"std.http.get_json", "std.data.csv_sum", "std.web.page_title"}


# -- HTTP --------------------------------------------------------------------------------------------------------


class Recorder(BaseHTTPRequestHandler):
    seen: list[dict[str, Any]]

    def log_message(self, format: str, *args: object) -> None:
        pass

    def _answer(self) -> None:
        length = int(self.headers.get("Content-Length", "0"))
        body = self.rfile.read(length) if length else b""
        self.seen.append(
            {"method": self.command, "path": self.path, "headers": dict(self.headers.items()), "body": body}
        )
        if self.path.startswith("/redirect?to="):
            self.send_response(302)
            self.send_header("Location", self.path.split("=", 1)[1])
            self.send_header("Content-Length", "0")
            self.end_headers()
        elif self.path.startswith("/token"):
            self._send(
                200, "application/json", json.dumps({"access_token": "FAKE-access", "token_type": "Bearer"}).encode()
            )
        elif self.path.startswith("/missing"):
            self._send(404, "text/plain", b"not here")
        elif self.path.startswith("/busy"):
            self._send(503, "text/plain", b"later")
        elif self.path.startswith("/list"):
            self._send(200, "application/json", b'[{"id": 1}, {"id": 2}]')
        elif self.path.startswith("/latin"):
            self._send(200, "text/plain; charset=iso-8859-1", "ação".encode("latin-1"))
        elif self.path.startswith("/binary"):
            self._send(200, "application/octet-stream", bytes(range(256)))
        else:
            self._send(200, "application/json", json.dumps({"ok": True, "method": self.command}).encode())

    def _send(self, status: int, content_type: str, body: bytes) -> None:
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    do_GET = do_POST = do_PUT = do_PATCH = do_DELETE = _answer  # noqa: N815 - the names http.server calls


@pytest.fixture
def server() -> Iterator[tuple[str, list[dict[str, Any]]]]:
    seen: list[dict[str, Any]] = []
    handler = type("Handler", (Recorder,), {"seen": seen})
    httpd = ThreadingHTTPServer(("127.0.0.1", 0), handler)
    thread = threading.Thread(target=httpd.serve_forever, daemon=True)
    thread.start()
    try:
        yield f"http://127.0.0.1:{httpd.server_address[1]}", seen
    finally:
        httpd.shutdown()
        httpd.server_close()


@pytest.fixture
def secure_server(
    certificate: tuple[Path, Path], monkeypatch: pytest.MonkeyPatch
) -> Iterator[tuple[str, list[dict[str, Any]]]]:
    seen: list[dict[str, Any]] = []
    handler = type("Handler", (Recorder,), {"seen": seen})
    httpd = ThreadingHTTPServer(("127.0.0.1", 0), handler)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(*certificate)
    httpd.socket = context.wrap_socket(httpd.socket, server_side=True)
    httpd.handle_error = lambda *_: None  # type: ignore[method-assign] # a refused handshake is an expected end
    # The step trusts the throwaway certificate as it would a company's own authority.
    monkeypatch.setenv("SSL_CERT_FILE", str(certificate[0]))
    threading.Thread(target=httpd.serve_forever, daemon=True).start()
    try:
        yield f"https://localhost:{httpd.server_address[1]}", seen
    finally:
        httpd.shutdown()
        httpd.server_close()


def test_http_methods_headers_query_and_json_bodies(server: tuple[str, list[dict[str, Any]]]) -> None:
    url, seen = server
    for method in ("GET", "POST", "PUT", "PATCH", "DELETE"):
        result = local.run(step("std.http.request"), {"method": method, "url": url + "/x", "json": {"n": 1}})
        assert (result.status, result.outputs["status"], result.outputs["json"]) == (
            "succeeded",
            200,
            {"ok": True, "method": method},
        ), result.message
    assert [s["method"] for s in seen] == ["GET", "POST", "PUT", "PATCH", "DELETE"]
    assert json.loads(seen[1]["body"]) == {"n": 1}
    assert seen[1]["headers"]["Content-Type"] == "application/json"
    result = local.run(
        step("std.http.request"), {"url": url + "/q?a=1", "query": {"b": "x y"}, "headers": {"X-Fake": "1"}}
    )
    assert result.status == "succeeded"
    assert seen[-1]["path"] == "/q?a=1&b=x+y"
    assert seen[-1]["headers"]["X-Fake"] == "1"
    listed = local.run(step("std.http.request"), {"url": url + "/list"})
    assert listed.outputs["items"] == [{"id": 1}, {"id": 2}]


def test_http_authentication_from_the_vault_over_https_only_and_never_in_the_logs(
    secure_server: tuple[str, list[dict[str, Any]]], server: tuple[str, list[dict[str, Any]]]
) -> None:
    url, seen = secure_server
    plain, plain_seen = server
    basic = local.run(
        step("std.http.request"),
        {"url": url + "/a", "auth": "basic"},
        {"auth": {"kind": "username_password", "username": "fake-user", "password": "FAKE-pass"}},
    )
    assert basic.status == "succeeded"
    assert seen[-1]["headers"]["Authorization"] == "Basic " + base64.b64encode(b"fake-user:FAKE-pass").decode()
    token = local.run(
        step("std.http.request"), {"url": url + "/a", "auth": "token"}, {"auth": {"kind": "token", "token": "FAKE-tok"}}
    )
    assert token.status == "succeeded"
    assert seen[-1]["headers"]["Authorization"] == "Bearer FAKE-tok"
    oauth = local.run(
        step("std.http.request"),
        {"url": url + "/a", "auth": "oauth2_client_credentials"},
        {
            "auth": {
                "kind": "oauth_client",
                "client_id": "fake-id",
                "client_secret": "FAKE-secret",
                "token_url": url + "/token",
                "scope": "read",
            }
        },
    )
    assert oauth.status == "succeeded", oauth.message
    assert seen[-2]["path"] == "/token"
    assert b"grant_type=client_credentials" in seen[-2]["body"]
    assert seen[-1]["headers"]["Authorization"] == "Bearer FAKE-access"
    for result in (basic, token, oauth):
        assert all(
            "FAKE-pass" not in line and "FAKE-tok" not in line and "FAKE-secret" not in line for line in result.logs
        )
    missing = local.run(step("std.http.request"), {"url": url + "/a", "auth": "token"})
    assert (missing.status, missing.category) == ("failed", "permanent")
    wrong = local.run(
        step("std.http.request"), {"url": url + "/a", "auth": "basic"}, {"auth": {"kind": "token", "token": "FAKE"}}
    )
    assert "does not fit" in (wrong.message or "")
    # A credential never goes in clear text: not to an http:// address, a token_url of http, or down a redirect.
    token_credential = {"auth": {"kind": "token", "token": "FAKE-tok"}}
    clear = local.run(step("std.http.request"), {"url": plain + "/a", "auth": "token"}, token_credential)
    assert (clear.status, clear.category) == ("failed", "permanent")
    assert "https" in (clear.message or "")
    clear_token = local.run(
        step("std.http.request"),
        {"url": url + "/a", "auth": "oauth2_client_credentials"},
        {"auth": {"kind": "oauth_client", "client_id": "i", "client_secret": "FAKE-s", "token_url": plain + "/token"}},
    )
    assert (clear_token.status, clear_token.category) == ("failed", "permanent")
    down = local.run(
        step("std.http.request"), {"url": url + "/redirect?to=" + plain + "/a", "auth": "token"}, token_credential
    )
    assert (down.status, down.category) == ("failed", "permanent")
    assert plain_seen == []
    # Redirects within the origin keep the credential; to another origin, it is left out.
    same = local.run(step("std.http.request"), {"url": url + "/redirect?to=/b", "auth": "token"}, token_credential)
    assert same.status == "succeeded", same.message
    assert (seen[-1]["path"], seen[-1]["headers"]["Authorization"]) == ("/b", "Bearer FAKE-tok")
    other = url.replace("localhost", "127.0.0.1")
    moved = local.run(
        step("std.http.request"),
        {"url": url + "/redirect?to=" + other + "/c", "auth": "token", "insecure_skip_tls_verify": True},
        token_credential,
    )
    assert moved.status == "succeeded", moved.message
    assert seen[-1]["path"] == "/c"
    assert "Authorization" not in seen[-1]["headers"]
    to_file = local.run(step("std.http.request"), {"url": plain + "/redirect?to=file:///etc/hosts"})
    # Not followed: the answer is the redirect itself.
    assert (to_file.status, to_file.outputs["status"]) == ("succeeded", 302)


def test_http_form_multipart_text_and_file_bodies(server: tuple[str, list[dict[str, Any]]], tmp_path: Path) -> None:
    url, seen = server
    work = tmp_path / "work"
    work.mkdir()
    (work / "doc.txt").write_bytes(b"fake file")
    form = local.run(step("std.http.request"), {"method": "POST", "url": url, "form": {"a": "1", "b": "ç"}})
    assert form.status == "succeeded"
    assert seen[-1]["body"] == b"a=1&b=%C3%A7"
    multipart = local.run(
        step("std.http.request"),
        {"method": "POST", "url": url, "multipart": {"field": "v"}, "multipart_files": {"upload": "doc.txt"}},
        work_dir=work,
    )
    assert multipart.status == "succeeded", multipart.message
    assert seen[-1]["headers"]["Content-Type"].startswith("multipart/form-data; boundary=")
    assert b'name="field"\r\n\r\nv\r\n' in seen[-1]["body"]
    assert b'filename="doc.txt"' in seen[-1]["body"]
    assert b"fake file" in seen[-1]["body"]
    text = local.run(step("std.http.request"), {"method": "PUT", "url": url, "text": "olá"})
    assert text.status == "succeeded"
    assert seen[-1]["body"] == "olá".encode()
    file = local.run(step("std.http.request"), {"method": "PUT", "url": url, "file": "doc.txt"}, work_dir=work)
    assert file.status == "succeeded"
    assert seen[-1]["body"] == b"fake file"
    both = local.run(step("std.http.request"), {"method": "POST", "url": url, "text": "a", "json": {}})
    assert (both.status, both.category) == ("failed", "permanent")
    assert "one body" in (both.message or "")


def test_http_answers_as_text_file_and_status_failures(
    server: tuple[str, list[dict[str, Any]]], tmp_path: Path
) -> None:
    url, _ = server
    work = tmp_path / "work"
    latin = local.run(step("std.http.request"), {"url": url + "/latin", "response": "text"})
    assert latin.outputs["text"] == "ação"
    saved = local.run(
        step("std.http.request"),
        {"url": url + "/binary", "response": "file", "response_file": "out/data.bin"},
        work_dir=work,
    )
    assert saved.status == "succeeded", saved.message
    assert (work / "out" / "data.bin").read_bytes() == bytes(range(256))
    assert saved.outputs["file"]["path"] == "out/data.bin"
    missing = local.run(step("std.http.request"), {"url": url + "/missing"})
    assert (missing.status, missing.category) == ("failed", "permanent")
    busy = local.run(step("std.http.request"), {"url": url + "/busy"})
    assert (busy.status, busy.category) == ("failed", "transient")
    kept = local.run(step("std.http.request"), {"url": url + "/missing", "response": "text", "fail_on_status": False})
    assert (kept.status, kept.outputs["status"], kept.outputs["text"]) == ("succeeded", 404, "not here")
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        closed = probe.getsockname()[1]
    down = local.run(step("std.http.request"), {"url": f"http://127.0.0.1:{closed}/", "timeout_ms": 2000})
    assert (down.status, down.category) == ("failed", "transient")
    for inputs, words in (
        ({"url": "ftp://x"}, "http://"),
        ({"url": url, "method": "TRACE"}, "method"),
        ({"url": url, "headers": {"X": "a\r\nB: c"}}, "line break"),
        ({"url": url, "response": "xml"}, "response"),
    ):
        refused = local.run(step("std.http.request"), inputs)
        assert (refused.status, refused.category) == ("failed", "permanent")
        assert words in (refused.message or "")


# -- CA-014.4 and RNF-008: files -----------------------------------------------------------------------------------


ENCODED_TEXT = {
    "utf-8": "ação, 日本, €",
    "utf-8-bom": "ação, 日本, €",
    "iso-8859-1": "ação, ñ, ÿ",
    "windows-1252": "ação, €, “aspas”",
    "ascii": "plain text, 123",
}


def test_rnf_008_text_in_every_encoding_goes_and_comes_back_without_loss(tmp_path: Path) -> None:
    work = tmp_path / "work"
    for encoding, text in ENCODED_TEXT.items():
        name = f"{encoding}.txt"
        written = local.run(
            step("std.files.operation"),
            {"operation": "write_text", "path": name, "text": text + "\r\nline 2\n", "encoding": encoding},
            work_dir=work,
        )
        assert written.status == "succeeded", (encoding, written.message)
        data = (work / name).read_bytes()
        assert data.startswith(b"\xef\xbb\xbf") == (encoding == "utf-8-bom")
        read = local.run(
            step("std.files.operation"), {"operation": "read_text", "path": name, "encoding": encoding}, work_dir=work
        )
        assert read.outputs["text"] == text + "\r\nline 2\n", encoding
        assert read.outputs["size_bytes"] == len(data)
    # A text the encoding cannot hold, or bytes it cannot read, fail as permanent: never a silent replacement.
    lossy = local.run(
        step("std.files.operation"),
        {"operation": "write_text", "path": "x.txt", "text": "ação", "encoding": "ascii"},
        work_dir=work,
    )
    assert (lossy.status, lossy.category) == ("failed", "permanent")
    assert not (work / "x.txt").exists()
    unreadable = local.run(
        step("std.files.operation"),
        {"operation": "read_text", "path": "iso-8859-1.txt", "encoding": "utf-8"},
        work_dir=work,
    )
    assert (unreadable.status, unreadable.category) == ("failed", "permanent")
    unknown = local.run(
        step("std.files.operation"),
        {"operation": "read_text", "path": "ascii.txt", "encoding": "ebcdic"},
        work_dir=work,
    )
    assert "encoding must be one of" in (unknown.message or "")


def test_ca_014_4_a_file_operation_outside_the_allowed_paths_is_refused_as_permanent(tmp_path: Path) -> None:
    work, allowed, outside = tmp_path / "work", tmp_path / "share", tmp_path / "secret"
    for folder in (work, allowed, outside):
        folder.mkdir()
    (outside / "data.txt").write_text("fake secret", encoding="utf-8")
    (allowed / "in.txt").write_text("fake shared", encoding="utf-8")
    link: Path | None = work / "link"
    assert link is not None
    try:
        link.symlink_to(outside, target_is_directory=True)
    except OSError:  # pragma: no cover - Windows without the right to create links
        link = None
    attempts: list[dict[str, Any]] = [
        {"operation": "read_text", "path": str(outside / "data.txt")},
        {"operation": "read_text", "path": "../secret/data.txt"},
        {"operation": "copy", "path": str(allowed / "in.txt"), "target": str(outside / "copy.txt")},
        {"operation": "delete", "path": str(outside / "data.txt")},
        {"operation": "list", "path": str(outside)},
        {"operation": "write_text", "path": str(outside / "new.txt"), "text": "x"},
        {"operation": "delete", "path": "."},
        {"operation": "delete", "path": str(allowed)},
    ]
    if link is not None:
        attempts.append({"operation": "read_text", "path": "link/data.txt"})
    for inputs in attempts:
        refused = local.run(step("std.files.operation"), inputs, work_dir=work, allowed_paths=[allowed])
        assert (refused.status, refused.category) == ("failed", "permanent"), inputs
    assert sorted(p.name for p in outside.iterdir()) == ["data.txt"]
    assert work.is_dir()
    assert allowed.is_dir()
    # Inside the attempt directory and the allowed folder, the same operations work.
    copied = local.run(
        step("std.files.operation"),
        {"operation": "copy", "path": str(allowed / "in.txt"), "target": "in.txt"},
        work_dir=work,
        allowed_paths=[allowed],
    )
    assert copied.status == "succeeded"
    assert (work / "in.txt").read_text(encoding="utf-8") == "fake shared"
    # Without allowed paths, the attempt directory only.
    alone = local.run(
        step("std.files.operation"), {"operation": "read_text", "path": str(allowed / "in.txt")}, work_dir=work
    )
    assert (alone.status, alone.category) == ("failed", "permanent")
    for kind in ("std.table.read", "std.table.write", "std.http.request", "std.mail.send"):
        assert "resolve(ctx.work_dir, ctx.allowed_paths" in (step(kind) / "main.py").read_text(encoding="utf-8"), kind


def test_file_operations_inside_the_attempt_directory(tmp_path: Path) -> None:
    work = tmp_path / "work"
    (work / "in" / "sub").mkdir(parents=True)
    (work / "in" / "a.csv").write_text("a", encoding="utf-8")
    (work / "in" / "b.txt").write_text("b", encoding="utf-8")
    (work / "in" / "sub" / "c.csv").write_text("c", encoding="utf-8")

    def go(**inputs: Any) -> local.LocalResult:
        return local.run(step("std.files.operation"), inputs, work_dir=work)

    listed = go(operation="list", path="in", pattern="*.csv", recursive=True)
    assert [Path(p).name for p in listed.outputs["paths"]] == ["a.csv", "c.csv"]
    assert listed.outputs["count"] == 2
    assert go(operation="list", path="in", pattern="*.csv").outputs["count"] == 1
    assert go(operation="copy", path="in", target="copy").status == "succeeded"
    assert (work / "copy" / "sub" / "c.csv").is_file()
    assert go(operation="copy", path="in/a.csv", target="copy/a.csv").category == "permanent"
    assert go(operation="copy", path="in/a.csv", target="copy/a.csv", overwrite=True).status == "succeeded"
    assert go(operation="move", path="copy/b.txt", target="moved/b.txt").status == "succeeded"
    assert (work / "moved" / "b.txt").is_file()
    assert not (work / "copy" / "b.txt").exists()
    zipped = go(operation="zip", path="in", target="in.zip", recursive=True)
    assert zipped.outputs["count"] == 3
    with zipfile.ZipFile(work / "in.zip") as archive:
        assert sorted(archive.namelist()) == ["a.csv", "b.txt", "sub/c.csv"]
    unzipped = go(operation="unzip", path="in.zip", target="out")
    assert unzipped.outputs["count"] == 3
    assert (work / "out" / "sub" / "c.csv").read_text(encoding="utf-8") == "c"
    assert go(operation="unzip", path="in.zip", target="out").category == "permanent"
    sha = go(operation="hash", path="in/a.csv")
    assert sha.outputs == {"hash": "ca978112ca1bbdcafac231b39a23dc4da786eff8147c4e72b9807785afee48bb", "size_bytes": 1}
    assert len(go(operation="hash", path="in/a.csv", algorithm="sha512").outputs["hash"]) == 128
    assert go(operation="hash", path="in/a.csv", algorithm="md5").outputs["hash"] == "0cc175b9c0f1b6a831c399e269772661"
    assert go(operation="hash", path="in/a.csv", algorithm="crc").category == "permanent"
    assert go(operation="delete", path="moved").status == "succeeded"
    assert not (work / "moved").exists()
    assert go(operation="delete", path="moved").category == "permanent"
    assert go(operation="rename", path="x").category == "permanent"
    assert go(operation="copy", path="in/a.csv").category == "permanent"
    assert go(operation="copy", path="nothing", target="y").category == "permanent"
    assert go(operation="list", path="in/a.csv").category == "permanent"
    assert go(operation="unzip", path="in/a.csv", target="z").category == "permanent"


def test_an_archive_entry_that_leaves_the_target_is_refused(tmp_path: Path) -> None:
    work = tmp_path / "work"
    work.mkdir()
    with zipfile.ZipFile(work / "evil.zip", "w") as archive:
        archive.writestr("../escaped.txt", "fake")
    refused = local.run(
        step("std.files.operation"), {"operation": "unzip", "path": "evil.zip", "target": "out"}, work_dir=work
    )
    assert (refused.status, refused.category) == ("failed", "permanent")
    assert "leaves" in (refused.message or "")
    assert not (tmp_path / "escaped.txt").exists()
    assert not (work / "escaped.txt").exists()


# -- CA-014.5: CSV and XLSX ----------------------------------------------------------------------------------------


ROWS: list[dict[str, str | None]] = [
    {"name": "Ana Souza", "count": "3", "amount": "10.10", "active": "true", "at": "2026-11-28T10:30:00+00:00"},
    {
        "name": 'João, "Jr"\nsecond line',
        "count": "-7",
        "amount": "0.001",
        "active": "false",
        "at": "2026-01-01T00:00:00+00:00",
    },
    {"name": "Zoë €", "count": "0", "amount": "1000000.00", "active": None, "at": None},
]
TYPES = {"count": "int", "amount": "decimal", "active": "bool", "at": "datetime"}
# Read back typed: int and bool as JSON numbers and booleans, decimal and datetime in the contract's text form.
TYPED: list[dict[str, object]] = [
    {
        **row,
        "count": int(row["count"]) if row["count"] else None,
        "active": None if row["active"] is None else row["active"] == "true",
    }
    for row in ROWS
]


def test_ca_014_5_csv_and_xlsx_written_and_read_back_keep_values_types_and_encoding(tmp_path: Path) -> None:
    work = tmp_path / "work"
    columns = ["name", "count", "amount", "active", "at"]
    for kind, encoding in (("csv", "utf-8"), ("csv", "utf-8-bom"), ("csv", "windows-1252"), ("xlsx", None)):
        name = f"t-{encoding or 'x'}.{kind}"
        inputs: dict[str, Any] = {"rows": ROWS, "columns": columns, "types": TYPES, "path": name, "format": kind}
        if kind == "csv":
            inputs.update(encoding=encoding, delimiter=";")
        written = local.run(step("std.table.write"), inputs, work_dir=work)
        assert written.status == "succeeded", (name, written.message)
        assert (written.outputs["row_count"], written.outputs["file"]["path"]) == (3, name)
        read_inputs: dict[str, Any] = {"path": name, "format": kind, "types": TYPES}
        if kind == "csv":
            read_inputs.update(encoding=encoding, delimiter=";")
        read = local.run(step("std.table.read"), read_inputs, work_dir=work)
        assert read.status == "succeeded", (name, read.message)
        assert read.outputs["columns"] == columns
        assert read.outputs["rows"] == TYPED, name
        assert read.outputs["row_count"] == 3
    # XLSX keeps the types without being told: numbers, booleans and dates are cells of their kind.
    untyped = local.run(step("std.table.read"), {"path": "t-x.xlsx", "format": "xlsx"}, work_dir=work)
    assert untyped.outputs["rows"][0] == {
        "name": "Ana Souza",
        "count": 3,
        "amount": "10.10",
        "active": True,
        "at": "2026-11-28T10:30:00+00:00",
    }
    with zipfile.ZipFile(work / "t-x.xlsx") as archive:
        assert "<v>3</v>" in archive.read("xl/worksheets/sheet1.xml").decode()
    # Text in a CSV whose encoding cannot hold it is refused, never replaced.
    lossy = local.run(
        step("std.table.write"), {"rows": ROWS, "path": "a.csv", "encoding": "ascii", "columns": columns}, work_dir=work
    )
    assert (lossy.status, lossy.category) == ("failed", "permanent")


def test_xlsx_sheet_by_name_or_position_and_a_range(tmp_path: Path) -> None:
    work = tmp_path / "work"
    written = local.run(
        step("std.table.write"),
        {
            "rows": [{"a": "1", "b": "x"}, {"a": "2", "b": "y"}, {"a": "3", "b": "z"}],
            "path": "r.xlsx",
            "format": "xlsx",
            "sheet": "Dados",
            "types": {"a": "int"},
        },
        work_dir=work,
    )
    assert written.status == "succeeded", written.message
    by_name = local.run(step("std.table.read"), {"path": "r.xlsx", "format": "xlsx", "sheet": "Dados"}, work_dir=work)
    by_index = local.run(step("std.table.read"), {"path": "r.xlsx", "format": "xlsx", "sheet_index": 1}, work_dir=work)
    assert by_name.outputs == by_index.outputs
    assert by_name.outputs["rows"] == [{"a": 1, "b": "x"}, {"a": 2, "b": "y"}, {"a": 3, "b": "z"}]
    ranged = local.run(
        step("std.table.read"), {"path": "r.xlsx", "format": "xlsx", "range": "A2:B3", "header": False}, work_dir=work
    )
    assert ranged.outputs["rows"] == [{"column_1": 1, "column_2": "x"}, {"column_1": 2, "column_2": "y"}]
    absent = local.run(step("std.table.read"), {"path": "r.xlsx", "format": "xlsx", "sheet": "Nope"}, work_dir=work)
    assert (absent.status, absent.category) == ("failed", "permanent")
    (work / "locked.xlsx").write_bytes(b"\xd0\xcf\x11\xe0 fake encrypted container")
    locked = local.run(step("std.table.read"), {"path": "locked.xlsx", "format": "xlsx"}, work_dir=work)
    assert (locked.status, locked.category) == ("failed", "permanent")
    assert "password" in (locked.message or "")
    again = local.run(
        step("std.table.write"), {"rows": [{"a": "1"}], "path": "r.xlsx", "format": "xlsx"}, work_dir=work
    )
    assert "overwrite" in (again.message or "")
    for inputs in (
        {"rows": [{"a": "1"}], "path": "k.csv", "columns": ["b"]},
        {"rows": [], "path": "k.csv"},
        {"rows": [{"a": "x"}], "path": "k.csv", "types": {"a": "int"}},
        {"rows": [{"a": "1"}], "path": "k.txt", "format": "txt"},
    ):
        refused = local.run(step("std.table.write"), inputs, work_dir=work)
        assert (refused.status, refused.category) == ("failed", "permanent"), inputs


def test_csv_without_a_header_and_with_another_quote(tmp_path: Path) -> None:
    work = tmp_path / "work"
    work.mkdir()
    (work / "in.csv").write_bytes("1|'a|b'\r\n2|'c'\r\n".encode("iso-8859-1"))
    read = local.run(
        step("std.table.read"),
        {"path": "in.csv", "delimiter": "|", "quote": "'", "header": False, "encoding": "iso-8859-1"},
        work_dir=work,
    )
    assert read.status == "succeeded", read.message
    assert read.outputs["rows"] == [{"column_1": "1", "column_2": "a|b"}, {"column_1": "2", "column_2": "c"}]


# -- CA-014.3: SQL ---------------------------------------------------------------------------------------------------


TABLES = {"people": [{"name": "Ana", "age": 30}, {"name": "Bia", "age": 25}], "notes": [{"text": "fake"}]}


def test_ca_014_3_an_input_with_sql_injection_is_data_never_a_command() -> None:
    attacks = ["Ana' OR '1'='1", "x'; DROP TABLE people; --", "') UNION SELECT text, 1 FROM notes --"]
    for attack in attacks:
        result = local.run(
            step("std.sql.local"),
            {
                "tables": TABLES,
                "query": "SELECT name, age FROM people WHERE name = :name",
                "parameters": {"name": attack},
            },
        )
        assert (result.status, result.outputs["rows"]) == ("succeeded", []), attack
    # The value is stored and read back as it is, quotes and all.
    stored = local.run(
        step("std.sql.local"),
        {
            "tables": {"t": [{"v": attacks[1]}]},
            "query": "SELECT v FROM t WHERE v = :v",
            "parameters": {"v": attacks[1]},
        },
    )
    assert stored.outputs["rows"] == [{"v": attacks[1]}]
    # Only one read-only statement: writing, a second statement, attaching or a pragma is refused.
    for query in (
        "SELECT 1; DROP TABLE people",
        "WITH x AS (SELECT 1) DELETE FROM people",
        "DELETE FROM people",
        "SELECT * FROM pragma_table_info('people') JOIN people",
        "SELECT load_extension('fake')",
    ):
        refused = local.run(step("std.sql.local"), {"tables": TABLES, "query": query})
        assert (refused.status, refused.category) == ("failed", "permanent"), query
    # Names of tables and columns are checked, since they cannot be bound.
    for tables in ({"people; DROP": [{"a": 1}]}, {"t": [{'a"b': 1}]}):
        refused = local.run(step("std.sql.local"), {"tables": tables, "query": "SELECT 1"})
        assert (refused.status, refused.category) == ("failed", "permanent"), tables


def test_sql_local_queries_the_rows_of_earlier_steps() -> None:
    result = local.run(
        step("std.sql.local"),
        {
            "tables": TABLES,
            "query": "SELECT name, age * 2 AS twice, age / 7.0 AS ratio FROM people WHERE age > :min ORDER BY name",
            "parameters": {"min": 20},
        },
    )
    assert result.status == "succeeded", result.message
    assert result.outputs["columns"] == ["name", "twice", "ratio"]
    assert result.outputs["rows"][0]["name"] == "Ana"
    assert result.outputs["rows"][0]["twice"] == 60
    assert isinstance(result.outputs["rows"][0]["ratio"], str)
    assert result.outputs["row_count"] == 2
    for inputs in (
        {"tables": {"t": "x"}, "query": "SELECT 1"},
        {"tables": {"t": []}, "query": "SELECT 1"},
        {"tables": {"t": [{"a": [1]}]}, "query": "SELECT 1"},
        {"tables": TABLES, "query": "SELECT nothing FROM people"},
        {"tables": TABLES, "query": "SELECT 1", "parameters": {"a-b": 1}},
        {"tables": TABLES, "query": "SELECT x'00' AS b"},
    ):
        refused = local.run(step("std.sql.local"), inputs)
        assert (refused.status, refused.category) == ("failed", "permanent"), inputs


# -- Mail ------------------------------------------------------------------------------------------------------------


class FakeSmtp(socketserver.StreamRequestHandler):
    """A small SMTP server for the tests: EHLO, STARTTLS, AUTH PLAIN, MAIL, RCPT, DATA and QUIT."""

    context: ssl.SSLContext | None
    messages: list[dict[str, Any]]

    def reply(self, line: str) -> None:
        self.wfile.write((line + "\r\n").encode())
        self.wfile.flush()

    def handle(self) -> None:
        self.reply("220 fake.smtp.invalid ready")
        state: dict[str, Any] = {"to": [], "tls": False, "user": None}
        while True:
            line = self.rfile.readline().decode().rstrip("\r\n")
            verb = line.split(" ", 1)[0].upper()
            if verb == "EHLO":
                extensions = ["250-fake.smtp.invalid", "250-AUTH PLAIN"]
                if self.context is not None and not state["tls"]:
                    extensions.append("250-STARTTLS")
                self.reply("\r\n".join([*extensions, "250 SIZE 100000000"]))
            elif verb == "STARTTLS" and self.context is not None:
                self.reply("220 go ahead")
                self.request = self.context.wrap_socket(self.request, server_side=True)
                self.rfile, self.wfile = self.request.makefile("rb"), self.request.makefile("wb")
                state["tls"] = True
            elif verb == "AUTH":
                user, password = base64.b64decode(line.split(" ")[2]).split(b"\0")[1:]
                if password != b"FAKE-smtp-pass":
                    self.reply("535 refused")
                    continue
                state["user"] = user.decode()
                self.reply("235 ok")
            elif verb == "MAIL":
                self.reply("250 ok")
            elif verb == "RCPT":
                address = line.split(":", 1)[1].strip("<> ")
                if address.endswith("@refused.invalid"):
                    self.reply("550 no such user")
                else:
                    state["to"].append(address)
                    self.reply("250 ok")
            elif verb == "DATA":
                self.reply("354 go")
                data = b""
                while (chunk := self.rfile.readline()) != b".\r\n":
                    data += chunk
                self.messages.append({**state, "data": data.decode()})
                self.reply("250 queued")
            elif verb in ("QUIT", ""):
                self.reply("221 bye")
                return
            else:
                self.reply("502 not implemented")


@pytest.fixture
def certificate(tmp_path: Path) -> tuple[Path, Path]:
    openssl = shutil.which("openssl")
    if openssl is None:  # pragma: no cover - present on the Linux runners and Git for Windows
        pytest.skip("openssl is needed to make a throwaway certificate for the TLS double")
    key, cert = tmp_path / "fake.key", tmp_path / "fake.crt"
    subprocess.run(  # noqa: S603 - an argument list, no shell
        [
            openssl,
            "req",
            "-x509",
            "-newkey",
            "ec",
            "-pkeyopt",
            "ec_paramgen_curve:P-256",
            "-nodes",
            "-days",
            "1",
            "-subj",
            "/CN=localhost",
            "-addext",
            "subjectAltName=DNS:localhost",
            "-keyout",
            str(key),
            "-out",
            str(cert),
        ],
        check=True,
        capture_output=True,
    )
    return cert, key


def smtp_server(context: ssl.SSLContext | None) -> tuple[socketserver.ThreadingTCPServer, list[dict[str, Any]]]:
    messages: list[dict[str, Any]] = []
    handler = type("Handler", (FakeSmtp,), {"context": context, "messages": messages})
    server = socketserver.ThreadingTCPServer(("127.0.0.1", 0), handler)
    server.daemon_threads = True
    server.handle_error = lambda *_: None  # type: ignore[method-assign] # a refused handshake is the expected end
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server, messages


def test_mail_is_sent_over_starttls_with_the_vault_account_and_attachments(
    tmp_path: Path, certificate: tuple[Path, Path], monkeypatch: pytest.MonkeyPatch
) -> None:
    cert, key = certificate
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(cert, key)
    # The step trusts the throwaway certificate as it would a company's own authority.
    monkeypatch.setenv("SSL_CERT_FILE", str(cert))
    server, messages = smtp_server(context)
    work = tmp_path / "work"
    work.mkdir()
    (work / "report.csv").write_text("a,b\n1,2\n", encoding="utf-8")
    port = server.server_address[1]
    base: dict[str, Any] = {
        "host": "localhost",
        "port": port,
        "sender": "robot@fake.invalid",
        "to": ["ana@fake.invalid"],
        "subject": "Relatório",
        "body": "<p>olá</p>",
    }
    account = {"smtp": {"kind": "username_password", "username": "fake-user", "password": "FAKE-smtp-pass"}}
    try:
        sent = local.run(
            step("std.mail.send"),
            {
                **base,
                "cc": ["bia@fake.invalid"],
                "bcc": ["carla@fake.invalid", "x@refused.invalid"],
                "html": True,
                "attachments": ["report.csv"],
            },
            account,
            work_dir=work,
        )
        assert sent.status == "succeeded", (sent.message, sent.logs)
        assert sent.outputs["recipients"] == 3
        assert messages[0]["tls"]
        assert messages[0]["user"] == "fake-user"
        assert messages[0]["to"] == ["ana@fake.invalid", "bia@fake.invalid", "carla@fake.invalid"]
        assert "Bcc" not in messages[0]["data"]
        assert 'filename="report.csv"' in messages[0]["data"]
        assert "text/html" in messages[0]["data"]
        assert all("FAKE-smtp-pass" not in line for line in sent.logs)
        refused = local.run(
            step("std.mail.send"),
            base,
            {"smtp": {"kind": "username_password", "username": "fake-user", "password": "FAKE-wrong"}},
        )
        assert (refused.status, refused.category, refused.message) == (
            "failed",
            "permanent",
            "the server refused the account",
        )
        nobody = local.run(step("std.mail.send"), {**base, "to": ["x@refused.invalid"]}, account)
        assert (nobody.status, nobody.category) == ("failed", "permanent")
        outside = local.run(step("std.mail.send"), {**base, "attachments": [str(cert)]}, account, work_dir=work)
        assert (outside.status, outside.category) == ("failed", "permanent")
    finally:
        server.shutdown()
        server.server_close()
    monkeypatch.delenv("SSL_CERT_FILE")
    untrusted_server, _ = smtp_server(context)
    try:
        untrusted = local.run(step("std.mail.send"), {**base, "port": untrusted_server.server_address[1]}, account)
        assert (untrusted.status, untrusted.category) == ("failed", "permanent")
        assert "not trusted" in (untrusted.message or "")
    finally:
        untrusted_server.shutdown()
        untrusted_server.server_close()


def test_mail_is_never_sent_in_clear_text() -> None:
    server, messages = smtp_server(None)
    base: dict[str, Any] = {
        "host": "127.0.0.1",
        "port": server.server_address[1],
        "sender": "robot@fake.invalid",
        "to": ["ana@fake.invalid"],
        "subject": "s",
        "body": "b",
    }
    try:
        plain = local.run(step("std.mail.send"), base)
        assert (plain.status, plain.category) == ("failed", "permanent")
        assert "STARTTLS" in (plain.message or "")
        assert local.run(step("std.mail.send"), {**base, "tls": "none"}).category == "permanent"
        assert messages == []
    finally:
        server.shutdown()
        server.server_close()
    for inputs in (
        {**base, "sender": "not an address"},
        {**base, "to": ["a@b.invalid, c@d.invalid"]},
        {**base, "to": []},
        {**base, "subject": "a\r\nBcc: x@y.invalid"},
    ):
        refused = local.run(step("std.mail.send"), inputs)
        assert (refused.status, refused.category) == ("failed", "permanent"), inputs
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        closed = probe.getsockname()[1]
    down = local.run(step("std.mail.send"), {**base, "port": closed, "timeout_ms": 2000})
    assert (down.status, down.category) == ("failed", "transient")


# -- SQL on external databases (DEC-40): PostgreSQL for real, SQL Server through a double of its driver -----------

PG_PASSWORD = "senha-falsa-de-teste"


def _postgres_bin() -> Path | None:
    configured = os.environ.get("ARP_POSTGRES_BIN")
    candidates = [Path(configured)] if configured else sorted(Path("/usr/lib/postgresql").glob("*/bin"), reverse=True)
    return next((c for c in candidates if (c / "initdb").exists()), None)


def _needs(what: str) -> None:
    if os.environ.get("ARP_SQL_TESTS") == "required":
        pytest.fail(f"{what} is needed for the SQL tests (ARP_SQL_TESTS=required)")
    pytest.skip(f"{what} is needed for the SQL tests")


@dataclass
class Postgres:
    port: int
    ca_pem: str
    run_sql: Callable[[str], None]


def _free_port() -> int:
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return int(probe.getsockname()[1])


@pytest.fixture
def postgres() -> Iterator[Postgres]:
    """A throwaway PostgreSQL cluster that only accepts TLS with a password, its certificate signed by a CA made
    for the test. Under root (a sandbox), the server runs as nobody, since PostgreSQL refuses root."""
    binaries = _postgres_bin()
    if binaries is None:
        _needs("PostgreSQL (initdb, pg_ctl)")
    assert binaries is not None
    if importlib.util.find_spec("pg8000") is None:
        _needs("pg8000 (requirements-sql.txt)")
    openssl = shutil.which("openssl")
    if openssl is None:  # pragma: no cover - present on the Linux runners
        _needs("openssl")
    assert openssl is not None
    # A folder of its own under the system's temporary folder, which the server's account can reach.
    root = Path(tempfile.mkdtemp(prefix="arp-pg-"))
    as_user: list[str] = []
    if os.geteuid() == 0:  # pragma: no cover - CI runs as an ordinary user
        as_user = ["runuser", "-u", "nobody", "--"]
    tls = root / "tls"
    tls.mkdir()

    def openssl_run(*args: str) -> None:
        subprocess.run([openssl, *args], check=True, capture_output=True)  # noqa: S603 - fixed arguments

    openssl_run(
        "req",
        "-x509",
        "-newkey",
        "rsa:2048",
        "-nodes",
        "-keyout",
        str(tls / "ca.key"),
        "-out",
        str(tls / "ca.pem"),
        "-days",
        "2",
        "-subj",
        "/CN=AutomatRPA fake test CA",
        "-addext",
        "basicConstraints=critical,CA:TRUE",
        "-addext",
        "keyUsage=critical,keyCertSign,cRLSign",
    )
    openssl_run(
        "req",
        "-newkey",
        "rsa:2048",
        "-nodes",
        "-keyout",
        str(tls / "server.key"),
        "-out",
        str(tls / "server.csr"),
        "-subj",
        "/CN=localhost",
    )
    (tls / "ext.cnf").write_text("subjectAltName=DNS:localhost\n", encoding="ascii")
    openssl_run(
        "x509",
        "-req",
        "-in",
        str(tls / "server.csr"),
        "-CA",
        str(tls / "ca.pem"),
        "-CAkey",
        str(tls / "ca.key"),
        "-CAcreateserial",
        "-out",
        str(tls / "server.pem"),
        "-days",
        "2",
        "-extfile",
        str(tls / "ext.cnf"),
    )
    (root / "pw").write_text(PG_PASSWORD + "\n", encoding="ascii")
    data, sockets = root / "data", root / "sock"
    sockets.mkdir()
    if as_user:  # pragma: no cover
        shutil.chown(root, "nobody")
        for path in [*root.rglob("*")]:
            shutil.chown(path, "nobody")
    (tls / "server.key").chmod(0o600)

    def pg(tool: str, *args: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(  # noqa: S603 - the cluster's own tools, fixed arguments
            [*as_user, str(binaries / tool), *args], check=True, capture_output=True, text=True
        )

    pg("initdb", "-D", str(data), "-U", "postgres", "--pwfile", str(root / "pw"), "-E", "UTF8", "--locale=C")
    (data / "pg_hba.conf").write_text(
        "local all all trust\nhostssl all all 127.0.0.1/32 scram-sha-256\nhost all all 0.0.0.0/0 reject\n",
        encoding="ascii",
    )
    port = _free_port()
    with (data / "postgresql.conf").open("a", encoding="ascii") as conf:
        conf.write(
            f"listen_addresses = '127.0.0.1'\nport = {port}\nunix_socket_directories = '{sockets}'\n"
            f"ssl = on\nssl_cert_file = '{tls / 'server.pem'}'\nssl_key_file = '{tls / 'server.key'}'\n"
            "ssl_min_protocol_version = 'TLSv1.2'\n"
        )
    pg("pg_ctl", "-D", str(data), "-l", str(root / "log"), "-w", "start")

    def run_sql(sql: str) -> None:
        pg("psql", "-h", str(sockets), "-p", str(port), "-U", "postgres", "-v", "ON_ERROR_STOP=1", "-c", sql)

    try:
        run_sql(
            "CREATE TABLE people (name text, age int, balance numeric(10,2), born date, seen timestamptz);"
            "INSERT INTO people VALUES ('Ana', 30, 10.50, '1996-01-02', '2026-11-20T12:00:00Z'),"
            "('Bia', 25, 0.10, '2001-05-06', NULL);"
        )
        yield Postgres(port, (tls / "ca.pem").read_text(encoding="ascii"), run_sql)
    finally:
        pg("pg_ctl", "-D", str(data), "-m", "fast", "-w", "stop")
        shutil.rmtree(root, ignore_errors=True)


def _pg_inputs(db: Postgres, statement: str, **more: Any) -> dict[str, Any]:
    return {
        "host": "localhost",
        "port": db.port,
        "database": "postgres",
        "statement": statement,
        "ca_certificate_pem": db.ca_pem,
        "timeout_ms": 10000,
        **more,
    }


PG_ACCOUNT = {"database": {"kind": "username_password", "username": "postgres", "password": PG_PASSWORD}}


def test_ca_014_3_postgresql_parameters_are_data_never_commands(postgres: Postgres) -> None:
    attacks = ["Ana' OR '1'='1", "x'; DROP TABLE people; --", "') UNION SELECT name, 1 FROM people --"]
    for attack in attacks:
        found = local.run(
            step("std.sql.postgresql"),
            _pg_inputs(postgres, "SELECT name, age FROM people WHERE name = :name", parameters={"name": attack}),
            PG_ACCOUNT,
        )
        assert (found.status, found.outputs.get("rows")) == ("succeeded", []), (attack, found.message)
    stored = local.run(
        step("std.sql.postgresql"),
        _pg_inputs(postgres, "INSERT INTO people (name) VALUES (:v)", mode="command", parameters={"v": attacks[1]}),
        PG_ACCOUNT,
    )
    assert (stored.status, stored.outputs["rows_affected"]) == ("succeeded", 1), stored.message
    read = local.run(
        step("std.sql.postgresql"),
        _pg_inputs(postgres, "SELECT name FROM people WHERE name = :v", parameters={"v": attacks[1]}),
        PG_ACCOUNT,
    )
    assert read.outputs["rows"] == [{"name": attacks[1]}]
    # One statement only, and a query never writes: both refused by the server, the table still there.
    for statement, kind in (("SELECT 1; DROP TABLE people", "query"), ("DELETE FROM people", "query")):
        refused = local.run(step("std.sql.postgresql"), _pg_inputs(postgres, statement, mode=kind), PG_ACCOUNT)
        assert (refused.status, refused.category) == ("failed", "permanent"), (statement, refused.message)
    count = local.run(step("std.sql.postgresql"), _pg_inputs(postgres, "SELECT count(*) AS n FROM people"), PG_ACCOUNT)
    assert count.outputs["rows"] == [{"n": 3}]
    missing = local.run(step("std.sql.postgresql"), _pg_inputs(postgres, "SELECT :absent"), PG_ACCOUNT)
    assert (missing.status, missing.category) == ("failed", "permanent")


def test_sql_postgresql_gives_rows_in_the_contract_encoding_and_commits_commands(postgres: Postgres) -> None:
    found = local.run(
        step("std.sql.postgresql"),
        _pg_inputs(
            postgres,
            "SELECT name, age, balance, born, seen FROM people WHERE age >= :min ORDER BY name",
            parameters={"min": 20},
        ),
        PG_ACCOUNT,
    )
    assert found.status == "succeeded", found.message
    assert found.outputs["columns"] == ["name", "age", "balance", "born", "seen"]
    assert found.outputs["rows"][0] == {
        "name": "Ana",
        "age": 30,
        "balance": "10.50",
        "born": "1996-01-02",
        "seen": "2026-11-20T12:00:00+00:00",
    }
    assert found.outputs["rows"][1]["seen"] is None
    changed = local.run(
        step("std.sql.postgresql"),
        _pg_inputs(
            postgres, "UPDATE people SET age = age + 1 WHERE age < :max", mode="command", parameters={"max": 100}
        ),
        PG_ACCOUNT,
    )
    assert (changed.status, changed.outputs["rows_affected"]) == ("succeeded", 2), changed.message
    again = local.run(step("std.sql.postgresql"), _pg_inputs(postgres, "SELECT sum(age) AS s FROM people"), PG_ACCOUNT)
    assert again.outputs["rows"] == [{"s": 57}]
    limited = local.run(
        step("std.sql.postgresql"), _pg_inputs(postgres, "SELECT name FROM people", max_rows=1), PG_ACCOUNT
    )
    assert (limited.status, limited.category) == ("failed", "permanent")


def test_sql_postgresql_needs_a_trusted_certificate_and_the_right_account(postgres: Postgres) -> None:
    # The test CA is not among the machine's: without it the server is not trusted, and nothing is sent.
    untrusted = local.run(
        step("std.sql.postgresql"), {**_pg_inputs(postgres, "SELECT 1"), "ca_certificate_pem": None}, PG_ACCOUNT
    )
    assert (untrusted.status, untrusted.category) == ("failed", "permanent")
    assert "not trusted" in (untrusted.message or "")
    # The certificate names localhost only: the same server reached by its address is not trusted either.
    wrong_name = local.run(
        step("std.sql.postgresql"), {**_pg_inputs(postgres, "SELECT 1"), "host": "127.0.0.1"}, PG_ACCOUNT
    )
    assert (wrong_name.status, wrong_name.category) == ("failed", "permanent")
    assert "not trusted" in (wrong_name.message or "")
    wrong = {"database": {**PG_ACCOUNT["database"], "password": "errada-falsa"}}
    refused = local.run(step("std.sql.postgresql"), _pg_inputs(postgres, "SELECT 1"), wrong)
    assert (refused.status, refused.category) == ("failed", "permanent"), refused.message
    assert "errada" not in (refused.message or "")
    down = local.run(step("std.sql.postgresql"), {**_pg_inputs(postgres, "SELECT 1"), "port": _free_port()}, PG_ACCOUNT)
    assert (down.status, down.category) == ("failed", "transient")
    no_account = local.run(step("std.sql.postgresql"), _pg_inputs(postgres, "SELECT 1"))
    assert no_account.status == "failed"


FAKE_PYTDS = '''
"""A double of python-tds for the tests: it records what the step sends and answers like a server."""
import json, os
from decimal import Decimal
import datetime

class Error(Exception):
    def __init__(self, message="", number=0):
        super().__init__(message)
        self.message, self.number = message, number
class InterfaceError(Error): pass
class DatabaseError(Error): pass
class LoginError(DatabaseError): pass

def _log(entry):
    with open(os.environ["FAKE_PYTDS_LOG"], "a", encoding="utf-8") as f:
        f.write(json.dumps(entry) + "\\n")

class Cursor:
    description = None
    rowcount = -1
    def execute(self, operation, params=None):
        _log({"execute": operation, "params": params})
        if "deadlock" in operation:
            raise DatabaseError("Transaction was deadlocked", 1205)
        if operation.lstrip().upper().startswith("SELECT"):
            self.description = [("name",), ("balance",), ("born",)]
            self._rows = [("Ana", Decimal("10.50"), datetime.date(1996, 1, 2))]
        else:
            self.description, self._rows, self.rowcount = None, [], 3
    def fetchmany(self, n):
        return self._rows[:n]

class Connection:
    def cursor(self):
        return Cursor()
    def commit(self):
        _log({"commit": True})
    def rollback(self):
        _log({"rollback": True})
    def close(self):
        pass

def connect(**kwargs):
    with open(kwargs["cafile"], encoding="ascii") as f:
        kwargs["cafile_text"] = f.read()
    _log({"connect": {k: v for k, v in kwargs.items() if k != "password"}})
    if kwargs["password"] == "errada-falsa":
        raise LoginError("Login failed", 18456)
    return Connection()
'''

FAKE_CA = "-----BEGIN CERTIFICATE-----\nZmFrZQ==\n-----END CERTIFICATE-----\n"
MSSQL_ACCOUNT = {"database": {"kind": "username_password", "username": "robo", "password": "senha-falsa"}}


@pytest.fixture
def fake_pytds(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> Path:
    package = tmp_path / "fake-drivers" / "pytds"
    package.mkdir(parents=True)
    (package / "__init__.py").write_text(FAKE_PYTDS, encoding="utf-8")
    log = tmp_path / "pytds.log"
    monkeypatch.setenv("PYTHONPATH", str(package.parent))
    monkeypatch.setenv("FAKE_PYTDS_LOG", str(log))
    return log


def _calls(log: Path) -> list[dict[str, Any]]:
    return [json.loads(line) for line in log.read_text(encoding="utf-8").splitlines()]


def test_ca_014_3_sqlserver_values_go_as_bound_parameters_of_an_encrypted_connection(fake_pytds: Path) -> None:
    attack = "x'; DROP TABLE people; --"
    inputs = {
        "host": "sql.fake.invalid",
        "database": "finance",
        "statement": (
            "SELECT name, balance, born FROM people WHERE name = :name AND note LIKE '50%' -- :not_a_parameter"
        ),
        "parameters": {"name": attack},
        "ca_certificate_pem": FAKE_CA,
    }
    found = local.run(step("std.sql.sqlserver"), inputs, MSSQL_ACCOUNT)
    assert found.status == "succeeded", found.message
    assert found.outputs["rows"] == [{"name": "Ana", "balance": "10.50", "born": "1996-01-02"}]
    calls = _calls(fake_pytds)
    connect = calls[0]["connect"]
    assert connect["cafile_text"] == FAKE_CA
    assert (connect["validate_host"], connect["enc_login_only"], connect["autocommit"]) == (True, False, False)
    assert connect["port"] == 1433
    sent = calls[1]
    # The value never enters the text: the driver gets %(name)s and the value apart (sp_executesql).
    assert sent["execute"] == (
        "SELECT name, balance, born FROM people WHERE name = %(name)s AND note LIKE '50%%' -- :not_a_parameter"
    )
    assert sent["params"] == {"name": attack}
    assert attack not in sent["execute"]
    assert calls[2] == {"rollback": True}

    command = local.run(
        step("std.sql.sqlserver"),
        {**inputs, "statement": "UPDATE people SET age = age + 1", "parameters": None, "mode": "command"},
        MSSQL_ACCOUNT,
    )
    assert (command.status, command.outputs["rows_affected"]) == ("succeeded", 3)
    assert _calls(fake_pytds)[-2:] == [{"execute": "UPDATE people SET age = age + 1", "params": {}}, {"commit": True}]


def test_sql_sqlserver_classifies_failures_and_never_runs_unencrypted(fake_pytds: Path) -> None:
    base = {"host": "sql.fake.invalid", "database": "finance", "statement": "SELECT 1", "ca_certificate_pem": FAKE_CA}
    deadlock = local.run(step("std.sql.sqlserver"), {**base, "statement": "SELECT deadlock"}, MSSQL_ACCOUNT)
    assert (deadlock.status, deadlock.category) == ("failed", "transient")
    wrong = {"database": {**MSSQL_ACCOUNT["database"], "password": "errada-falsa"}}
    login = local.run(step("std.sql.sqlserver"), base, wrong)
    assert (login.status, login.category) == ("failed", "permanent")
    for refused_inputs in (
        {**base, "ca_certificate_pem": "not a certificate"},
        {**base, "statement": "SELECT :absent"},
        {**base, "statement": "SELECT 'open"},
        {**base, "parameters": {"bad name": 1}},
        {**base, "parameters": {"v": [1, 2]}},
        {**base, "mode": "script"},
    ):
        refused = local.run(step("std.sql.sqlserver"), refused_inputs, MSSQL_ACCOUNT)
        assert (refused.status, refused.category) == ("failed", "permanent"), refused_inputs
    # Only the deadlock and the refused login reached the driver: every refusal above came before connecting.
    assert sum("connect" in call for call in _calls(fake_pytds)) == 2
