// Browser checks of the ADR-009 event layer. BASE_URL is the origin under test (core direct or IIS in
// front); CONTROL_URL reaches the PoC control routes on the core. BROWSERS: chromium, msedge, firefox.
import { defineConfig } from '@playwright/test';

const browsers = (process.env.BROWSERS ?? 'chromium').split(',');
export default defineConfig({
  testDir: './tests',
  workers: 1,
  fullyParallel: false,
  timeout: 180_000,
  reporter: [['list']],
  use: { baseURL: process.env.BASE_URL ?? 'https://127.0.0.1:5443', ignoreHTTPSErrors: true },
  projects: browsers.map((b) => ({
    name: b,
    use: b === 'msedge' ? { browserName: 'chromium', channel: 'msedge' } : { browserName: b },
  })),
});
