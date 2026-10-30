import { defineConfig, devices } from '@playwright/test';

// The host must be running (../host.sh start on Linux; scripts/windows on the Windows VM).
// BROWSERS selects projects: "chromium" (default), "msedge", "firefox".
const wanted = (process.env.BROWSERS ?? 'chromium').split(',');
const all = [
  { name: 'chromium', use: { ...devices['Desktop Chrome'] } },
  { name: 'msedge', use: { ...devices['Desktop Edge'], channel: 'msedge' } },
  // Playwright's Firefox driver occasionally never reports a navigation that did happen (see FINDINGS);
  // one retry, and the report lists those tests as flaky instead of hiding them.
  { name: 'firefox', use: { ...devices['Desktop Firefox'] }, retries: 1 },
];

export default defineConfig({
  testDir: 'tests/e2e',
  timeout: 60_000,
  fullyParallel: false,
  workers: 1,
  reporter: [['list'], ['json', { outputFile: `test-results/report-${wanted.join('-')}.json` }]],
  use: { baseURL: process.env.BASE_URL ?? 'http://127.0.0.1:5080', locale: 'pt-BR', timezoneId: 'America/Sao_Paulo' },
  projects: all.filter((p) => wanted.includes(p.name)),
});
