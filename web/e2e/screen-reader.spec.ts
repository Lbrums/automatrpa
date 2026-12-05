// The screen reader pass of the accessibility review (RNF-013; docs/quality/accessibility-review.md, section 4;
// DEC-161, item 3), as close as a headless browser gets: each task of the review's table checked against
// Chromium's accessibility tree, which is what NVDA, JAWS and Narrator read through the browser's
// accessibility API. The names, roles, states and live regions below are what a screen reader announces.
// It does not replace listening with NVDA: speech order, verbosity and the browser's own announcements
// stay outside what this test sees.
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

const RUN = '0190a000-0000-7000-8000-000000000102';
const ATTEMPT = '0190a000-0000-7000-8000-000000000a01';
const SCHEDULE = '0190a000-0000-7000-8000-000000000501';

async function login(page: Page) {
  await page.goto(`${server.url}/runs`);
  await page.getByRole('textbox', { name: 'Usuário' }).fill(FAKE_USER.username);
  await page.getByRole('textbox', { name: 'Senha' }).fill(FAKE_USER.password);
  await page.getByRole('button', { name: 'Entrar' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Execuções' })).toBeVisible();
}

test('RNF_013_screen_reader_sign_in_names_the_fields_and_reads_a_refusal_at_once', async ({ page }) => {
  await page.goto(`${server.url}/runs`);
  await expect(page.getByRole('form', { name: 'Entrar' })).toBeVisible();
  await page.getByRole('textbox', { name: 'Usuário' }).fill(FAKE_USER.username);
  await page.getByRole('textbox', { name: 'Senha' }).fill('senha-errada-falsa');
  await page.getByRole('button', { name: 'Entrar' }).click();
  // role="alert": read when it appears, without moving the focus.
  await expect(page.getByRole('alert')).toHaveText('Usuário ou senha incorretos.');
});

test('RNF_013_screen_reader_menu_history_and_run_detail_read_by_name_and_in_order', async ({ page }) => {
  await login(page);
  const menu = page.getByRole('navigation', { name: 'Navegação principal' });
  await expect(menu.getByRole('link', { name: 'Execuções' })).toHaveAttribute('aria-current', 'page');
  await expect(menu.getByRole('link', { name: 'Fluxos' })).not.toHaveAttribute('aria-current');

  const grid = page.getByRole('grid', { name: 'Histórico e fila de execuções' });
  await expect(grid.getByRole('columnheader')).toHaveText([
    'Estado',
    'Fluxo',
    'Situação',
    'Origem',
    'Espera e execução',
    'Solicitada em',
  ]);
  // The state of each run is text, not a color alone.
  const done = grid.getByRole('row', { name: /daily_report/ });
  await expect(done.getByRole('gridcell', { name: 'Concluída' })).toBeVisible();

  await done.getByRole('link').click();
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Execução de daily_report');
  await expect(page.locator('main').getByRole('heading')).toHaveText([
    'Execução de daily_report',
    'Etapas',
    'Resumo',
    'Arquivos da execução',
  ]);
  await expect(page.getByRole('status').first()).toHaveText('Atualização em tempo real');
});

test('RNF_013_screen_reader_logs_read_as_text_with_the_attempt_error_and_no_empty_value', async ({
  page,
}) => {
  server.core.attemptErrors.set(ATTEMPT, {
    category: 'permanent',
    message: 'driver exited: <b>ModuleNotFoundError</b> ***',
  });
  await login(page);
  await page.goto(`${server.url}/runs/${RUN}/attempts/${ATTEMPT}`);
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Logs da tentativa 1 de build_report');
  const summary = page.getByRole('region', { name: 'Tentativa' });
  // DEC-161: the masked error, read as plain text (T-09).
  await expect(summary.getByRole('definition').filter({ hasText: 'driver exited' })).toHaveText(
    'driver exited: <b>ModuleNotFoundError</b> ***',
  );
  // A time the attempt does not have reads "não informado", not an empty value.
  await expect(summary.getByRole('definition').filter({ hasText: 'não informado' })).toHaveCount(2);
  await expect(page.getByRole('status').filter({ hasText: 'o log está completo' })).toBeVisible();
  const lines = page.getByRole('list', { name: 'Linhas de log' }).getByRole('listitem');
  await expect(lines).toHaveCount(2);
  await expect(lines.nth(1)).toContainText('<img src=x onerror="window.__pwned=1"> não é HTML');
});

test('RNF_013_screen_reader_schedule_form_names_each_field_and_reads_a_refused_save', async ({ page }) => {
  await login(page);
  await page.goto(`${server.url}/schedules/${SCHEDULE}/edit`);
  const form = page.getByRole('form', { name: 'Definição da agenda' });
  await expect(form.getByRole('textbox', { name: 'Nome' })).toHaveValue('relatorio-diario');
  await expect(form.getByRole('textbox', { name: 'Fuso horário' })).toHaveValue('America/Sao_Paulo');
  const times = form.getByRole('radiogroup', { name: 'Horários' });
  await expect(times.getByRole('radio', { name: 'Horários fixos' })).toBeChecked();
  await expect(form.getByRole('checkbox', { name: 'Só em dias úteis do calendário' })).toBeVisible();
  // The calendar is read by its name, never by its id.
  await expect(form.getByRole('button', { name: /Calendário$/ })).not.toContainText('0190a000');

  // The kinds are a radio group read by name; a pointer selects one by its visible label.
  const kinds = form.getByRole('radiogroup', { name: 'Tipo de recorrência' });
  await kinds.getByText('Expressão cron', { exact: true }).click();
  await expect(kinds.getByRole('radio', { name: 'Expressão cron' })).toBeChecked();
  await form.getByRole('textbox', { name: 'Expressão cron' }).fill('0 8 *');
  await form.getByRole('button', { name: 'Salvar agenda' }).click();
  await expect(page.getByRole('alert')).toContainText(
    'Expressão cron inválida (mensagem do servidor falso).',
  );
});

test('RNF_013_screen_reader_ide_editor_is_an_editable_text_with_the_cores_diagnostics', async ({ page }) => {
  server.core.develop();
  await login(page);
  await page.goto(`${server.url}/ide/flows/new`);
  const editor = page.getByRole('textbox', { name: 'Definição do novo fluxo' });
  await expect(editor).toHaveAttribute('contenteditable', 'true');
  const diagnostics = page.getByRole('region', { name: 'Diagnósticos' });
  await expect(diagnostics.getByRole('status')).toHaveText('Nenhum problema encontrado.');
  await editor.click();
  await page.keyboard.press('ControlOrMeta+End');
  await page.keyboard.type('# nao_existe.etapa@1.0.0');
  await expect(diagnostics).toContainText('Tipo de etapa desconhecido (mensagem do servidor falso)');
});
