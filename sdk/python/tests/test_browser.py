"""Tests of the browser helper (RF-013, DEC-131).

The unit tests drive ``automatrpa.browser`` over a double of Playwright's sync API. The test of CA-013.2 runs two
real attempts at the same time through the local runner, with real Playwright and a real headless Chromium given
as the cataloged browser's folder (``ARP_BROWSER_DIR``); without one it is skipped, unless
``ARP_BROWSER_TESTS=required`` (the python-sdk job of CI), where a missing browser fails it."""

from __future__ import annotations

import importlib.util
import io
import json
import os
import sys
import textwrap
import threading
import types
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import parse_qs, urlsplit

import pytest

from automatrpa import browser, local, step
from automatrpa.step import CatalogBrowser, PermanentError, StepContext

MARKER = "fedcba9876543210fedcba9876543210"
NAME = "chromium-headless-shell"
SUFFIX = ".exe" if os.name == "nt" else ""
SESSION = json.dumps({"cookies": [{"name": "sid", "value": "FAKE-SESSION-1", "domain": "x.test", "path": "/"}]})


def browser_folder(root: Path, *names: str) -> Path:
    folder = root / "browser"
    for name in names or ("chrome-headless-shell-win64/chrome-headless-shell" + SUFFIX,):
        target = folder / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text("", encoding="utf-8")
    return folder


def run_step(
    work_dir: Path, handler: step.Handler, *, credentials: dict[str, Any] | None = None
) -> list[dict[str, Any]]:
    """Runs ``handler`` in process as the agent would, and returns its protocol messages."""
    start = {
        "type": "start",
        "protocol_version": 1,
        "marker": MARKER,
        "context": {
            "run_id": "run-1",
            "step_run_id": "step-1",
            "attempt_id": "attempt-1",
            "attempt_number": 1,
            "step_type": "test.browser",
            "step_version": "1.0.0",
            "work_dir": str(work_dir),
            "timeout_ms": 60000,
            "heartbeat_interval_ms": 1000,
            "browsers": [{"name": NAME, "version": "1.0.0", "path": str(browser_folder(work_dir.parent))}],
        },
        "inputs": {},
        "credentials": credentials or {},
    }
    read_fd, write_fd = os.pipe()
    with os.fdopen(read_fd, "r", encoding="utf-8") as stdin, os.fdopen(write_fd, "w", encoding="utf-8") as writer:
        writer.write(json.dumps(start) + "\n")
        writer.flush()
        stdout = io.StringIO()
        step.run(handler, stdin=stdin, stdout=stdout, stderr=io.StringIO(), stop_now=lambda _: None)
    return [json.loads(line[len(MARKER) + 1 :]) for line in stdout.getvalue().splitlines() if line.startswith(MARKER)]


class FakeTracing:
    def __init__(self, calls: list[str]) -> None:
        self.calls = calls

    def start(self, **_: Any) -> None:
        self.calls.append("trace.start")

    def stop(self, *, path: str) -> None:
        self.calls.append("trace.stop")
        Path(path).write_bytes(b"PK\x05\x06" + bytes(18))


class FakePage:
    def __init__(self, calls: list[str], *, broken: bool = False) -> None:
        self.calls = calls
        self.broken = broken

    def fill(self, selector: str, value: str) -> None:
        self.calls.append(f"fill {selector}")

    def screenshot(self, *, path: str, full_page: bool) -> None:
        if self.broken:
            raise RuntimeError("the page crashed")
        self.calls.append("screenshot")
        Path(path).write_bytes(b"\x89PNG\r\n\x1a\n")


class FakeContext:
    def __init__(self, calls: list[str], options: dict[str, Any], broken: bool) -> None:
        self.calls = calls
        self.options = options
        self.tracing = FakeTracing(calls)
        self.broken = broken

    def new_page(self) -> FakePage:
        return FakePage(self.calls, broken=self.broken)

    def close(self) -> None:
        self.calls.append("context.close")


