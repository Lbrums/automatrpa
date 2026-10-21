"""W1 browser workload (PoC-01 Track C, disposable, DEC-50).

Opens a headless Chromium with Playwright, walks the 10 pages of the test web
application, fills and submits its form, and saves a screenshot in the
attempt directory. Resource use is measured before the browser closes, so
the browser processes are included.
"""

import os
import sys

from step_contract import run


def body(step) -> dict:
    base = step.inputs["base_url"].rstrip("/")
    pages = int(step.inputs.get("pages", 10))
    from playwright.sync_api import sync_playwright  # pinned in steps/requirements.txt

    with sync_playwright() as pw:
        browser = pw.chromium.launch(headless=True)
        page = browser.new_page()
        titles = []
        for i in range(1, pages + 1):
            page.goto(f"{base}/page/{i}", wait_until="load")
            titles.append(page.title())
        page.goto(f"{base}/form", wait_until="load")
        page.fill("#name", f"run {step.context['run_id']}")
        page.fill("#email", "test@example.invalid")
        page.select_option("#plan", "base")
        page.fill("#notes", "PoC-01 Track C W1")
        page.click("#submit")
        page.wait_for_selector("#confirmation")
        confirmation = page.inner_text("#confirmation")
        shot = os.path.join(step.work_dir, "screenshot.png")
        page.screenshot(path=shot, full_page=True)
        resources = step.resources()
        browser.close()

    return {
        "workload": "w1",
        "pages": len(titles),
        "confirmed": confirmation.startswith("Received"),
        "screenshot_bytes": os.path.getsize(shot),
        **resources,
    }


if __name__ == "__main__":
    sys.exit(run(body))
