import { expect, test, type Page } from '@playwright/test';

// CA-016.3 / RNF-017: no hard-coded visible text. With the pseudo-locale every externalized text is wrapped
// in ⟦ ⟧; any visible text outside user data, formatted dates and numbers that lacks the markers was hard-coded.

async function unmarked(page: Page) {
  return page.evaluate(() => {
    const bad: string[] = [];
    const skip = (el: Element | null) => !!el?.closest('[data-content="user"], .cm-editor, .cm-mergeView, [hidden], [aria-hidden="true"]');
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    const dataLike = /^[\s\d.,:/()+\-–—%]*$/;
    for (let n = walker.nextNode(); n; n = walker.nextNode()) {
      const t = n.textContent ?? '';
      if (!t.trim() || skip(n.parentElement) || dataLike.test(t)) continue;
      if (n.parentElement && getComputedStyle(n.parentElement).display === 'none') continue;
      if (!/[⟦⟧]/.test(t)) bad.push(t.trim());
    }
    for (const el of document.querySelectorAll('[aria-label]')) {
      if (skip(el.parentElement) && !el.matches('.cm-content')) continue;
      const v = el.getAttribute('aria-label') ?? '';
      if (!/[⟦⟧]/.test(v)) bad.push(`aria-label: ${v}`);
    }
    return bad;
  });
}

const screens: [string, (p: Page) => Promise<void>][] = [
  ['runs', async (p) => { await p.goto('/runs?locale=qps-ploc'); await p.waitForSelector('[role=row] >> nth=3'); }],
  ['run-detail', async (p) => { await p.goto('/runs/run-0004?locale=qps-ploc'); await p.waitForSelector('.log-line'); }],
  ['ide', async (p) => { await p.goto('/ide?locale=qps-ploc&sample=invalid/duplicate_id.flow.yaml'); await p.waitForSelector('[data-testid=problems]'); }],
];

for (const [name, open] of screens) {
  test(`CA_016_3_no_hard_coded_text_on_${name}`, async ({ page }) => {
    await open(page);
    expect(await unmarked(page)).toEqual([]);
  });
}