class FakePlaywright:
    """The part of ``playwright.sync_api`` the helper uses, recording what it was asked."""

    def __init__(self, *, broken: bool = False) -> None:
        self.calls: list[str] = []
        self.launches: list[dict[str, Any]] = []
        self.contexts: list[FakeContext] = []
        self.broken = broken
        self.chromium = self

    def launch(self, **options: Any) -> FakePlaywright:
        self.launches.append(options)
        return self

    def new_context(self, **options: Any) -> FakeContext:
        context = FakeContext(self.calls, options, self.broken)
        self.contexts.append(context)
        return context

    def close(self) -> None:
        self.calls.append("browser.close")

    def __enter__(self) -> FakePlaywright:
        return self

    def __exit__(self, *_: object) -> None:
        self.calls.append("playwright.stop")


@pytest.fixture
def fake(monkeypatch: pytest.MonkeyPatch) -> FakePlaywright:
    double = FakePlaywright()
    module = types.ModuleType("playwright.sync_api")
    module.sync_playwright = lambda: double  # type: ignore[attr-defined]
    monkeypatch.setitem(sys.modules, "playwright", types.ModuleType("playwright"))
    monkeypatch.setitem(sys.modules, "playwright.sync_api", module)
    return double


@pytest.fixture
def work_dir(tmp_path: Path) -> Path:
    folder = tmp_path / "work"
    folder.mkdir()
    return folder


def error_of(messages: list[dict[str, Any]]) -> dict[str, Any]:
    return next(m for m in messages if m["type"] == "error")


def test_rf_013_the_browser_runs_headless_from_its_catalog_folder_with_a_context_of_its_own(
    fake: FakePlaywright, work_dir: Path
) -> None:
    def handler(ctx: StepContext) -> dict[str, object]:
        with browser.open_browser(ctx, NAME, locale="pt-BR", timezone_id="America/Sao_Paulo") as session:
            assert session.page is not None
        return {}

    messages = run_step(work_dir, handler)

    assert messages[-1]["type"] == "result"
    (launch,) = fake.launches
    assert launch["headless"] is True
    assert launch["executable_path"].endswith("chrome-headless-shell" + SUFFIX)
    assert launch["downloads_path"] == str(work_dir / "downloads")
    (context,) = fake.contexts
    assert context.options == {"accept_downloads": True, "locale": "pt-BR", "timezone_id": "America/Sao_Paulo"}
    assert fake.calls == ["context.close", "browser.close", "playwright.stop"]


def test_ca_013_4_a_browser_that_is_not_a_catalog_dependency_cannot_be_used(
    fake: FakePlaywright, work_dir: Path
) -> None:
    def handler(ctx: StepContext) -> dict[str, object]:
        with browser.open_browser(ctx, "msedge"):
            pass
        return {}

    error = error_of(run_step(work_dir, handler))

    assert error["category"] == "permanent"
    assert "the browser msedge is not a catalog dependency of this step type" in error["message"]
    assert fake.launches == []


def test_ca_013_4_a_catalog_folder_without_an_executable_is_refused(tmp_path: Path) -> None:
    folder = browser_folder(tmp_path, "readme.txt", "a/b/c/d/chrome")
    with pytest.raises(PermanentError, match="has no executable"):
        browser.executable(CatalogBrowser(NAME, "1.0.0", folder))


def test_the_headless_shell_is_preferred_and_the_search_stays_near_the_root(tmp_path: Path) -> None:
    suffix = ".exe" if os.name == "nt" else ""
    folder = browser_folder(tmp_path, "chrome-linux/chrome" + suffix, "shell/chrome-headless-shell" + suffix)
    found = browser.executable(CatalogBrowser(NAME, "1.0.0", folder))
    assert found == folder / "shell" / ("chrome-headless-shell" + suffix)


def test_ca_013_3_a_failed_block_keeps_the_screenshot_and_the_trace_with_the_error(
    fake: FakePlaywright, work_dir: Path
) -> None:
    def handler(ctx: StepContext) -> dict[str, object]:
        with browser.open_browser(ctx, NAME, trace=True):
            raise ValueError("the invoice table did not load")

    error = error_of(run_step(work_dir, handler))

    assert error["category"] == "permanent"
    assert error["artifacts"] == [
        {"path": "failure.png", "name": "failure.png", "media_type": "image/png"},
        {"path": "trace.zip", "name": "trace.zip", "media_type": "application/zip"},
    ]
    assert (work_dir / "failure.png").read_bytes().startswith(b"\x89PNG")
    assert fake.calls[:3] == ["trace.start", "screenshot", "trace.stop"]
    assert fake.calls[-2:] == ["browser.close", "playwright.stop"]


