// The screens end to end in jsdom, over the fake core: login with the cookie session and CSRF, the lists,
// the run detail, live state from GET /events (CA-015.1 on the interface side), the degraded mode, attempt
// logs as text (T-09) and the automatic accessibility check (CA-016.5).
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

describe('web interface over the fake core', () => {
  it('refuses wrong credentials with the catalog message, then logs in', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await screen.findByRole('heading', { name: 'Entrar' });
    await expectAccessible(view.container);
    fireEvent.change(screen.getByLabelText(/Usuário/), { target: { value: 'ana.teste' } });
    fireEvent.change(screen.getByLabelText(/Senha/), { target: { value: 'errada-falsa' } });
    fireEvent.click(screen.getByRole('button', { name: 'Entrar' }));
    expect((await screen.findByRole('alert')).textContent).toBe('Usuário ou senha incorretos.');
    await login();
    expect(core.loggedIn).toBe(true);
  });

  it('CA_015_1_a_run_state_notice_updates_the_runs_list_with_a_background_refetch', async () => {
    const core = new FakeCore();
    const { sources, view } = start(core);
    await login();
    const table = await screen.findByRole('grid', { name: 'Histórico e fila de execuções' });
    expect(within(table).getByText('Na fila')).toBeTruthy();
    expect(within(table).getByText('Posição 1: aguardando uma vaga de agente')).toBeTruthy();
    await expectAccessible(view.container);

    await waitFor(() => expect(sources.all.length).toBe(1));
    expect(sources.lastParams().get('lastEventId')).toBe(core.position());
    act(() => sources.last.open());
    expect(screen.getByRole('status', { name: '' }).textContent).toBe('Atualização em tempo real');

    const event = core.transition(IDS.runQueued, 'running');
    act(() => sources.last.emit(event.type, event.data, event.id));
    await waitFor(() => expect(within(table).getByText('Em execução')).toBeTruthy(), { timeout: 5_000 });
    const refetch = core.requests.filter((r) => r.path === '/api/v1/runs').at(-1);
    expect(refetch?.background).toBe('1');
    // The first read of the screen is a foreground request (it renews the session).
    expect(core.requests.find((r) => r.path === '/api/v1/runs')?.background).toBeNull();
  });

  it('reloads the screen on reset and polls every 3 s when the stream keeps failing', async () => {
    const core = new FakeCore();
    const { sources } = start(core);
    await login();
    await waitFor(() => expect(sources.all.length).toBe(1));
    const reads = () => core.requests.filter((r) => r.path === '/api/v1/runs').length;

    const before = reads();
    const reset = core.restart();
    act(() => sources.last.emit(reset.type, reset.data, reset.id));
    await waitFor(() => expect(reads()).toBe(before + 1));

    // Three failures: degraded mode, shown on screen.
    for (let i = 0; i < 3; i++) {
      act(() => sources.last.fail(false));
    }
    expect(await screen.findByText('Atualização reduzida: consultando a cada 3 segundos')).toBeTruthy();
    core.transition(IDS.runQueued, 'running');
    const table = screen.getByRole('grid', { name: 'Histórico e fila de execuções' });
    await waitFor(() => expect(within(table).getByText('Em execução')).toBeTruthy(), { timeout: 5_000 });
  });

  it('CA_015_2_a_queued_run_shows_its_position_and_the_reason_it_waits', async () => {
    const core = new FakeCore();
    start(core);
    await login();
    const table = await screen.findByRole('grid', { name: 'Histórico e fila de execuções' });
    expect(within(table).getByText('Posição 1: aguardando uma vaga de agente')).toBeTruthy();
    act(() => navigate(`/runs/${IDS.runQueued}`));
    await screen.findByRole('heading', { level: 1, name: 'Execução de invoices' });
    expect(screen.getByText('Posição 1: aguardando uma vaga de agente')).toBeTruthy();
  });

  it('keeps the last data during a core outage and recovers by itself when the core is back', async () => {
    const core = new FakeCore();
    const { sources } = start(core);
    await login();
    const table = await screen.findByRole('grid', { name: 'Histórico e fila de execuções' });
    await waitFor(() => expect(sources.all.length).toBe(1));
    act(() => sources.last.open());

    // The core goes down: every route answers 503 and the stream fails until the layer polls.
    core.down = true;
    for (let i = 0; i < 3; i++) act(() => sources.last.fail(false));
    expect(await screen.findByText('Atualização reduzida: consultando a cada 3 segundos')).toBeTruthy();
    expect(
      await screen.findByText(
        /Não foi possível atualizar agora; mostrando os últimos dados lidos\./,
        undefined,
        {
          timeout: 8_000,
        },
      ),
    ).toBeTruthy();
    // The cached list stays on screen: no blocking error view.
    expect(within(table).getByText('Na fila')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Tentar novamente' })).toBeNull();

    // The core is back, with a change made meanwhile: the polling shows it and clears the notice.
    core.down = false;
    core.transition(IDS.runQueued, 'running');
    await waitFor(() => expect(within(table).getByText('Em execução')).toBeTruthy(), { timeout: 8_000 });
    await waitFor(() => expect(screen.queryByText(/Não foi possível atualizar agora/)).toBeNull());
  }, 20_000);

  it('reads the run again when the stream opens, so a change before the position is not missed', async () => {
    const core = new FakeCore();
    const { sources } = start(core);
    await login();
    act(() => navigate(`/runs/${IDS.runQueued}`));
    await screen.findByRole('heading', { level: 1, name: 'Execução de invoices' });
    await waitFor(() => expect(sources.all.some((s) => s.url.includes(`run=${IDS.runQueued}`))).toBe(true));
    const reads = () => core.requests.filter((r) => r.path === `/api/v1/runs/${IDS.runQueued}`);
    const before = reads().length;
    // A change committed after the run was read but before the step-runs position: no notice will come.
    core.transition(IDS.runQueued, 'running');
    act(() => sources.last.open());
    await waitFor(() => expect(reads().length).toBe(before + 1));
    expect(reads().at(-1)?.background).toBe('1');
    expect(await screen.findByText('Em execução')).toBeTruthy();
  });

  it('CA_015_7_a_refused_late_result_shows_in_the_attempt_with_its_reception_time', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    act(() => navigate(`/runs/${IDS.runDone}`));
    await screen.findByRole('heading', { level: 1, name: 'Execução de daily_report' });
    expect(await screen.findByText('build_report')).toBeTruthy();
    const refused = screen.getByText(/Resultado recusado \(obsoleto\) recebido em/);
    // The reception time is shown, formatted in the user's time zone with the zone indicated.
    expect(refused.textContent).toMatch(/12\/11\/2026/);
    expect(screen.getByRole('link', { name: 'Logs da tentativa 1 de build_report' })).toBeTruthy();
    await expectAccessible(view.container);
  });

  it('CA_013_3_the_failure_screenshot_is_shown_with_the_run_and_other_files_only_as_downloads', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    act(() => navigate(`/runs/${IDS.runDone}`));
    await screen.findByRole('heading', { level: 2, name: 'Arquivos da execução' });
    // The step's name is text, never markup (T-09).
    const shot = await screen.findByRole('img', { name: 'Captura de tela <b>falha</b>.png' });
    expect(shot.getAttribute('src')).toBe('/api/v1/artifacts/0190a000-0000-7000-8000-000000000d01/content');
    expect(view.container.querySelector('b')).toBeNull();
    // The trace is a download only: no image, no inline rendering.
    const trace = screen.getByRole('link', { name: 'Baixar trace.zip' });
    expect(trace.getAttribute('href')).toBe('/api/v1/artifacts/0190a000-0000-7000-8000-000000000d02/content');
    expect(trace.hasAttribute('download')).toBe(true);
    expect(screen.getAllByRole('img')).toHaveLength(1);
    await expectAccessible(view.container);
  });

  it('CA_013_3_a_user_without_data_view_sees_the_run_but_not_its_files', async () => {
    const core = new FakeCore();
    start(core);
    await login();
    act(() => navigate(`/runs/${IDS.runQueued}`));
    expect(await screen.findByText('Você não tem permissão para ver os dados desta execução.')).toBeTruthy();
    expect(screen.queryByRole('img')).toBeNull();
  });

  it('T_09_attempt_logs_are_text_and_an_ended_attempt_is_not_followed', async () => {
    const core = new FakeCore();
    const { sources, view } = start(core);
    await login();
    act(() => navigate(`/runs/${IDS.runDone}/attempts/${IDS.attempt}`));
    const list = await screen.findByRole('list', { name: 'Linhas de log' });
    expect(view.container.querySelector('img')).toBeNull();
    expect(within(list).getByText('<img src=x onerror="window.__pwned=1"> não é HTML')).toBeTruthy();
    expect(screen.getByText('A tentativa terminou; o log está completo.')).toBeTruthy();
    expect(sources.all.some((s) => s.url.includes('/logs/stream'))).toBe(false);
    await expectAccessible(view.container);
  });

  it('offers the rest of a long ended log instead of calling it complete', async () => {
    const core = new FakeCore();
    // 10 100 stored lines: more than the 50 pages of 200 read when the screen opens.
    for (let i = 0; i < 10_098; i++) core.addLog(IDS.attempt, `linha ${i + 3}`);
    const { sources } = start(core);
    await login();
    act(() => navigate(`/runs/${IDS.runDone}/attempts/${IDS.attempt}`));
    await screen.findByRole('list', { name: 'Linhas de log' }, { timeout: 15_000 });
    expect(screen.queryByText('A tentativa terminou; o log está completo.')).toBeNull();
    expect(screen.getByText(/há mais linhas guardadas/)).toBeTruthy();
    const list = screen.getByRole('list', { name: 'Linhas de log' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(10_000);
    fireEvent.click(screen.getByRole('button', { name: 'Carregar mais linhas' }));
    expect(await screen.findByText('linha 10100', undefined, { timeout: 10_000 })).toBeTruthy();
    expect(screen.getByText('A tentativa terminou; o log está completo.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Carregar mais linhas' })).toBeNull();
    expect(sources.all.some((s) => s.url.includes('/logs/stream'))).toBe(false);
  }, 60_000);

  it('never calls the log complete when the state of the attempt is unknown', async () => {
    const core = new FakeCore();
    // The step runs do not list the attempt (for example, read before it existed).
    core.steps.set(IDS.runDone, []);
    const { sources } = start(core);
    await login();
    act(() => navigate(`/runs/${IDS.runDone}/attempts/${IDS.attempt}`));
    await screen.findByRole('list', { name: 'Linhas de log' });
    expect(screen.getByText(/Não foi possível saber o estado desta tentativa/)).toBeTruthy();
    expect(screen.queryByText('A tentativa terminou; o log está completo.')).toBeNull();
    expect(sources.all.some((s) => s.url.includes('/logs/stream'))).toBe(false);
  });

  it('follows a running attempt from the position of the snapshot', async () => {
    const core = new FakeCore();
    const step = core.steps.get(IDS.runDone)?.[0];
    if (step?.attempts?.[0]) step.attempts[0].state = 'running';
    const { sources } = start(core);
    await login();
    act(() => navigate(`/runs/${IDS.runDone}/attempts/${IDS.attempt}`));
    await screen.findByRole('list', { name: 'Linhas de log' });
    await waitFor(() => expect(sources.all.some((s) => s.url.includes('/logs/stream'))).toBe(true));
    const stream = sources.all.find((s) => s.url.includes('/logs/stream'));
    expect(new URL(stream?.url ?? '', 'http://localhost').searchParams.get('after')).toBe('2');
    act(() => stream?.open());
    const added = core.addLog(IDS.attempt, 'linha nova ao vivo');
    act(() => stream?.emit(added.type, added.data, added.id));
    expect(await screen.findByText('linha nova ao vivo')).toBeTruthy();
    act(() => stream?.emit('end', '{}'));
    expect(await screen.findByText('A tentativa terminou; o log está completo.')).toBeTruthy();
  });

  it('lists flows and logs out with the CSRF token of the session', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    act(() => navigate('/flows'));
    const table = await screen.findByRole('grid', { name: 'Fluxos visíveis' });
    expect(within(table).getByText('invoices')).toBeTruthy();
    // A description with markup is text.
    expect(within(table).getByText('Conciliação de faturas <b>falsa</b>')).toBeTruthy();
    await expectAccessible(view.container);

    fireEvent.click(screen.getByRole('button', { name: 'Sair' }));
    await screen.findByRole('heading', { name: 'Entrar' });
    expect(screen.getByText('Você saiu.')).toBeTruthy();
    const logout = core.requests.find((r) => r.method === 'DELETE' && r.path === '/api/v1/session');
    expect(logout?.csrf).toBe(core.csrfToken);
    expect(core.loggedIn).toBe(false);
  });

  it('goes back to the login when the session expires on the server', async () => {
    const core = new FakeCore();
    const { sources } = start(core);
    await login();
    await waitFor(() => expect(sources.all.length).toBe(1));
    core.expireSession();
    act(() => sources.last.emit('session-expired', '{}', '7-99'));
    expect(await screen.findByText('Sua sessão expirou. Entre novamente.')).toBeTruthy();
  });

  it('RNF_013_warns_before_the_idle_session_ends_and_extends_it_with_one_action', async () => {
    // WCAG 2.2.1 (DEC-158): an idle time of 3 s warns 1.5 s ahead; Continuar conectado renews it on the core.
    const core = new FakeCore();
    core.idleTimeoutMs = 3000;
    start(core);
    await login();
    const warning = await screen.findByRole('alertdialog', {}, { timeout: 3000 });
    expect(within(warning).getByText('Sua sessão vai expirar')).toBeTruthy();
    const before = core.requests.filter((r) => r.path === '/api/v1/session' && r.method === 'GET').length;
    fireEvent.click(within(warning).getByRole('button', { name: 'Continuar conectado' }));
    await waitFor(() => expect(screen.queryByRole('alertdialog')).toBeNull());
    const renewals = core.requests.filter((r) => r.path === '/api/v1/session' && r.method === 'GET');
    expect(renewals.length).toBe(before + 1);
    expect(renewals.at(-1)?.background).toBeNull();
    expect(screen.getByRole('heading', { level: 1, name: 'Execuções' })).toBeTruthy();

    // Left alone, the session ends and the login says why.
    expect(
      await screen.findByText('Sua sessão expirou. Entre novamente.', {}, { timeout: 5000 }),
    ).toBeTruthy();
  }, 15000);
});
