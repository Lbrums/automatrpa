// The WCAG 2.2 AA criteria axe-core does not decide (RNF-013; docs/quality/accessibility-review.md): a title
// per screen (2.4.2), keyboard operation with the skip link and a visible focus (2.1.1, 2.4.1, 2.4.7), reflow
// at 320 CSS pixels outside the data grids (1.4.10), text spacing (1.4.12) and the minimum target size of
// the controls (2.5.8). Headless Chromium against the built dist/ and a fake core.
import { expect, test, type Page } from '@playwright/test';
import { FAKE_USER, FakeCore } from '../tests/fakeCore';
import { startFakeServer, type RunningServer } from './fakeServer';

let server: RunningServer;

test.beforeEach(async () => {
  server = await startFakeServer(new FakeCore());
});

test.afterEach(async () => {
  await server.close();
});

const SCREENS: [string, string][] = [
  ['/runs', 'Execuções'],
  ['/flows', 'Fluxos'],
  ['/schedules', 'Agendas'],
  ['/calendars', 'Calendários'],
  ['/health', 'Saúde e métricas'],
  ['/account', 'Minha conta'],
];

async function login(page: Page) {
  await page.goto(`${server.url}/runs`);
  await page.getByLabel('Usuário').fill(FAKE_USER.username);
  await page.getByLabel('Senha').fill(FAKE_USER.password);
  await page.getByRole('button', { name: 'Entrar' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Execuções' })).toBeVisible();
}

/** Elements that end past the right edge of the viewport, outside the data grids (exempt by 1.4.10). */
function overflowing(page: Page) {
  return page.evaluate(() => {
    const width = document.documentElement.clientWidth;
    return Array.from(document.querySelectorAll('body *'))
      .filter((el) => !el.closest('[role=grid], table, .code-editor'))
      .filter((el) => el.getBoundingClientRect().right > width + 1)
      .map((el) => `${el.tagName.toLowerCase()} ${(el.textContent ?? '').trim().slice(0, 30)}`);
  });
}

/** Controls under 24 by 24 CSS pixels; links inside a sentence are exempt (2.5.8, inline). */
function smallTargets(page: Page) {
  return page.evaluate(() =>
    Array.from(
      document.querySelectorAll(
        'button, select, input:not([type=hidden]), [role=button], [role=checkbox], [role=tab], nav a',
      ),
    )
      .filter((el) => !el.closest('.visually-hidden, .skip-link'))
      .map((el) => ({ el, box: el.getBoundingClientRect() }))
      .filter(({ box }) => box.width > 0 && box.height > 0 && (box.width < 24 || box.height < 24))
      .map(({ el, box }) => `${el.tagName.toLowerCase()} ${Math.round(box.width)}x${Math.round(box.height)}`),
  );
}

test('RNF_013_each_screen_has_its_own_title', async ({ page }) => {
  await page.goto(`${server.url}/runs`);
  await expect(page).toHaveTitle('Entrar – AutomatRPA');
  await login(page);
  for (const [path, heading] of SCREENS) {
    await page.goto(`${server.url}${path}`);
    await expect(page.getByRole('heading', { level: 1, name: heading })).toBeVisible();
    await expect(page).toHaveTitle(`${heading} – AutomatRPA`);
  }
});

test('RNF_013_the_login_and_the_menu_work_by_keyboard_with_a_visible_focus', async ({ page }) => {
  await page.goto(`${server.url}/runs`);
  await expect(page.getByLabel('Usuário')).toBeVisible();
  await page.getByLabel('Usuário').focus();
  await page.keyboard.type(FAKE_USER.username);
  await page.keyboard.press('Tab');
  await page.keyboard.type(FAKE_USER.password);
  await page.keyboard.press('Enter');
  await expect(page.getByRole('heading', { level: 1, name: 'Execuções' })).toBeVisible();

  // The first Tab reaches the skip link, which moves the focus to the main content (2.4.1).
  await page.goto(`${server.url}/runs`);
  await expect(page.getByRole('heading', { level: 1, name: 'Execuções' })).toBeVisible();
  await page.keyboard.press('Tab');
  const skip = page.getByRole('link', { name: 'Pular para o conteúdo' });
  await expect(skip).toBeFocused();
  await expect(skip).toBeInViewport();
  await page.keyboard.press('Enter');
  await expect(page.locator('main')).toBeFocused();

  // Every focused control of the menu shows the 3 px outline (2.4.7) and the menu opens a screen (2.1.1).
  await page.goto(`${server.url}/runs`);
  await expect(page.getByRole('heading', { level: 1, name: 'Execuções' })).toBeVisible();
  await page.keyboard.press('Tab');
  await page.keyboard.press('Tab');
  const flows = page.getByRole('link', { name: 'Fluxos', exact: true });
  await expect(flows).toBeFocused();
  const outline = await flows.evaluate((el) => getComputedStyle(el).outlineWidth);
  expect(outline).toBe('3px');
  await page.keyboard.press('Enter');
  await expect(page.getByRole('heading', { level: 1, name: 'Fluxos' })).toBeVisible();
});

test('RNF_013_the_screens_reflow_at_320_pixels_and_their_controls_are_24_pixels', async ({ page }) => {
  await login(page);
  for (const width of [1280, 320]) {
    await page.setViewportSize({ width, height: 800 });
    for (const [path, heading] of SCREENS) {
      await page.goto(`${server.url}${path}`);
      await expect(page.getByRole('heading', { level: 1, name: heading })).toBeVisible();
      expect(await overflowing(page), `${path} at ${width} px`).toEqual([]);
      expect(await smallTargets(page), `${path} at ${width} px`).toEqual([]);
    }
  }
});

test('RNF_013_text_spacing_does_not_hide_content', async ({ page }) => {
  await login(page);
  // The bookmarklet values of 1.4.12: line height 1.5, paragraph spacing 2, letter 0.12 and word 0.16 em.
  // A constructed style sheet, as a person's extension adds it, which the page's CSP does not stop.
  await page.evaluate(() => {
    const sheet = new CSSStyleSheet();
    sheet.replaceSync(
      '* { line-height: 1.5 !important; letter-spacing: 0.12em !important; word-spacing: 0.16em !important; } p { margin-bottom: 2em !important; }',
    );
    document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];
  });
  await page.setViewportSize({ width: 1280, height: 800 });
  expect(await overflowing(page)).toEqual([]);
  await expect(page.getByRole('grid', { name: 'Histórico e fila de execuções' })).toBeVisible();
});