def test_ca_013_3_a_page_that_cannot_be_captured_still_fails_with_the_step_s_error(
    work_dir: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    double = FakePlaywright(broken=True)
    module = types.ModuleType("playwright.sync_api")
    module.sync_playwright = lambda: double  # type: ignore[attr-defined]
    monkeypatch.setitem(sys.modules, "playwright.sync_api", module)

    def handler(ctx: StepContext) -> dict[str, object]:
        with browser.open_browser(ctx, NAME):
            raise step.TransientError("the portal is down")

    messages = run_step(work_dir, handler)

    error = error_of(messages)
    assert (error["category"], error["message"]) == ("transient", "the portal is down")
    assert "artifacts" not in error
    logs = [m for m in messages if m["type"] == "log"]
    assert any("no screenshot of the failed page: RuntimeError" in m["message"] for m in logs)


def test_a_secret_is_typed_only_after_the_trace_is_stopped_and_kept(fake: FakePlaywright, work_dir: Path) -> None:
    def handler(ctx: StepContext) -> dict[str, object]:
        with browser.open_browser(ctx, NAME, trace=True) as session:
            session.fill_secret("#password", ctx.credentials["auth"]["password"])
        return {}

    messages = run_step(
        work_dir, handler, credentials={"auth": {"kind": "username_password", "username": "u", "password": "FAKE-PW"}}
    )

    assert fake.calls[:3] == ["trace.start", "trace.stop", "fill #password"]
    assert fake.calls.count("trace.stop") == 1
    assert messages[-1]["type"] == "result"
    assert messages[-1]["artifacts"] == [{"path": "trace.zip", "name": "trace.zip", "media_type": "application/zip"}]
    assert any(m["type"] == "log" and m["level"] == "warning" for m in messages)


def test_a_block_that_succeeds_keeps_its_trace(fake: FakePlaywright, work_dir: Path) -> None:
    def handler(ctx: StepContext) -> dict[str, object]:
        with browser.open_browser(ctx, NAME, trace=True) as session:
            session.fill_secret("#otp", "123456")
            session.fill_secret("#otp2", "654321")
        return {}

    messages = run_step(work_dir, handler)

    assert fake.calls.count("trace.stop") == 1
    assert len(messages[-1]["artifacts"]) == 1


def test_ca_013_5_a_saved_session_comes_only_from_a_credential_the_vault_delivered(
    fake: FakePlaywright, work_dir: Path
) -> None:
    def handler(ctx: StepContext) -> dict[str, object]:
        with browser.open_browser(ctx, NAME, session="portal"):
            pass
        return {}

    delivered = run_step(work_dir, handler, credentials={"portal": {"kind": "generic", "value": SESSION}})
    # A flow the vault does not authorize gets no credential (CA-011.3): the helper starts nothing.
    refused = error_of(run_step(work_dir, handler))

    assert delivered[-1]["type"] == "result"
    assert fake.contexts[0].options["storage_state"] == json.loads(SESSION)
    assert len(fake.contexts) == 1
    assert refused["category"] == "permanent"
    assert "the session credential portal was not delivered to this attempt" in refused["message"]


@pytest.mark.parametrize(
    ("credential", "reason"),
    [
        ({"kind": "token", "token": "FAKE"}, "is a generic secret"),
        ({"kind": "generic", "value": "not json"}, "does not hold a saved browser state"),
        ({"kind": "generic", "value": "[1, 2]"}, "does not hold a saved browser state"),
    ],
)
def test_a_session_credential_must_hold_a_saved_state(
    fake: FakePlaywright, work_dir: Path, credential: dict[str, str], reason: str
) -> None:
    def handler(ctx: StepContext) -> dict[str, object]:
        with browser.open_browser(ctx, NAME, session="portal"):
            pass
        return {}

    error = error_of(run_step(work_dir, handler, credentials={"portal": credential}))

    assert error["category"] == "permanent"
    assert reason in error["message"]
    assert FAKE_VALUE_NOT_IN(error["message"])


def FAKE_VALUE_NOT_IN(text: str) -> bool:  # noqa: N802 - reads as a sentence in the assertion
    return "FAKE" not in text and "not json" not in text


def test_without_playwright_in_the_catalog_libraries_the_step_fails_as_permanent(
    work_dir: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setitem(sys.modules, "playwright.sync_api", None)

    def handler(ctx: StepContext) -> dict[str, object]:
        with browser.open_browser(ctx, NAME):
            pass
        return {}

    error = error_of(run_step(work_dir, handler))

    assert "Playwright is not among the catalog libraries of this step type" in error["message"]


# -- CA-013.2 with a real browser -------------------------------------------------------------------------------

COOKIE_STEP = textwrap.dedent(
    """
    from automatrpa.browser import open_browser
    from automatrpa.step import main


    def handle(ctx):
        base = ctx.inputs["base"]
        with open_browser(ctx, "chromium-headless-shell") as session:
            page = session.page
            page.goto(base + "/read")
            before = page.inner_text("body")
            page.goto(base + "/set?v=" + ctx.inputs["value"])
            page.goto(base + "/read")
            after = page.inner_text("body")
        return {"before": before, "after": after}


    main(handle)
    """
)


class CookieSite(BaseHTTPRequestHandler):
    """``/set?v=`` sets the cookie once both attempts are there (so they are at the same time); ``/read`` shows the
    cookies the browser sent."""

    barrier = threading.Barrier(2, timeout=60)

    def do_GET(self) -> None:
        url = urlsplit(self.path)
        headers = {"Content-Type": "text/plain; charset=utf-8"}
        if url.path == "/set":
            self.barrier.wait()
            value = parse_qs(url.query)["v"][0]
            headers["Set-Cookie"] = f"sid={value}; Path=/; HttpOnly"
            body = "set"
        else:
            body = self.headers.get("Cookie") or "none"
        data = body.encode("utf-8")
        self.send_response(200)
        for name, value in headers.items():
            self.send_header(name, value)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *_: Any) -> None:
        pass


def real_browser() -> Path | None:
    folder = os.environ.get("ARP_BROWSER_DIR")
    if folder and Path(folder).is_dir():
        return Path(folder)
    if os.environ.get("ARP_BROWSER_TESTS") == "required":
        pytest.fail("ARP_BROWSER_TESTS=required but ARP_BROWSER_DIR names no browser folder")
    return None


def test_ca_013_2_two_simultaneous_attempts_of_the_same_step_share_no_cookie_or_session(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    folder = real_browser()
    if folder is None:
        pytest.skip("no browser folder in ARP_BROWSER_DIR")
    # Looked up, not imported: the type check runs where Playwright is not installed.
    if importlib.util.find_spec("playwright") is None:
        if os.environ.get("ARP_BROWSER_TESTS") == "required":
            pytest.fail("Playwright is needed for the browser tests (ARP_BROWSER_TESTS=required)")
        pytest.skip("Playwright is not installed")
    for name in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy", "ALL_PROXY", "all_proxy"):
        monkeypatch.delenv(name, raising=False)
    step_folder = tmp_path / "cookie-step"
    step_folder.mkdir()
    (step_folder / "main.py").write_text(COOKIE_STEP, encoding="utf-8")
    manifest = {
        "manifest_version": 1,
        "name": "test.web.cookies",
        "version": "1.0.0",
        "contract_version": 1,
        "runtime": {"language": "python", "version": "3.12"},
        "entry_point": {"path": "main.py"},
        "inputs": {"base": {"type": "string", "required": True}, "value": {"type": "string", "required": True}},
        "outputs": {"before": {"type": "string"}, "after": {"type": "string"}},
    }
    (step_folder / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
    server = ThreadingHTTPServer(("127.0.0.1", 0), CookieSite)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    base = f"http://127.0.0.1:{server.server_address[1]}"
    results: dict[str, local.LocalResult] = {}

    def attempt(value: str) -> None:
        results[value] = local.run(
            step_folder,
            {"base": base, "value": value},
            timeout_s=120,
            browsers=[(NAME, "test", folder)],
        )

    try:
        threads = [threading.Thread(target=attempt, args=(v,)) for v in ("FAKE-A", "FAKE-B")]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join(timeout=180)
    finally:
        server.shutdown()
        server.server_close()

    for value in ("FAKE-A", "FAKE-B"):
        result = results[value]
        assert result.status == "succeeded", (result.message, result.logs)
        # Each attempt starts without a cookie and sees only its own, though both ran at once.
        assert result.outputs == {"before": "none", "after": f"sid={value}"}
