import { mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { gzipSync } from 'node:zlib';
import { expect, test, type Page } from '@playwright/test';

// ADR-008 validation item 5 (proposed targets): initial bundle without the editor under 300 KB gzip,
// first usable screen within 2 s on the internal network, diagnostics visible within 500 ms after the pause.
// RUNS controls the sample size. THROTTLE=1 adds a slow internal-network profile (Chromium only).
const runs = Number(process.env.RUNS ?? 10);
const throttle = process.env.THROTTLE === '1';
const results: Record<string, unknown> = { throttle };

const stats = (xs: number[]) => {
  const s = [...xs].sort((a, b) => a - b);
  const q = (p: number) => s[Math.min(s.length - 1, Math.ceil(p * s.length) - 1)]!;
  return { n: s.length, min: Math.round(s[0]!), p50: Math.round(q(0.5)), p95: Math.round(q(0.95)), max: Math.round(s.at(-1)!) };
};

declare global {
  interface Window {
    __validated: number[];
  }
}

/**
 * Records, inside the page, when each validation result is shown (data-seq changes). Reading the time in the
 * page avoids the polling interval of Playwright's expect, which added up to ~400 ms to earlier measurements.
 */
async function recordValidations(page: Page) {
  await page.addInitScript(() => {
    window.__validated = [];
    let last: string | undefined;
    new MutationObserver(() => {
      const seq = document.querySelector<HTMLElement>('[data-testid=problems-status]')?.dataset.seq;
      if (seq !== undefined && seq !== last) {
        last = seq;
        window.__validated.push(performance.now());
      }
    }).observe(document, { subtree: true, childList: true, attributes: true, attributeFilter: ['data-seq'] });
  });
}

async function slow(page: Page) {
  if (!throttle) return;
  const cdp = await page.context().newCDPSession(page);
  // 20 Mbit/s, 20 ms RTT: a conservative internal network (branch office over WAN).
  await cdp.send('Network.emulateNetworkConditions', { offline: false, latency: 20, downloadThroughput: 2_500_000, uploadThroughput: 2_500_000 });
}

test('bundle sizes', () => {
  const dist = join(import.meta.dirname, '../../dist');
  const html = readFileSync(join(dist, 'index.html'), 'utf8');
  const initial = [...html.matchAll(/(?:src|href)="\/(assets\/[^"]+)"/g)].map((m) => m[1]!);
  const size = (f: string) => gzipSync(readFileSync(join(dist, f))).length;
  const all = readdirSync(join(dist, 'assets')).map((f) => `assets/${f}`);
  results.bundle = {
    initial_gzip_kb: Math.round(initial.reduce((a, f) => a + size(f), 0) / 1024),
    initial_files: initial,
    ide_chunk_gzip_kb: Math.round(all.filter((f) => f.includes('IdePage')).reduce((a, f) => a + size(f), 0) / 1024),
    total_gzip_kb: Math.round(all.reduce((a, f) => a + size(f), 0) / 1024),
  };
  expect((results.bundle as { initial_gzip_kb: number }).initial_gzip_kb).toBeLessThan(300);
});

test('first usable screen (runs table), cold and warm cache', async ({ browser }) => {
  const cold: number[] = [];
  const warm: number[] = [];
  for (let i = 0; i < runs; i++) {
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    await slow(page);
    // The time comes from performance.now() when the rows are shown. page.goto is not awaited: in Playwright's
    // Firefox a navigation on a fresh context sometimes never reports "commit" although the page loaded.
    void page.goto('/runs').catch(() => undefined);
    await page.waitForSelector('[role=row] >> nth=5');
    cold.push(await page.evaluate(() => performance.now()));
    // Warm cache: a second page in the same context (a reload hangs as often as goto in Playwright's Firefox).
    const again = await ctx.newPage();
    void again.goto('/runs').catch(() => undefined);
    await again.waitForSelector('[role=row] >> nth=5');
    warm.push(await again.evaluate(() => performance.now()));
    await ctx.close();
  }
  results.first_screen_ms = { cold: stats(cold), warm: stats(warm) };
  expect(stats(cold).p95).toBeLessThan(2000);
});

test('IDE ready (editor shown and first validation done) after navigating from runs', async ({ browser }) => {
  const xs: number[] = [];
  for (let i = 0; i < runs; i++) {
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    await slow(page);
    await recordValidations(page);
    void page.goto('/runs').catch(() => undefined);
    await page.waitForSelector('[role=row] >> nth=5');
    const t0 = await page.evaluate(() => performance.now());
    await page.getByRole('link', { name: 'IDE' }).click();
    await expect.poll(() => page.evaluate(() => window.__validated.length), { timeout: 15_000 }).toBeGreaterThan(0);
    xs.push((await page.evaluate(() => window.__validated[0]!)) - t0);
    await ctx.close();
  }
  results.ide_ready_ms = stats(xs);
});

test('diagnostics latency after a pause in typing (300 ms debounce included)', async ({ page }) => {
  await slow(page);
  await recordValidations(page);
  await page.goto('/ide?sample=valid/calendar_and_time.flow.yaml');
  await expect(page.getByTestId('problems-status')).toHaveAttribute('data-state', 'done');
  const editor = page.getByRole('textbox', { name: /Editor do fluxo/ });
  await editor.click();
  await page.keyboard.press('Control+End');
  // Every edit triggers one validation (data-seq increments), whatever its result.
  await page.keyboard.type('\n- id: b');
  await expect.poll(() => page.evaluate(() => window.__validated.length)).toBeGreaterThan(1);
  const total: number[] = [];
  const server: number[] = [];
  for (let i = 0; i < runs * 2; i++) {
    const before = await page.evaluate(() => window.__validated.length);
    // keyboard.type, not insertText: Playwright's insertText fails on a contenteditable in Firefox.
    if (i % 2 === 0) await page.keyboard.type('Z');
    else await page.keyboard.press('Backspace');
    // The keystroke time is taken in the page right after the key event, like the result time.
    const t0 = await page.evaluate(() => performance.now());
    await expect.poll(() => page.evaluate(() => window.__validated.length)).toBe(before + 1);
    total.push((await page.evaluate((n) => window.__validated[n]!, before)) - t0);
    server.push(Number(await page.getByTestId('problems-status').getAttribute('data-elapsed')));
  }
  results.diagnostics_ms = { after_last_keystroke: stats(total), api_round_trip: stats(server), debounce_ms: 300 };
  expect(stats(total).p95).toBeLessThan(500 + 300);
});

// Playwright requires a destructuring pattern for the fixtures argument.
// eslint-disable-next-line no-empty-pattern
test.afterAll(({}, info) => {
  mkdirSync('../results', { recursive: true });
  writeFileSync(`../results/perf-${info.project.name}${throttle ? '-throttled' : ''}.json`, JSON.stringify(results, null, 2));
});
