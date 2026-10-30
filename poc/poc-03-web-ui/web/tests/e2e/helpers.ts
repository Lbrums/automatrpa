import { expect, type Page } from '@playwright/test';

declare global {
  interface Window {
    __cspViolations: string[];
  }
}

/** Records CSP violations and fails on any dialog (an injected alert would open one, T-09). */
export async function guard(page: Page) {
  const problems: string[] = [];
  await page.addInitScript(() => {
    window.__cspViolations = [];
    document.addEventListener('securitypolicyviolation', (e) => window.__cspViolations.push(`${e.violatedDirective} ${e.blockedURI}`));
  });
  page.on('dialog', async (d) => {
    problems.push(`dialog: ${d.message()}`);
    await d.dismiss();
  });
  page.on('pageerror', (e) => problems.push(`pageerror: ${e.message}`));
  return {
    async check() {
      const v = await page.evaluate(() => window.__cspViolations);
      expect([...problems, ...v]).toEqual([]);
    },
  };
}

export async function openIde(page: Page, sample: string) {
  await page.goto(`/ide?sample=${encodeURIComponent(sample)}`);
  await expect(page.getByTestId('problems-status')).toHaveAttribute('data-state', 'done', { timeout: 15_000 });
}

export async function diagnosticsShown(page: Page) {
  return page.getByTestId('problems').locator('tbody tr').evaluateAll((rows) =>
    rows.map((r) => {
      const d = (r as HTMLElement).dataset;
      return { code: d.code, file: d.file, line: Number(d.line), column: Number(d.column), path: d.path, message: r.querySelector('td:last-child')?.textContent ?? '' };
    }),
  );
}

export const pages = ['/runs', '/runs/run-0004', '/ide'];
