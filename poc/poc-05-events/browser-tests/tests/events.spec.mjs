// ADR-009 PoC-05: the event layer in real browsers (items 2, 3, 4, 5 and 6 of the ADR validation).
import { test, expect } from '@playwright/test';
import { control, login, poc, percentile, save, watchConsole } from './helpers.mjs';

const REFERENCE_CSP = /^default-src 'self'; script-src 'self'; style-src 'self' 'nonce-[A-Za-z0-9+/=]+'; img-src 'self' blob:; font-src 'self'; connect-src 'self'; worker-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'$/;
const SECONDS = Number(process.env.LATENCY_SECONDS ?? 60);

test('CA_015_1 events reach the page under the reference CSP, p95 under 1 s', async ({ page }, testInfo) => {
  const errors = watchConsole(page);
  await login(page, 'u40');
  const resp = await page.goto('/');
  expect(resp.headers()['content-security-policy']).toMatch(REFERENCE_CSP);
  await page.waitForTimeout(SECONDS * 1000);
  const lat = await page.evaluate(() => window.__poc.latencies);
  const p = await poc(page);
  const result = {
    seconds: SECONDS, received: p.received, byType: p.byType, p50: percentile(lat, 0.5), p95: percentile(lat, 0.95),
    p99: percentile(lat, 0.99), max: Math.round(Math.max(...lat)), over5s: lat.filter((x) => x > 5000).length,
    violations: p.violations, consoleErrors: errors, mode: p.mode, resets: p.resets, userAgent: await page.evaluate(() => navigator.userAgent),
  };
  save(testInfo, 'latency', result);
  expect(p.violations).toEqual([]);
  expect(errors).toEqual([]);
  expect(p.mode).toBe('live');
  expect(p.received).toBeGreaterThan(100);
  expect(result.p95).toBeLessThan(1000);
});

test('reset after a core restart (new epoch) refetches and continues', async ({ page }, testInfo) => {
  await login(page, 'u40');
  await page.goto('/');
  await expect.poll(() => page.evaluate(() => window.__poc.received), { timeout: 15000 }).toBeGreaterThan(20);
  const before = await poc(page);
  const ctl = await control();
  await ctl.post('/poc/epoch');
  await expect.poll(() => page.evaluate(() => window.__poc.resets), { timeout: 20000 }).toBeGreaterThan(0);
  const atReset = await poc(page);
  await page.waitForTimeout(3000);
  const after = await poc(page);
  save(testInfo, 'reset', { before, atReset, after });
  expect(after.refetches).toBeGreaterThan(before.refetches);
  expect(after.received).toBeGreaterThan(atReset.received);
  expect(after.mode).toBe('live');
});

test('Q_09_7 degraded mode polls every 3 s when the stream fails, and returns to live', async ({ page }, testInfo) => {
  test.setTimeout(150_000);
  await login(page, 'u40');
  await page.goto('/');
  await expect.poll(() => page.evaluate(() => window.__poc.mode), { timeout: 15000 }).toBe('live');
  const ctl = await control();
  const t0 = Date.now();
  await ctl.post('/poc/fail-events', { data: { on: true } });
  await expect.poll(() => page.evaluate(() => window.__poc.mode), { timeout: 30000 }).toBe('degraded');
  const degradedAfterMs = Date.now() - t0;
  await expect(page.locator('#banner')).toBeVisible();
  const p1 = await poc(page);
  await page.waitForTimeout(9500);
  const p2 = await poc(page);
  await ctl.post('/poc/fail-events', { data: { on: false } });
  const t1 = Date.now();
  await expect.poll(() => page.evaluate(() => window.__poc.mode), { timeout: 45000, intervals: [500] }).toBe('live');
  const liveAgainAfterMs = Date.now() - t1;
  save(testInfo, 'degraded', { degradedAfterMs, pollsIn9500ms: p2.polls - p1.polls, liveAgainAfterMs });
  expect(p2.polls - p1.polls).toBeGreaterThanOrEqual(3);
  await expect(page.locator('#banner')).toBeHidden();
});

test('Q_09_5 an idle page loses its session: the stream does not renew it', async ({ page }, testInfo) => {
  const ctl = await control();
  await ctl.post('/poc/session-idle', { data: { seconds: 8 } });
  try {
    await login(page, 'u40');
    const t0 = Date.now();
    await page.goto('/');
    await expect.poll(() => page.evaluate(() => window.__poc.sessionExpiredAt), { timeout: 20000 }).not.toBeNull();
    const p = await poc(page);
    save(testInfo, 'session', { expiredAfterMs: p.sessionExpiredAt - t0, received: p.received });
    await expect(page.locator('#login')).toBeVisible();
    expect(p.received).toBeGreaterThan(0);
  } finally {
    await ctl.post('/poc/session-idle', { data: { seconds: 900 } });
  }
});

test('T_09 hostile log lines are shown as text and forge no event', async ({ page }, testInfo) => {
  const ctl = await control();
  const inj = await (await ctl.post('/poc/inject-log', { data: { flow: 'f02' } })).json();
  await login(page, 'u40');
  await page.goto(`/?attempt=${inj.attempt}`);
  await expect.poll(() => page.evaluate(() => window.__poc.logEvents['log-end'] ?? 0), { timeout: 15000 }).toBe(1);
  const lines = await page.evaluate(() => window.__poc.logLines);
  const p = await poc(page);
  const injected = await page.evaluate(() => document.querySelectorAll('#logs *:not(div)').length);
  const title = await page.title();
  save(testInfo, 'injection', { logEvents: p.logEvents, identical: JSON.stringify(lines) === JSON.stringify(inj.lines), injectedElements: injected, title, resets: p.resets, sessionExpiredAt: p.sessionExpiredAt });
  expect(lines).toEqual(inj.lines);
  expect(injected).toBe(0);
  expect(title).toBe('PoC-05');
  expect(p.logEvents.unnamed).toBeUndefined();
  expect(p.sessionExpiredAt).toBeNull();
  expect(p.violations).toEqual([]);
});
