import { expect, test } from '@playwright/test';
import { guard, pages } from './helpers';

// RF-016 security rules, CA-016.4 (CSP) and T-09 (untrusted content rendered as text).

test('CA_016_4_csp_header_has_no_unsafe_script_and_a_fresh_style_nonce', async ({ request }) => {
  const a = await request.get('/runs');
  const b = await request.get('/runs');
  const csp = a.headers()['content-security-policy']!;
  expect(csp).toContain("script-src 'self';");
  expect(csp).not.toContain('unsafe-inline');
  expect(csp).not.toContain('unsafe-eval');
  expect(csp).toMatch(/style-src 'self' 'nonce-[A-Za-z0-9+/=]+'/);
  expect(csp).toContain("frame-ancestors 'none'");
  expect(b.headers()['content-security-policy']).not.toEqual(csp);
  expect(a.headers()['x-content-type-options']).toBe('nosniff');
});

test('CA_016_4_csp_blocks_external_and_inline_scripts', async ({ page }) => {
  await page.goto('/runs');
  await page.waitForSelector('[role=row]');
  const result = await page.evaluate(async () => {
    const seen: string[] = [];
    document.addEventListener('securitypolicyviolation', (e) => seen.push(e.violatedDirective));
    const ext = document.createElement('script');
    ext.src = 'https://cdn.example.com/x.js';
    document.head.append(ext);
    const inline = document.createElement('script');
    inline.textContent = 'window.__ran = true';
    document.head.append(inline);
    await new Promise((r) => setTimeout(r, 300));
    return { seen, ran: (window as unknown as { __ran?: boolean }).__ran === true };
  });
  expect(result.ran).toBe(false);
  expect(result.seen.filter((d) => d.startsWith('script-src')).length).toBeGreaterThanOrEqual(2);
});

for (const path of pages) {
  test(`CA_016_4_no_csp_violation_or_dialog_on_${path}`, async ({ page }) => {
    const g = await guard(page);
    await page.goto(path);
    await page.waitForLoadState('networkidle');
    if (path === '/ide') {
      await page.getByRole('tab', { name: 'Etapa Python' }).click();
      await expect(page.getByRole('textbox', { name: 'Editor da etapa Python' })).toBeVisible();
      await page.getByRole('tab', { name: 'Comparar versões' }).click();
      await expect(page.locator('.cm-mergeView')).toBeVisible();
    }
    await g.check();
  });
}

test('T_09_step_messages_and_logs_are_rendered_as_text', async ({ page }) => {
  const g = await guard(page);
  await page.goto('/runs');
  const grid = page.getByRole('grid');
  await expect(grid.getByText('<img src=x onerror=alert(1)>timeout').first()).toBeVisible();
  await expect(grid.getByText(`Falha: "<script>alert('x')</script>"`).first()).toBeVisible();
  expect(await grid.locator('img, script').count()).toBe(0);
  await page.goto('/runs/run-0004');
  const log = page.getByRole('region', { name: /Linhas de log/ });
  await expect(log.locator('.log-line').first()).toBeVisible();
  await log.evaluate((el) => (el.scrollTop = 45 * 20)); // line 50 holds markup; the list is virtualized
  await expect(log.getByText('<b onmouseover=alert(50)>bold?</b> run-0004')).toBeVisible();
  expect(await log.locator('b').count()).toBe(0);
  await g.check();
});

test('CA_025_5_screenshot_is_shown_only_when_the_artifact_is_a_png', async ({ page }) => {
  await page.goto('/runs/run-0004');
  const img = page.getByRole('img', { name: /Captura de tela/ });
  await expect(img).toBeVisible();
  await expect.poll(() => img.evaluate((i: HTMLImageElement) => i.naturalWidth)).toBe(320);
  await page.goto('/runs/run-0003');
  await expect(page.getByRole('alert')).toContainText('não é uma imagem válida');
  expect(await page.locator('img.shot').count()).toBe(0);
});

test('RF_016_session_cookie_is_http_only_secure_and_same_site_strict', async ({ page, context }) => {
  await page.goto('/runs');
  await page.waitForSelector('[role=row]');
  const c = (await context.cookies()).find((x) => x.name === '__Host-automatrpa-session');
  expect(c).toMatchObject({ httpOnly: true, secure: true, sameSite: 'Strict' });
  expect(await page.evaluate(() => document.cookie)).not.toContain('automatrpa-session');
});

test('RF_016_state_changing_call_without_anti_forgery_header_is_refused', async ({ page }) => {
  await page.goto('/runs');
  await page.waitForSelector('[role=row]');
  const status = await page.evaluate(async () => {
    const r = await fetch('/api/v0/flows/validate', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ content: 'x', file: 'x' }) });
    return r.status;
  });
  expect(status).toBe(403);
});

test('CA_024_5_ui_loads_nothing_from_another_origin', async ({ page, baseURL }) => {
  // Offline installations (CA-024.5): every request made by the UI goes to its own origin.
  const origin = new URL(baseURL!).origin;
  const foreign: string[] = [];
  page.on('request', (r) => {
    if (!r.url().startsWith(origin) && !r.url().startsWith('blob:') && !r.url().startsWith('data:')) foreign.push(r.url());
  });
  for (const path of ['/runs', '/runs/run-0004', '/ide?sample=invalid/duplicate_id.flow.yaml']) {
    await page.goto(path);
    await page.waitForLoadState('networkidle');
  }
  await page.getByRole('tab', { name: 'Comparar versões' }).click();
  await page.waitForLoadState('networkidle');
  expect(foreign).toEqual([]);
});
