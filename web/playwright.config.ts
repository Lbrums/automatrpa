import { defineConfig } from '@playwright/test';

// Headless Chromium against the built dist/ (run `npm run build` first). Each test starts its own fake core.
// PLAYWRIGHT_CHROMIUM may point at a preinstalled browser; otherwise Playwright's own is used.
const executablePath = process.env.PLAYWRIGHT_CHROMIUM;

export default defineConfig({
  testDir: 'e2e',
  fullyParallel: false,
  workers: 1,
  reporter: [['list']],
  timeout: 30_000,
  use: {
    headless: true,
    browserName: 'chromium',
    locale: 'pt-BR',
    timezoneId: 'America/Sao_Paulo',
    ...(executablePath ? { launchOptions: { executablePath } } : {}),
  },
});
