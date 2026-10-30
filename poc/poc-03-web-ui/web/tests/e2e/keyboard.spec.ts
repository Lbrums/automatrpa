import { expect, test } from '@playwright/test';

// RNF-013 (WCAG 2.1.1 keyboard, 2.1.2 no keyboard trap, 2.4.1 bypass blocks): the main flow by keyboard only.

test('RNF_013_skip_link_and_navigation_by_keyboard', async ({ page }) => {
  await page.goto('/runs');
  await page.waitForSelector('[role=row] >> nth=3');
  await page.keyboard.press('Tab');
  const skip = page.getByRole('link', { name: 'Ir para o conteúdo' });
  await expect(skip).toBeFocused();
  await expect(skip).toBeInViewport();
  await page.keyboard.press('Tab');
  await expect(page.getByRole('link', { name: 'Execuções' })).toBeFocused();
  await page.keyboard.press('Tab');
  await expect(page.getByRole('link', { name: 'IDE' })).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/\/ide$/);
});

test('RNF_013_runs_table_rows_open_with_keyboard', async ({ page }) => {
  await page.goto('/runs');
  await page.waitForSelector('[role=row] >> nth=3');
  // Focusing the grid focuses its first row; one arrow moves to the second.
  await page.getByRole('grid').focus();
  await expect(page.getByRole('row', { name: /run-0001/ })).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/\/runs\/run-0002$/);
});

test('RNF_013_editor_is_reachable_usable_and_leavable_by_keyboard', async ({ page }) => {
  // A sample with problems, so there is a focusable control after the editor (the problem list).
  await page.goto('/ide?sample=invalid/duplicate_id.flow.yaml');
  await expect(page.getByTestId('problems-status')).toHaveAttribute('data-state', 'done');
  const editor = page.getByRole('textbox', { name: /Editor do fluxo/ });
  // Tab from the mode radio group lands in the editor.
  await page.getByRole('radio', { name: 'Desenvolvimento' }).focus();
  for (let i = 0; i < 5 && !(await editor.evaluate((e) => e === document.activeElement)); i++) await page.keyboard.press('Tab');
  await expect(editor).toBeFocused();
  // Type, open completion with Ctrl+Space and accept with Enter.
  await page.keyboard.press('Control+End');
  await page.keyboard.insertText('\n  - id: extra\n    ');
  await page.keyboard.type('us');
  await expect(page.locator('.cm-tooltip-autocomplete')).toBeVisible();
  // CodeMirror ignores Enter for 75 ms after the list opens (interactionDelay), so a fast typist does not accept by accident.
  await page.waitForTimeout(150);
  await page.keyboard.press('Enter');
  await expect(page.locator('.cm-activeLine')).toHaveText('    uses: ');
  await page.keyboard.press('Control+Space');
  await expect.poll(() => page.locator('.cm-completionLabel').allTextContents()).toContain('http.request@1.1.0');
  await page.keyboard.press('Escape');
  // Tab inside the editor indents (focus stays); Escape then Tab leaves it: no keyboard trap.
  await page.keyboard.press('Tab');
  await expect(editor).toBeFocused();
  await page.keyboard.press('Escape');
  await page.keyboard.press('Tab');
  await expect(editor).not.toBeFocused();
  await expect(page.getByRole('button', { name: /^Ir para linha/ }).first()).toBeFocused();
});

test('RNF_013_problem_list_moves_the_cursor_to_the_error', async ({ page }) => {
  await page.goto('/ide?sample=invalid/duplicate_id.flow.yaml');
  const go = page.getByRole('button', { name: 'Ir para linha 9, coluna 9' });
  await go.focus();
  await page.keyboard.press('Enter');
  const editor = page.getByRole('textbox', { name: /Editor do fluxo/ });
  await expect(editor).toBeFocused();
  const line = await page.evaluate(() => document.querySelector('.cm-activeLine')?.textContent);
  expect(line).toBe('  - id: a');
});
