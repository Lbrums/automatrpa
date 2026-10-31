import { request } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';

export const control = () => request.newContext({ baseURL: process.env.CONTROL_URL ?? 'https://127.0.0.1:5443', ignoreHTTPSErrors: true });

export async function login(page, user) {
  const r = await page.request.post('/api/v1/session', { data: { user } });
  if (r.status() !== 204) throw new Error(`login ${user}: ${r.status()}`);
}

export const poc = (page) => page.evaluate(() => JSON.parse(JSON.stringify({ ...window.__poc, latencies: undefined, logLines: undefined })));

export function percentile(xs, q) {
  const s = [...xs].sort((a, b) => a - b);
  return s.length ? Math.round(s[Math.min(s.length - 1, Math.ceil(q * s.length) - 1)] * 10) / 10 : NaN;
}

export function save(testInfo, name, data) {
  const dir = process.env.RESULTS ?? 'results';
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(path.join(dir, `browser-${testInfo.project.name}-${name}.json`), JSON.stringify(data, null, 2));
}

export function watchConsole(page) {
  const errors = [];
  page.on('console', (m) => { if (m.type() === 'error') errors.push(m.text()); });
  page.on('pageerror', (e) => errors.push(String(e)));
  return errors;
}
