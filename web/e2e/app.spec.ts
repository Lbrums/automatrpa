// The built interface in headless Chromium against a fake core: the reference CSP with no violation
// (CA-016.4), no request outside the origin, live state within 5 s (CA-015.1, interface side), the degraded
// polling, logs as text (T-09) and axe-core on the main screens (CA-016.5).
import AxeBuilder from '@axe-core/playwright';
import { expect, test, type Page } from '@playwright/test';
import { FAKE_USER, FakeCore, IDS } from '../tests/fakeCore';
import { startFakeServer, type RunningServer } from './fakeServer';

let server: RunningServer;
let violations: string[];
let foreign: string[];
/** Violations a test provokes on purpose; the console reports them asynchronously. */
let expected: RegExp | undefined;
let expectedForeign: string | undefined;

test.beforeEach(async ({ page }) => {
  server = await startFakeServer(new FakeCore());
  violations = [];
  foreign = [];
  expected = undefined;
  expectedForeign = undefined;
  page.on('console', (msg) => {
    if (/Content Security Policy|Refused to/i.test(msg.text())) violations.push(msg.text());
  });
  page.on('request', (req) => {
    if (!req.url().startsWith(server.url)) foreign.push(req.url());
  });
  await page.addInitScript(() => {
    document.addEventListener('securitypolicyviolation', (e) => {
      console.error(`Content Security Policy violation: ${e.violatedDirective} ${e.blockedURI}`);
    });
  });
});

test.afterEach(async () => {
  expect(violations.filter((v) => !expected?.test(v))).toEqual([]);
  expect(foreign.filter((u) => u !== expectedForeign)).toEqual([]);
  await server.close();
});

