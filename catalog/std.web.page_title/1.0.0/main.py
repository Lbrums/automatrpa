"""std.web.page_title: open a page in a headless Chromium and return its title (the web scenario of M3).

Each attempt gets a new browser context, discarded at the end, with its profile and downloads in the attempt
directory (RF-013); on a failure the page's screenshot is kept with the attempt. Needs the playwright package and
its Chromium in the agent's interpreter (DEC-110 until the homologated catalog of M6).
"""

import os
import sys
from pathlib import Path

# The attempt runs under a slot account with its profile in the attempt directory, so the only Chromium it can
# reach is the one installed inside the playwright package of the agent's interpreter
# (PLAYWRIGHT_BROWSERS_PATH=0 at install time; DEC-116, until the homologated catalog of M6).
os.environ.setdefault("PLAYWRIGHT_BROWSERS_PATH", "0")

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.step import PermanentError, StepContext, TransientError, main  # noqa: E402


def handle(ctx: StepContext) -> dict[str, object]:
    try:
        from playwright.sync_api import Error as PlaywrightError
        from playwright.sync_api import sync_playwright
    except ImportError:
        raise PermanentError("the playwright package is not in the agent's interpreter") from None
    url = str(ctx.inputs["url"])
    if not url.startswith(("http://", "https://")):
        raise PermanentError("the url must start with http:// or https://")
    timeout = int(ctx.inputs.get("timeout_ms", 30000))
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(headless=True)
        try:
            context = browser.new_context(accept_downloads=True)
            page = context.new_page()
            try:
                page.goto(url, timeout=timeout, wait_until="load")
                title = page.title()
            except PlaywrightError as error:
                try:
                    page.screenshot(path=str(ctx.path("failure.png")))
                    ctx.keep("failure.png", name="screenshot", media_type="image/png")
                except PlaywrightError:
                    pass
                raise TransientError(f"the page could not be read: {error.message.splitlines()[0]}") from None
            finally:
                context.close()
        finally:
            browser.close()
    ctx.log("page read")
    return {"title": title}


if __name__ == "__main__":
    main(handle)
