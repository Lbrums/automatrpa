import { expect, test, type Page } from '@playwright/test';

// RF-025: completion from the published JSON Schema, the step-type catalog and the document.
async function typeAtEnd(page: Page, text: string) {
  await page.goto('/ide');
  await expect(page.getByTestId('problems-status')).toHaveAttribute('data-state', 'done');
  await page.getByRole('textbox', { name: /Editor do fluxo/ }).click();
  await page.keyboard.press('Control+End');
  // Enter auto-indents in CodeMirror, so the lines are inserted as-is and only the last token is typed.
  const cut = text.lastIndexOf('\n') + 1;
  const tail = text.slice(cut).trimStart();
  await page.keyboard.insertText(text.slice(0, cut) + text.slice(cut, text.length - tail.length));
  await page.keyboard.type(tail);
}
const options = (page: Page) => page.locator('.cm-tooltip-autocomplete .cm-completionLabel').allTextContents();

test('RF_025_step_keys_come_from_the_schema', async ({ page }) => {
  await typeAtEnd(page, '\n  - id: extra\n    uses: http.request@1.0.0\n    cr');
  await expect(page.locator('.cm-tooltip-autocomplete')).toBeVisible();
  expect(await options(page)).toContain('credentials');
});

test('RF_025_uses_values_come_from_the_catalog', async ({ page }) => {
  await typeAtEnd(page, '\n  - id: extra\n    uses: ');
  await page.keyboard.press('Control+Space');
  await expect(page.locator('.cm-tooltip-autocomplete')).toBeVisible();
  const o = await options(page);
  expect(o).toEqual(expect.arrayContaining(['http.request@1.0.0', 'http.request@1.1.0', 'email.send@1.0.0']));
});

test('RF_025_with_keys_come_from_the_step_type_manifest', async ({ page }) => {
  await typeAtEnd(page, '\n  - id: extra\n    uses: http.request@1.1.0\n    with:\n      ');
  await page.keyboard.press('Control+Space');
  await expect(page.locator('.cm-tooltip-autocomplete')).toBeVisible();
  expect(await options(page)).toEqual(expect.arrayContaining(['url', 'method', 'timeout_seconds']));
});

test('RF_025_expression_completion_offers_params_of_the_document', async ({ page }) => {
  await typeAtEnd(page, '\n  - id: extra\n    uses: http.request@1.1.0\n    with:\n      url: ${{ params.');
  await expect(page.locator('.cm-tooltip-autocomplete')).toBeVisible();
  expect(await options(page)).toEqual(expect.arrayContaining(['price', 'quantity']));
});
