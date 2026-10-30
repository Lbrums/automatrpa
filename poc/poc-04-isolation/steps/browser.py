"""Browser step: Playwright Chromium headless start, one local page, close (PoC-04 cost)."""

import time
import traceback

t0 = time.perf_counter()
from common import attempt, result, start  # noqa: E402

msg = start()
inputs = msg["inputs"]

# AppContainer processes may create named pipes only under \\.\pipe\LOCAL\; asyncio (used by the
# Playwright driver connection) creates them in the global namespace. PoC-only workaround, applied in
# every mode so the timings stay comparable.
import asyncio.windows_utils as _wu  # noqa: E402
import tempfile as _tempfile  # noqa: E402
import types as _types  # noqa: E402

_wu.tempfile = _types.SimpleNamespace(
    mktemp=lambda prefix="", **k: _tempfile.mktemp(prefix=prefix.replace("\\\\.\\pipe\\", "\\\\.\\pipe\\LOCAL\\", 1), **k))
out = {}
try:
    from playwright.sync_api import sync_playwright

    t_import = time.perf_counter()
    with sync_playwright() as p:
        t_driver = time.perf_counter()
        browser = p.chromium.launch(headless=True, chromium_sandbox=bool(inputs.get("chromium_sandbox")))
        t_launch = time.perf_counter()
        page = browser.new_page()
        page.goto("file:///" + msg["work_dir"].replace("\\", "/") + "/page.html")
        text = page.inner_text("#ok")
        t_page = time.perf_counter()
        if inputs.get("network_url"):
            out["network"] = attempt(lambda: page.goto(inputs["network_url"], timeout=8000).status)
        browser.close()
    out.update(ok=text == "ok", import_ms=round((t_import - t0) * 1000), driver_ms=round((t_driver - t_import) * 1000),
               launch_ms=round((t_launch - t_driver) * 1000), page_ms=round((t_page - t_launch) * 1000),
               total_ms=round((t_page - t0) * 1000))
except BaseException as e:  # noqa: BLE001
    out.update(ok=False, error=f"{type(e).__name__}: {e}"[:1500], traceback=traceback.format_exc()[-2500:])
result(out)
