// The operation screens of M5 in jsdom, over the fake core (RF-016): history filters (CA-015.3), schedules with
// their next fire, fire history, preview and If-Match (RF-007), calendars (RF-022), health and metrics (RF-015,
// RNF-006), flow notifications (DEC-43), the attempt detail (CA-015.7) and actions shown by role.
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { navigate } from '../src/app/router';
import { FakeCore, IDS } from './fakeCore';
import { expectAccessible, login, start } from './harness';

beforeEach(() => {
  window.history.replaceState(null, '', '/runs');
});
afterEach(() => {
  window.history.replaceState(null, '', '/');
});

function lastRequest(core: FakeCore, method: string, path: string) {
  return core.requests.filter((r) => r.method === method && r.path === `/api/v1${path}`).at(-1);
}

/** Opens a React Aria select by its current value and picks an option. */
async function choose(button: RegExp, option: string) {
  fireEvent.click(await screen.findByRole('button', { name: button }));
  fireEvent.click(await screen.findByRole('option', { name: option }));
}

describe('history filters', () => {
  it('CA_015_3_the_history_filters_by_trigger_schedule_and_period_through_get_runs', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    const table = await screen.findByRole('grid', { name: 'Histórico e fila de execuções' });
    await expectAccessible(view.container);

    await choose(/Todas as origens/, 'Agenda');
    await waitFor(() => expect(lastRequest(core, 'GET', '/runs')?.search).toContain('trigger=schedule'));
    const runs = () => screen.getByRole('grid', { name: 'Histórico e fila de execuções' });
    await waitFor(() => expect(within(runs()).queryByText('invoices')).toBeNull());
    expect(within(runs()).getByText('daily_report')).toBeTruthy();
    expect(table).toBeTruthy();

    // The period is typed in the user's zone and sent as an instant; the schedule comes from its detail.
    act(() => navigate(`/runs?schedule=${IDS.schedule}&scheduleName=relatorio-diario&from=2026-11-12T05:00`));
    await waitFor(() => {
      const search = new URLSearchParams(lastRequest(core, 'GET', '/runs')?.search);
      expect(search.get('schedule')).toBe(IDS.schedule);
      expect(search.get('requestedFrom')).toBe(new Date('2026-11-12T05:00').toISOString());
    });
    expect(screen.getByText('Filtrando pela agenda relatorio-diario')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Limpar filtros' }));
    await waitFor(() => expect(lastRequest(core, 'GET', '/runs')?.search).not.toContain('schedule='));
  });

  it('filters by folder and flow with the lists of the API', async () => {
    const core = new FakeCore();
    start(core);
    await login();
    await choose(/Todas as pastas/, 'default');
    await waitFor(() => expect(lastRequest(core, 'GET', '/runs')?.search).toContain(`folder=${IDS.folder}`));
    await choose(/Todos os fluxos/, 'invoices');
    await waitFor(() =>
      expect(lastRequest(core, 'GET', '/runs')?.search).toContain(`flow=${IDS.flowInvoices}`),
    );
  });
});

