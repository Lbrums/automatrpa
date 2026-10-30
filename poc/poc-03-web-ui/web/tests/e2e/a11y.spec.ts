import { mkdirSync, writeFileSync } from 'node:fs';
import AxeBuilder from '@axe-core/playwright';
import { expect, test, type Page } from '@playwright/test';

// CA-016.5 / RNF-013: automatic accessibility check (WCAG 2.0, 2.1 and 2.2, levels A and AA) of the main screens.
const screens: { name: string; open: (p: Page) => Promise<void> }[] = [
  { name: 'runs', open: async (p) => { await p.goto('/runs'); await p.waitForSelector('[role=row] >> nth=5'); } },
  { name: 'run-detail', open: async (p) => { await p.goto('/runs/run-0004'); await p.waitForSelector('.log-line'); } },
  { name: 'ide-flow-with-problems', open: async (p) => { await p.goto('/ide?sample=invalid/duplicate_id.flow.yaml'); await p.waitForSelector('[data-testid=problems]'); } },
  { name: 'ide-python', open: async (p) => { await p.goto('/ide'); await p.getByRole('tab', { name: 'Etapa Python' }).click(); await p.waitForSelector('.cm-content'); } },
  { name: 'ide-diff', open: async (p) => { await p.goto('/ide'); await p.getByRole('tab', { name: 'Comparar versões' }).click(); await p.waitForSelector('.cm-mergeView'); } },
  { name: 'ide-completion-open', open: async (p) => {
      await p.goto('/ide'); await p.waitForSelector('[data-state=done]');
      const ed = p.getByRole('textbox', { name: /Editor do fluxo/ });
      await ed.click(); await p.keyboard.press('Control+End'); await p.keyboard.insertText('\n  - id: x\n    '); await p.keyboard.type('us');
      await p.waitForSelector('.cm-tooltip-autocomplete');
    } },
];

const summary: Record<string, { id: string; impact: string | null | undefined; nodes: number; help: string }[]> = {};

for (const s of screens) {
  test(`CA_016_5_no_critical_or_serious_violation_on_${s.name}`, async ({ page }, info) => {
    await s.open(page);
    // @axe-core/playwright types come from its own playwright-core; the runtime API is the same.
    const r = await new AxeBuilder({ page: page as never }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).analyze();
    summary[s.name] = r.violations.map((v) => ({ id: v.id, impact: v.impact, nodes: v.nodes.length, help: v.help }));
    await info.attach('axe', { body: JSON.stringify(r.violations, null, 2), contentType: 'application/json' });
    expect(r.violations.filter((v) => v.impact === 'critical' || v.impact === 'serious').map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`)).toEqual([]);
  });
}

// Playwright requires a destructuring pattern for the fixtures argument.
// eslint-disable-next-line no-empty-pattern
test.afterAll(({}, info) => {
  mkdirSync('../results', { recursive: true });
  writeFileSync(`../results/axe-${info.project.name}.json`, JSON.stringify(summary, null, 2));
});