async function login(page: Page) {
  await page.goto(`${server.url}/runs`);
  await page.getByLabel('Usuário').fill(FAKE_USER.username);
  await page.getByLabel('Senha').fill(FAKE_USER.password);
  await page.getByRole('button', { name: 'Entrar' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Execuções' })).toBeVisible();
}

async function expectAccessible(page: Page) {
  const result = await new AxeBuilder({ page }).analyze();
  const serious = result.violations.filter((v) => v.impact === 'critical' || v.impact === 'serious');
  expect(serious.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`)).toEqual([]);
}

test('CA_016_4_the_csp_header_blocks_external_and_inline_scripts', async ({ page }) => {
  const response = await page.goto(`${server.url}/runs`);
  const header = response?.headers()['content-security-policy'] ?? '';
  expect(header).toContain("script-src 'self'");
  expect(header).not.toContain('unsafe-inline');
  expect(header).not.toContain('unsafe-eval');
  const nonce = await page.locator('meta[name="csp-nonce"]').getAttribute('content');
  expect(nonce).not.toBe('__CSP_NONCE__');
  expect(header).toContain(`'nonce-${nonce}'`);
  await expect(page.getByRole('heading', { name: 'Entrar' })).toBeVisible();
  await expectAccessible(page);
  // An injected inline script is blocked by the policy.
  expected = /script-src/;
  const ran = await page.evaluate(() => {
    const s = document.createElement('script');
    s.textContent = 'window.__inline = 1';
    document.head.appendChild(s);
    return (window as unknown as { __inline?: number }).__inline;
  });
  expect(ran).toBeUndefined();
  // A script from another origin is blocked by the policy: the browser refuses it before the network.
  const refused = page.waitForEvent('requestfailed', (r) => r.url().includes('cdn.example.invalid'));
  const blocked = await page.evaluate(
    () =>
      new Promise<string>((resolve) => {
        document.addEventListener(
          'securitypolicyviolation',
          (e) => resolve(`${e.violatedDirective} ${e.blockedURI}`),
          {
            once: true,
          },
        );
        const s = document.createElement('script');
        s.src = 'https://cdn.example.invalid/evil.js';
        document.head.appendChild(s);
      }),
  );
  expect(blocked).toMatch(/^script-src(-elem)? https:\/\/cdn\.example\.invalid/);
  expect((await refused).failure()?.errorText).toMatch(/^csp$|BLOCKED_BY_CSP/i);
  expected = /script-src/;
  // The browser reports the refused request too; it failed with the CSP error above, nothing left the page.
  expectedForeign = 'https://cdn.example.invalid/evil.js';
});

test('React Aria styles carry the per-response nonce and break no CSP rule', async ({ page }) => {
  await login(page);
  await page.getByRole('button', { name: /Todas as origens/ }).click();
  await expect(page.getByRole('listbox')).toBeVisible();
  const { nonce, styles } = await page.evaluate(() => ({
    nonce: document.querySelector<HTMLMetaElement>('meta[name="csp-nonce"]')?.content,
    styles: [...document.querySelectorAll('style')].map((s) => s.nonce),
  }));
  expect(styles.length).toBeGreaterThan(0);
  for (const styleNonce of styles) expect(styleNonce).toBe(nonce);
  await page.keyboard.press('Escape');
});

test('CA_015_1_a_run_state_change_shows_within_5_seconds', async ({ page }) => {
  await login(page);
  const grid = page.getByRole('grid', { name: 'Histórico e fila de execuções' });
  await expect(grid.getByText('Na fila')).toBeVisible();
  await expect(page.getByText('Atualização em tempo real')).toBeVisible();
  await expectAccessible(page);
  const started = Date.now();
  server.core.transition(IDS.runQueued, 'running');
  await expect(grid.getByText('Em execução')).toBeVisible({ timeout: 5_000 });
  expect(Date.now() - started).toBeLessThan(5_000);
  const refetch = server.core.requests.filter((r) => r.path === '/api/v1/runs').at(-1);
  expect(refetch?.background).toBe('1');
});

test('degraded mode polls every 3 s and still updates within 5 s of the failure being detected', async ({
  page,
}) => {
  server.core.eventsDown = true;
  await login(page);
  await expect(page.getByText('Atualização reduzida: consultando a cada 3 segundos')).toBeVisible({
    timeout: 10_000,
  });
  server.core.transition(IDS.runQueued, 'running');
  const grid = page.getByRole('grid', { name: 'Histórico e fila de execuções' });
  await expect(grid.getByText('Em execução')).toBeVisible({ timeout: 5_000 });
  // The refused stream answers are network errors the browser logs; they are not CSP violations.
  expected = /503/;
});

test('keeps the last data through a 25 s core outage and recovers without a reload', async ({ page }) => {
  test.setTimeout(90_000);
  await login(page);
  const grid = page.getByRole('grid', { name: 'Histórico e fila de execuções' });
  await expect(page.getByText('Atualização em tempo real')).toBeVisible();
  // The core goes down: the stream drops and every route answers 503 (maintenance).
  server.core.down = true;
  server.dropStreams();
  await expect(page.getByText('Atualização reduzida: consultando a cada 3 segundos')).toBeVisible({
    timeout: 15_000,
  });
  await expect(
    page.getByText(/Não foi possível atualizar agora; mostrando os últimos dados lidos\./),
  ).toBeVisible({
    timeout: 15_000,
  });
  await page.waitForTimeout(25_000);
  await expect(grid.getByText('Na fila')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Tentar novamente' })).toHaveCount(0);
  // The core is back with a change made meanwhile: the screen shows it by itself.
  server.core.down = false;
  server.core.transition(IDS.runQueued, 'running');
  await expect(grid.getByText('Em execução')).toBeVisible({ timeout: 10_000 });
  await expect(page.getByText(/Não foi possível atualizar agora/)).toHaveCount(0, { timeout: 10_000 });
  // The refused answers are network errors the browser logs; they are not CSP violations.
  expected = /503/;
});

test('CA_016_5_the_main_screens_pass_the_automatic_accessibility_check', async ({ page }) => {
  await page.goto(`${server.url}/runs`);
  await expect(page.getByRole('heading', { name: 'Entrar' })).toBeVisible();
  await expectAccessible(page);
  await login(page);
  await expect(page.getByRole('grid', { name: 'Histórico e fila de execuções' })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('link', { name: /Abrir a execução de daily_report/ }).click();
  await expect(page.getByText('build_report', { exact: true })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('link', { name: 'Logs da tentativa 1 de build_report' }).click();
  await expect(page.getByRole('list', { name: 'Linhas de log' })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('link', { name: 'Fluxos' }).click();
  await expect(page.getByRole('grid', { name: 'Fluxos visíveis' })).toBeVisible();
  await expectAccessible(page);
  // The operation screens of M5 (RF-016).
  await page.getByRole('link', { name: 'Notificações de invoices' }).click();
  await expect(page.getByRole('grid', { name: 'Quem recebe e-mail sobre o fluxo' })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('list', { name: 'Planejamento' }).getByRole('link', { name: 'Agendas' }).click();
  await expect(page.getByRole('grid', { name: 'Agendas do ambiente' })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('link', { name: 'relatorio-diario' }).click();
  await expect(page.getByRole('grid', { name: 'Disparos da agenda' })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('button', { name: 'Excluir' }).click();
  await expect(page.getByRole('alertdialog')).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('button', { name: 'Cancelar' }).click();
  await page.getByRole('link', { name: 'Alterar' }).click();
  await expect(
    page.getByRole('heading', { level: 1, name: 'Alterar a agenda relatorio-diario' }),
  ).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('link', { name: 'Calendários' }).click();
  await expect(page.getByRole('grid', { name: 'Calendários do ambiente' })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('link', { name: 'br-nacional' }).click();
  await expect(page.getByRole('grid', { name: 'Feriados do calendário' })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('link', { name: 'Saúde' }).click();
  await expect(page.getByRole('grid', { name: 'Agentes por ambiente' })).toBeVisible();
  await page.getByRole('tab', { name: 'Métricas' }).click();
  await page.getByRole('button', { name: 'Mostrar métricas' }).click();
  await expect(page.getByRole('grid', { name: 'Amostras das métricas' })).toBeVisible();
  await expectAccessible(page);
});

test('schedule form: preview and save through the API, with the refusal as the API wrote it', async ({
  page,
}) => {
  await login(page);
  await page.getByRole('link', { name: 'Agendas', exact: true }).click();
  await page.getByRole('link', { name: 'Nova agenda' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Nova agenda' })).toBeVisible();
  await page.getByRole('textbox', { name: /^Nome/ }).fill('fechamento');
  await page.getByRole('button', { name: /Fluxo/ }).click();
  await page.getByRole('option', { name: 'invoices' }).click();
  await page.getByText('Expressão cron', { exact: true }).click();
  await page.getByRole('textbox', { name: /^Expressão cron/ }).fill('0 8 * *');
  await page.getByRole('button', { name: 'Ver próximos disparos' }).click();
  await expect(page.getByText('Expressão cron inválida (mensagem do servidor falso).')).toBeVisible();
  await page.getByRole('textbox', { name: /^Expressão cron/ }).fill('0 8 * * 1-5');
  await page.getByRole('button', { name: 'Ver próximos disparos' }).click();
  const list = page.getByRole('list', { name: 'Próximos disparos da regra' });
  await expect(list.getByRole('listitem')).toHaveCount(2);
  await expectAccessible(page);
  await page.getByRole('button', { name: 'Salvar agenda' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Agenda fechamento' })).toBeVisible();
  const created = server.core.requests.find((r) => r.method === 'POST' && r.path === '/api/v1/schedules');
  expect(created?.csrf).toBe(server.core.csrfToken);
  // The refused preview is an answer of the API that the browser logs; it is not a CSP violation.
  expected = /422/;
});

test('history filters go to GET /runs and the calendar import sends the file as text/csv', async ({
  page,
}) => {
  await login(page);
  await page.getByRole('button', { name: /Todas as origens/ }).click();
  await page.getByRole('option', { name: 'Agenda' }).click();
  const grid = page.getByRole('grid', { name: 'Histórico e fila de execuções' });
  await expect(grid.getByText('invoices')).toHaveCount(0);
  await expect(grid.getByText('daily_report')).toBeVisible();
  expect(server.core.requests.filter((r) => r.path === '/api/v1/runs').at(-1)?.search).toContain(
    'trigger=schedule',
  );
  await page.getByLabel('Solicitadas a partir de').fill('2026-11-12T05:00');
  await expect
    .poll(() =>
      new URLSearchParams(server.core.requests.filter((r) => r.path === '/api/v1/runs').at(-1)?.search).get(
        'requestedFrom',
      ),
    )
    .toBe('2026-11-12T08:00:00.000Z');
  await expectAccessible(page);

  await page.getByRole('link', { name: 'Calendários' }).click();
  await page.getByRole('link', { name: 'br-nacional' }).click();
  await page.getByRole('button', { name: 'Importar arquivo' }).click();
  await page
    .getByRole('textbox', { name: /^Conteúdo do arquivo/ })
    .fill('2026-07-09;Revolução Constitucionalista');
  await page.getByRole('button', { name: 'Importar', exact: true }).click();
  await expect(page.getByText('1 adicionados, 0 renomeados, 1 mantidos.')).toBeVisible();
  const imported = server.core.requests.find((r) => r.path.endsWith('/holidays/import'));
  expect(imported?.contentType).toMatch(/^text\/csv/);
  expect(imported?.ifMatch).toBe('"3"');
  await page.getByRole('button', { name: 'Fechar' }).click();
  await expect(
    page.getByRole('grid', { name: 'Feriados do calendário' }).getByText('Revolução Constitucionalista'),
  ).toBeVisible();
});

test('run detail and live attempt logs render untrusted text as text', async ({ page }) => {
  const step = server.core.steps.get(IDS.runDone)?.[0];
  if (step?.attempts?.[0]) step.attempts[0].state = 'running';
  await login(page);
  await page.getByRole('link', { name: /Abrir a execução de daily_report/ }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Execução de daily_report' })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('link', { name: 'Logs da tentativa 1 de build_report' }).click();
  const list = page.getByRole('list', { name: 'Linhas de log' });
  await expect(list.getByText('<img src=x onerror="window.__pwned=1"> não é HTML')).toBeVisible();
  await expect(page.getByText('Atualização em tempo real')).toBeVisible();
  server.core.addLog(IDS.attempt, '<script>window.__pwned=2</script> ao vivo');
  await expect(list.getByText('<script>window.__pwned=2</script> ao vivo')).toBeVisible({ timeout: 5_000 });
  expect(await page.locator('.log img, .log script').count()).toBe(0);
  expect(await page.evaluate(() => (window as unknown as { __pwned?: number }).__pwned)).toBeUndefined();
  await expectAccessible(page);
});

test('flows list and logout', async ({ page }) => {
  await login(page);
  await page.getByRole('link', { name: 'Fluxos' }).click();
  await expect(page.getByRole('grid', { name: 'Fluxos visíveis' }).getByText('invoices')).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('button', { name: 'Sair' }).click();
  await expect(page.getByText('Você saiu.')).toBeVisible();
  const logout = server.core.requests.find((r) => r.method === 'DELETE');
  expect(logout?.csrf).toBe(server.core.csrfToken);
});

test('RF_019_a_person_turns_the_second_factor_on_with_the_secret_shown_once', async ({ page }) => {
  await login(page);
  await page.getByRole('link', { name: /Ana Teste/ }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Minha conta' })).toBeVisible();
  await expect(page.getByText('O segundo fator está desligado.')).toBeVisible();
  await expectAccessible(page);
  await page.getByLabel('Senha').fill('wrong-password');
  await page.getByRole('button', { name: 'Ligar o segundo fator' }).click();
  await expect(page.getByRole('alert')).toBeVisible();
  await page.getByLabel('Senha').fill(FAKE_USER.password);
  await page.getByRole('button', { name: 'Ligar o segundo fator' }).click();
  await expect(page.getByText('FAKESECRETFAKESECRETFAKESECRET23', { exact: true })).toBeVisible();
  await expectAccessible(page);
  await page.getByLabel('Código de verificação').fill('123456');
  await page.getByRole('button', { name: 'Confirmar' }).click();
  await expect(page.getByText(/O segundo fator está ligado/)).toBeVisible();
  // The secret is shown once: it is gone from the screen once confirmed.
  await expect(page.getByText('FAKESECRETFAKESECRETFAKESECRET23', { exact: true })).toHaveCount(0);
  const confirm = server.core.requests.find((r) => r.path === '/api/v1/session/second-factor/confirm');
  expect(confirm?.csrf).toBe(server.core.csrfToken);
});

test('CA_025_1_a_flow_is_written_validated_created_and_run_in_the_ide_under_the_csp', async ({ page }) => {
  server.core.develop();
  await login(page);
  await page.getByRole('link', { name: 'IDE' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Novo fluxo' })).toBeVisible();
  const editor = page.getByRole('textbox', { name: 'Definição do novo fluxo' });
  await expect(editor).toBeVisible();
  // Typed with the keyboard at the end of the template, then erased: the core answers each time.
  const comment = '# nao_existe.etapa@1.0.0';
  await editor.click();
  await page.keyboard.press('ControlOrMeta+End');
  await page.keyboard.type(comment);
  await expect(page.getByText(/Tipo de etapa desconhecido \(mensagem do servidor falso\)/)).toBeVisible();
  await expect(page.locator('.cm-lint-marker-error')).toHaveCount(1);
  for (let i = 0; i < comment.length; i++) await page.keyboard.press('Backspace');
  await expect(page.getByText('Nenhum problema encontrado.')).toBeVisible();
  // Completion offers the catalog's step types after uses: and the manifest's inputs under with: (ADR-008).
  await page.keyboard.press('ControlOrMeta+End');
  await page.keyboard.type('  - id: second\n');
  await page.keyboard.press('Shift+Home');
  await page.keyboard.type('    uses: cu');
  await page.getByRole('option', { name: /custom\.greet@1\.0\.0/ }).click();
  await page.keyboard.type('\n');
  await page.keyboard.press('Shift+Home');
  await page.keyboard.type('    with:\n');
  await page.keyboard.press('Shift+Home');
  await page.keyboard.type('      na');
  await page.getByRole('option', { name: /name/ }).click();
  await page.keyboard.type('Ana');
  await expect(editor).toContainText('uses: custom.greet@1.0.0');
  await expect(editor).toContainText('name: Ana');
  await expect(page.getByText('Nenhum problema encontrado.')).toBeVisible();
  // The editor's own styles carry the per-response nonce (ADR-008).
  const { nonce, styles } = await page.evaluate(() => ({
    nonce: document.querySelector<HTMLMetaElement>('meta[name="csp-nonce"]')?.content,
    styles: [...document.querySelectorAll('style')].map((s) => s.nonce),
  }));
  for (const styleNonce of styles) expect(styleNonce).toBe(nonce);
  await expectAccessible(page);

  await page.getByRole('button', { name: /Pasta/ }).click();
  await page.getByRole('option', { name: 'equipe-dev' }).click();
  await page.getByRole('button', { name: 'Criar o fluxo' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Editar o fluxo new_flow' })).toBeVisible();
  await page.getByRole('button', { name: 'Executar o fluxo' }).click();
  await expect(page.getByRole('img', { name: 'Captura de tela tela.png' })).toBeVisible();
});
