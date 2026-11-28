"""Web automation over a browser of the homologated catalog (RF-013, DEC-131).

``open_browser`` launches the cataloged browser the step type depends on, headless, with a new browser context of
its own for the attempt: two attempts, even of the same flow at the same time, share no cookie, storage or cache
(CA-013.2). Downloads go to the attempt directory. When the block fails, a screenshot of the page is kept with the
attempt as its evidence (CA-013.3), and so is the trace when one was asked for. A browser that is not a catalog
dependency of the step type is refused (CA-013.4), and a saved session comes only from a credential the vault
delivered to the attempt, so only an authorized flow reuses it (CA-013.5).

Playwright is imported only here and only when a step opens a browser: on an agent it is a catalog library of the
step type (RF-024), never part of the SDK, which uses only the standard library."""

from __future__ import annotations

import contextlib
import importlib
import json
import os
from collections.abc import Iterator
from pathlib import Path
from typing import Any

from .step import CatalogBrowser, PermanentError, StepContext

__all__ = ["BrowserSession", "executable", "open_browser"]

# The executables of the Chromium builds Playwright drives, in the order they are looked for.
EXECUTABLES = ("chrome-headless-shell", "headless_shell", "chrome", "chromium")
MAX_DEPTH = 3
SCREENSHOT = "failure.png"
TRACE = "trace.zip"


def executable(browser: CatalogBrowser) -> Path:
    """The browser's executable inside its catalog folder, found by name a few levels down (an archive keeps the
    build's own folder, such as ``chrome-headless-shell-win64``)."""
    suffix = ".exe" if os.name == "nt" else ""
    wanted = {name + suffix: rank for rank, name in enumerate(EXECUTABLES)}
    found: list[tuple[int, int, str, Path]] = []
    root = browser.path
    for current, folders, files in os.walk(root):
        depth = len(Path(current).relative_to(root).parts)
        if depth >= MAX_DEPTH:
            folders.clear()
        for name in files:
            if name in wanted:
                found.append((wanted[name], depth, current, Path(current) / name))
    if not found:
        raise PermanentError(
            f"the cataloged browser {browser.name} {browser.version} has no executable Playwright can run"
        )
    return min(found)[3]


def _session_state(ctx: StepContext, session: str) -> dict[str, Any]:
    credential = ctx.credentials.get(session)
    if credential is None:
        # The vault releases a credential only to the attempts of the flows it authorizes (CA-013.5, CA-011.3).
        raise PermanentError(f"the session credential {session} was not delivered to this attempt")
    if credential.kind != "generic":
        raise PermanentError(f"the session credential {session} is a generic secret holding the browser's saved state")
    try:
        state = json.loads(credential["value"])
    except ValueError:
        raise PermanentError(f"the session credential {session} does not hold a saved browser state") from None
    if not isinstance(state, dict):
        raise PermanentError(f"the session credential {session} does not hold a saved browser state")
    return state


def _sync_api() -> Any:
    try:
        return importlib.import_module("playwright.sync_api")
    except ImportError:
        raise PermanentError("Playwright is not among the catalog libraries of this step type") from None


class BrowserSession:
    """The page of an attempt's browser context, and the ways to use it without leaking a secret."""

    def __init__(self, ctx: StepContext, context: Any, page: Any, *, tracing: bool) -> None:
        self._ctx = ctx
        self.context = context
        self.page = page
        self._tracing = tracing

    def fill_secret(self, selector: str, value: str) -> None:
        """Types a credential's value into a field. A trace records what the page shows, so it ends here and is
        kept as it was before the secret was typed (RNF-003): nothing after this point is traced."""
        if self._tracing:
            self._stop_trace()
            self._ctx.log("the trace stops before a secret is typed", level="warning")
        self.page.fill(selector, value)

    def _stop_trace(self) -> None:
        self._tracing = False
        self.context.tracing.stop(path=str(self._ctx.path(TRACE)))
        self._ctx.keep(TRACE, name=TRACE, media_type="application/zip")

    def _evidence(self) -> None:
        """The page as it was when the step failed (CA-013.3); a page that cannot be captured leaves a log line."""
        try:
            self.page.screenshot(path=str(self._ctx.path(SCREENSHOT)), full_page=True)
            self._ctx.keep(SCREENSHOT, name=SCREENSHOT, media_type="image/png")
        except Exception as error:  # noqa: BLE001 - the failure of the step is what is reported
            self._ctx.log(f"no screenshot of the failed page: {type(error).__name__}", level="warning")
        if self._tracing:
            try:
                self._stop_trace()
            except Exception as error:  # noqa: BLE001
                self._ctx.log(f"no trace of the failed page: {type(error).__name__}", level="warning")

    def _finish(self) -> None:
        if self._tracing:
            self._stop_trace()


@contextlib.contextmanager
def open_browser(
    ctx: StepContext,
    name: str,
    *,
    session: str | None = None,
    trace: bool = False,
    locale: str | None = None,
    timezone_id: str | None = None,
) -> Iterator[BrowserSession]:
    """Opens the cataloged browser ``name`` headless, with a context of its own for this attempt, and yields its
    page. ``session`` names a generic credential holding a saved browser state to start from; ``trace`` keeps a
    Playwright trace with the attempt. On an error the page's screenshot is kept and the error goes on."""
    browser = ctx.browsers.get(name)
    if browser is None:
        raise PermanentError(f"the browser {name} is not a catalog dependency of this step type")
    path = executable(browser)
    state = _session_state(ctx, session) if session is not None else None
    sync_api = _sync_api()
    downloads = ctx.path("downloads")
    downloads.mkdir(parents=True, exist_ok=True)
    options: dict[str, Any] = {"accept_downloads": True}
    if state is not None:
        options["storage_state"] = state
    if locale is not None:
        options["locale"] = locale
    if timezone_id is not None:
        options["timezone_id"] = timezone_id
    with sync_api.sync_playwright() as playwright:
        # Headless only in v1 (DEC-06); a fresh profile per launch, never a user's own browser.
        launched = playwright.chromium.launch(executable_path=str(path), headless=True, downloads_path=str(downloads))
        try:
            context = launched.new_context(**options)
            if trace:
                context.tracing.start(screenshots=True, snapshots=True)
            opened = BrowserSession(ctx, context, context.new_page(), tracing=trace)
            try:
                yield opened
            except Exception:
                opened._evidence()
                raise
            opened._finish()
            context.close()
        finally:
            launched.close()