describe('schedules', () => {
  it('lists the schedules with the next fire in the zone of the schedule and of the viewer', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    fireEvent.click(screen.getByRole('link', { name: 'Agendas' }));
    const table = await screen.findByRole('grid', { name: 'Agendas do ambiente' });
    expect(within(table).getByText('relatorio-diario')).toBeTruthy();
    expect(within(table).getByText('2026-11-13T08:00-03:00[America/Sao_Paulo]')).toBeTruthy();
    expect(within(table).getByText('Diária')).toBeTruthy();
    expect(within(table).getByText(/13\/11\/2026/)).toBeTruthy();
    await expectAccessible(view.container);
  });

  it('shows the detail and the fire history, then pauses and resumes with If-Match and CSRF', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    act(() => navigate(`/schedules/${IDS.schedule}`));
    await screen.findByRole('heading', { level: 1, name: 'Agenda relatorio-diario' });
    const fires = await screen.findByRole('grid', { name: 'Disparos da agenda' });
    expect(within(fires).getByText('Execução criada')).toBeTruthy();
    expect(within(fires).getByText('Perdido e ignorado')).toBeTruthy();
    expect(within(fires).getByRole('link', { name: 'Abrir a execução' }).getAttribute('href')).toBe(
      `/runs/${IDS.runDone}`,
    );
    expect(screen.getByText('br-nacional')).toBeTruthy();
    await expectAccessible(view.container);

    fireEvent.click(screen.getByRole('button', { name: 'Pausar' }));
    await screen.findByRole('button', { name: 'Reativar' });
    const pause = lastRequest(core, 'POST', `/schedules/${IDS.schedule}/pause`);
    expect(pause?.ifMatch).toBe('"2"');
    expect(pause?.csrf).toBe(core.csrfToken);
    expect(screen.getAllByText('Pausada').length).toBeGreaterThan(0);

    fireEvent.click(screen.getByRole('button', { name: 'Reativar' }));
    await screen.findByRole('button', { name: 'Pausar' });
    expect(lastRequest(core, 'POST', `/schedules/${IDS.schedule}/resume`)?.ifMatch).toBe('"3"');

    // The runs of the schedule: the history filtered by it.
    expect(screen.getByRole('link', { name: 'Execuções desta agenda' }).getAttribute('href')).toContain(
      `schedule=${IDS.schedule}`,
    );
  });

  it('shows the stale-version refusal of the API and deletes after a confirmation', async () => {
    const core = new FakeCore();
    start(core);
    await login();
    act(() => navigate(`/schedules/${IDS.schedule}`));
    await screen.findByRole('heading', { level: 1, name: 'Agenda relatorio-diario' });
    const schedule = core.schedules[0];
    if (schedule) schedule.version = 9;
    fireEvent.click(screen.getByRole('button', { name: 'Pausar' }));
    expect((await screen.findByRole('alert')).textContent).toContain('Outra pessoa alterou isto antes.');

    fireEvent.click(screen.getByRole('button', { name: 'Excluir' }));
    const dialog = await screen.findByRole('alertdialog');
    expect(within(dialog).getByText('Excluir a agenda relatorio-diario?')).toBeTruthy();
    if (schedule) schedule.version = 2;
    fireEvent.click(within(dialog).getByRole('button', { name: 'Excluir a agenda' }));
    await screen.findByRole('heading', { level: 1, name: 'Agendas' });
    expect(lastRequest(core, 'DELETE', `/schedules/${IDS.schedule}`)?.ifMatch).toBe('"2"');
    expect(await screen.findByText('Nenhuma agenda encontrada.')).toBeTruthy();
  });

  it('creates a schedule: the preview and the refusal come from the API, never from the browser', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    act(() => navigate('/schedules/new'));
    await screen.findByRole('heading', { level: 1, name: 'Nova agenda' });
    await expectAccessible(view.container);
    fireEvent.change(screen.getByLabelText(/^Nome/), { target: { value: 'fechamento' } });
    await choose(/Fluxo/, 'invoices');
    fireEvent.click(screen.getByRole('radio', { name: 'Expressão cron' }));
    fireEvent.change(screen.getByRole('textbox', { name: /^Expressão cron/ }), {
      target: { value: '0 8 * *' },
    });
    fireEvent.click(screen.getByRole('button', { name: 'Ver próximos disparos' }));
    // The browser sent what was typed; the diagnostic shown is the server's text.
    expect(await screen.findByText(/Expressão cron inválida \(mensagem do servidor falso\)\./)).toBeTruthy();
    expect(screen.getByText('A regra de recorrência foi recusada.')).toBeTruthy();
    expect(lastRequest(core, 'POST', '/schedules/preview')?.body).toMatchObject({
      recurrence: { cron: '0 8 * *' },
    });

    fireEvent.change(screen.getByRole('textbox', { name: /^Expressão cron/ }), {
      target: { value: '0 8 * * 1-5' },
    });
    fireEvent.click(screen.getByRole('button', { name: 'Ver próximos disparos' }));
    const list = await screen.findByRole('list', { name: 'Próximos disparos da regra' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(2);
    expect(
      within(list).getByText(/2026-11-13T08:00-03:00\[America\/Sao_Paulo\] — no seu fuso: 13\/11\/2026/),
    ).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Salvar agenda' }));
    await screen.findByRole('heading', { level: 1, name: 'Agenda fechamento' });
    const created = lastRequest(core, 'POST', '/schedules');
    expect(created?.csrf).toBe(core.csrfToken);
    expect(created?.body).toMatchObject({
      name: 'fechamento',
      flowId: IDS.flowInvoices,
      recurrence: { cron: '0 8 * * 1-5' },
      parameters: {},
      status: 'active',
    });
  });

  it('changes a schedule with the rule in the form fields and If-Match', async () => {
    const core = new FakeCore();
    start(core);
    await login();
    act(() => navigate(`/schedules/${IDS.schedule}/edit`));
    await screen.findByRole('heading', { level: 1, name: 'Alterar a agenda relatorio-diario' });
    const times = screen.getByLabelText(/^Horários do dia/);
    expect((times as HTMLInputElement).value).toBe('08:00');
    fireEvent.change(times, { target: { value: '08:00, 14:30' } });
    fireEvent.click(screen.getByRole('button', { name: 'Salvar agenda' }));
    await screen.findByRole('heading', { level: 1, name: 'Agenda relatorio-diario' });
    const put = lastRequest(core, 'PUT', `/schedules/${IDS.schedule}`);
    expect(put?.ifMatch).toBe('"2"');
    expect(put?.body).toMatchObject({
      flowId: IDS.flowReport,
      recurrence: { daily: { at: ['08:00', '14:30'] } },
      calendarId: IDS.calendar,
      nonBusinessDayPolicy: 'skip',
      missedFireToleranceMs: 600_000,
    });
  });

  it('a reader sees the schedules without their actions, and no calendars or health entry', async () => {
    const core = new FakeCore();
    core.roles = [{ role: 'reader', environment: 'production', folderId: null }];
    start(core);
    await login();
    expect(screen.queryByRole('link', { name: 'Calendários' })).toBeNull();
    expect(screen.queryByRole('link', { name: 'Saúde' })).toBeNull();
    fireEvent.click(screen.getByRole('link', { name: 'Agendas' }));
    await screen.findByRole('grid', { name: 'Agendas do ambiente' });
    expect(screen.queryByRole('link', { name: 'Nova agenda' })).toBeNull();
    act(() => navigate(`/schedules/${IDS.schedule}`));
    await screen.findByRole('heading', { level: 1, name: 'Agenda relatorio-diario' });
    expect(screen.queryByRole('button', { name: 'Pausar' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Excluir' })).toBeNull();
  });
});

describe('calendars', () => {
  it('creates a calendar, replaces its holidays, imports a CSV file and seeds the national holidays', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    fireEvent.click(screen.getByRole('link', { name: 'Calendários' }));
    const table = await screen.findByRole('grid', { name: 'Calendários do ambiente' });
    expect(within(table).getByText('br-nacional')).toBeTruthy();
    expect(within(table).getByText('Segunda, Terça, Quarta, Quinta, Sexta')).toBeTruthy();
    await expectAccessible(view.container);

    fireEvent.click(screen.getByRole('button', { name: 'Novo calendário' }));
    fireEvent.change(await screen.findByLabelText(/^Nome/), { target: { value: 'sao-paulo' } });
    fireEvent.click(screen.getByRole('button', { name: 'Criar calendário' }));
    await screen.findByRole('heading', { level: 1, name: 'Calendário sao-paulo' });
    expect(lastRequest(core, 'POST', '/calendars')?.body).toEqual({
      name: 'sao-paulo',
      businessDays: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'],
    });
    await expectAccessible(view.container);

    fireEvent.click(screen.getByRole('button', { name: 'Editar feriados' }));
    fireEvent.click(screen.getByRole('button', { name: 'Adicionar feriado' }));
    fireEvent.change(screen.getByLabelText(/^Data do feriado 1/), { target: { value: '2026-01-25' } });
    fireEvent.change(screen.getByLabelText(/^Nome do feriado 1/), { target: { value: 'Aniversário de SP' } });
    fireEvent.click(screen.getByRole('button', { name: 'Salvar feriados' }));
    await waitFor(() =>
      expect(
        within(screen.getByRole('grid', { name: 'Feriados do calendário' })).getByText('Aniversário de SP'),
      ).toBeTruthy(),
    );
    const put = core.requests.filter((r) => r.method === 'PUT' && r.path.endsWith('/holidays')).at(-1);
    expect(put?.ifMatch).toBe('"1"');
    expect(put?.body).toEqual({ items: [{ date: '2026-01-25', name: 'Aniversário de SP' }] });

    fireEvent.click(screen.getByRole('button', { name: 'Importar arquivo' }));
    fireEvent.change(await screen.findByLabelText(/^Conteúdo do arquivo/), {
      target: { value: '2026-07-09;Revolução Constitucionalista\n' },
    });
    fireEvent.click(screen.getByRole('button', { name: 'Importar' }));
    expect(await screen.findByText('1 adicionados, 0 renomeados, 1 mantidos.')).toBeTruthy();
    const imported = core.requests.filter((r) => r.path.endsWith('/holidays/import')).at(-1);
    expect(imported?.contentType).toMatch(/^text\/csv/);
    expect(imported?.body).toBe('2026-07-09;Revolução Constitucionalista\n');
    expect(imported?.ifMatch).toBe('"2"');

    fireEvent.click(screen.getByRole('button', { name: 'Fechar' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Feriados nacionais' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Adicionar feriados nacionais' }));
    await waitFor(() => expect(core.requests.some((r) => r.path.endsWith('/seed'))).toBe(true));
    const seed = core.requests.filter((r) => r.path.endsWith('/seed')).at(-1);
    expect(seed?.body).toMatchObject({ optionalDaysOff: false });
    expect(typeof (seed?.body as { fromYear?: unknown }).fromYear).toBe('number');

    fireEvent.click(screen.getByRole('button', { name: 'Fechar' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Novo feriado' }));
    fireEvent.change(await screen.findByLabelText(/^Data/), { target: { value: '2026-11-20' } });
    fireEvent.change(screen.getByLabelText(/^Nome/), { target: { value: 'Consciência Negra' } });
    fireEvent.click(screen.getByRole('button', { name: 'Incluir feriado' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    const added = core.requests.filter((r) => r.method === 'PUT' && r.path.endsWith('/holidays')).at(-1);
    expect((added?.body as { items: unknown[] }).items).toContainEqual({
      date: '2026-11-20',
      name: 'Consciência Negra',
    });
  });

  it('shows the in-use refusal when a calendar used by a schedule is deleted', async () => {
    const core = new FakeCore();
    start(core);
    await login();
    act(() => navigate(`/calendars/${IDS.calendar}`));
    await screen.findByRole('heading', { level: 1, name: 'Calendário br-nacional' });
    expect(screen.getByText('Natal')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Excluir' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Excluir o calendário' }));
    expect(
      await screen.findByText('O calendário é usado por uma agenda e não pode ser excluído.'),
    ).toBeTruthy();
  });

  it('an operator reads calendars without managing them', async () => {
    const core = new FakeCore();
    core.roles = [{ role: 'operator', environment: 'production', folderId: null }];
    start(core);
    await login();
    fireEvent.click(screen.getByRole('link', { name: 'Calendários' }));
    await screen.findByRole('grid', { name: 'Calendários do ambiente' });
    expect(screen.queryByRole('button', { name: 'Novo calendário' })).toBeNull();
    act(() => navigate(`/calendars/${IDS.calendar}`));
    await screen.findByRole('heading', { level: 1, name: 'Calendário br-nacional' });
    expect(screen.queryByRole('button', { name: 'Editar feriados' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Excluir' })).toBeNull();
  });
});

describe('health, metrics and notifications', () => {
  it('shows the health per component and a summary of the metrics', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    fireEvent.click(screen.getByRole('link', { name: 'Saúde' }));
    await screen.findByRole('heading', { level: 1, name: 'Saúde e métricas' });
    expect((await screen.findAllByText('Degradado')).length).toBe(2);
    const agents = screen.getByRole('grid', { name: 'Agentes por ambiente' });
    expect(within(agents).getByText('Produção')).toBeTruthy();
    await expectAccessible(view.container);

    fireEvent.click(screen.getByRole('tab', { name: 'Métricas' }));
    fireEvent.click(screen.getByRole('button', { name: 'Mostrar métricas' }));
    const metrics = await screen.findByRole('grid', { name: 'Amostras das métricas' });
    expect(within(metrics).getByText('automatrpa_queue_runs')).toBeTruthy();
    expect(
      within(metrics).getByText('{environment="production",flow="invoices",state="queued"}'),
    ).toBeTruthy();
    expect(within(metrics).queryByText(/# HELP/)).toBeNull();
  });

  it('shows the health the core answers with 503 when the database is down', async () => {
    const core = new FakeCore();
    core.health = { ...core.health, status: 'down', database: { status: 'down' } };
    start(core);
    await login();
    act(() => navigate('/health'));
    await screen.findByRole('heading', { level: 1, name: 'Saúde e métricas' });
    expect((await screen.findAllByText('Fora do ar')).length).toBe(2);
  });

  it('edits who is told about a flow and saves the whole list', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    act(() => navigate('/flows'));
    fireEvent.click(await screen.findByRole('link', { name: 'Notificações de invoices' }));
    await screen.findByRole('heading', { level: 2, name: 'Notificações de invoices' });
    const table = screen.getByRole('grid', { name: 'Quem recebe e-mail sobre o fluxo' });
    expect(within(table).getByText('Ana Teste')).toBeTruthy();
    await expectAccessible(view.container);

    await choose(/Evento/, 'Execução expirou');
    await choose(/Usuário/, 'Bruno Teste (bruno.teste)');
    fireEvent.click(screen.getByRole('button', { name: 'Adicionar' }));
    fireEvent.click(screen.getByRole('button', { name: 'Salvar notificações' }));
    await waitFor(() =>
      expect(lastRequest(core, 'PUT', `/flows/${IDS.flowInvoices}/notifications`)).toBeTruthy(),
    );
    expect(lastRequest(core, 'PUT', `/flows/${IDS.flowInvoices}/notifications`)?.body).toEqual({
      rules: [
        { event: 'run_failed', userId: IDS.user },
        { event: 'run_expired', userId: IDS.otherUser },
      ],
    });
    expect(await within(table).findByText('Sem endereço: não recebe e-mail')).toBeTruthy();
  });
});

describe('attempt detail', () => {
  it('CA_015_7_the_attempt_detail_lists_the_refused_late_results_with_their_reception_time', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    act(() => navigate(`/runs/${IDS.runDone}/attempts/${IDS.attempt}`));
    const refused = await screen.findByRole('list', { name: 'Resultados recusados' });
    const item = within(refused).getByRole('listitem');
    expect(item.textContent).toMatch(/^Resultado recusado \(obsoleto\), recebido em 12\/11\/2026/);
    expect(item.querySelector('time')?.getAttribute('dateTime')).toBe('2026-11-12T09:00:06Z');
    expect(screen.getByText('agent-01')).toBeTruthy();
    await expectAccessible(view.container);
  });
});
