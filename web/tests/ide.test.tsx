// The web IDE over the fake core (RF-025): a flow written, validated, saved and run in the browser alone
// (CA-025.1), the diagnostics shown being the core's (CA-025.2), a step run alone with given inputs (CA-025.4,
// on the interface side) and the run's screenshot shown in the IDE (CA-025.5).
import { EditorView } from '@codemirror/view';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { navigate } from '../src/app/router';
import { FakeCore, IDS, UNKNOWN_STEP_TYPE } from './fakeCore';
import { expectAccessible, login, start } from './harness';

beforeEach(() => {
  window.history.replaceState(null, '', '/runs');
});
afterEach(() => {
  window.history.replaceState(null, '', '/');
});

/** The CodeMirror view of the editor named `name`, to type in it as a person would. */
async function editor(name: string): Promise<EditorView> {
  const content = await screen.findByRole('textbox', { name }, { timeout: 5_000 });
  const view = EditorView.findFromDOM(content);
  if (!view) throw new Error(`no editor ${name}`);
  return view;
}

function type(view: EditorView, text: string) {
  act(() => {
    view.dispatch({ changes: { from: 0, to: view.state.doc.length, insert: text } });
  });
}

const VALID_FLOW =
  'schema: automatrpa/flow/v1\nid: hello\nsteps:\n  - id: greet\n    uses: custom.new_step@1.0.0\n';

describe('web IDE over the fake core', () => {
  it('CA_025_2_the_diagnostics_shown_are_the_core_answers_as_the_text_changes', async () => {
    const core = new FakeCore().develop();
    const { view: page } = start(core);
    await login();
    act(() => navigate(`/ide/flows/${IDS.flowDev}`));
    const view = await editor('Definição do fluxo hello');
    expect(view.state.doc.toString()).toContain(UNKNOWN_STEP_TYPE);

    const list = await screen.findByRole('list', { name: 'Diagnósticos' }, { timeout: 5_000 });
    // The message is the server's, word for word, at the line and column it gave (CA-025.2).
    expect(
      within(list).getByText(/Tipo de etapa desconhecido \(mensagem do servidor falso\)\./),
    ).toBeTruthy();
    expect(within(list).getByText(/Linha 5, coluna 11/)).toBeTruthy();
    const validations = () => core.requests.filter((r) => r.path === '/api/v1/flows/validate');
    expect(validations()).toHaveLength(1);
    expect((validations()[0]?.body as { environment: string }).environment).toBe('development');
    await waitFor(() => expect(page.container.querySelector('.cm-lint-marker-error')).not.toBeNull());

    type(view, VALID_FLOW);
    expect(
      await screen.findByText('Nenhum problema encontrado.', undefined, { timeout: 5_000 }),
    ).toBeTruthy();
    expect(validations()).toHaveLength(2);
    expect((validations()[1]?.body as { content: string }).content).toBe(VALID_FLOW);
    await waitFor(() => expect(page.container.querySelector('.cm-lint-marker-error')).toBeNull());
    await expectAccessible(page.container);
  });

  it('CA_025_1_a_flow_is_created_saved_and_run_in_the_browser_alone', async () => {
    const core = new FakeCore().develop();
    start(core);
    await login();
    fireEvent.click(screen.getByRole('link', { name: 'IDE' }));
    await screen.findByRole('heading', { level: 1, name: 'Novo fluxo' });
    const view = await editor('Definição do novo fluxo');
    type(view, VALID_FLOW.replace('id: hello', 'id: invoices_dev'));

    fireEvent.click(screen.getByRole('button', { name: /Pasta/ }));
    fireEvent.click(await screen.findByRole('option', { name: 'equipe-dev' }));
    fireEvent.click(screen.getByRole('button', { name: 'Criar o fluxo' }));
    await screen.findByRole('heading', { level: 1, name: 'Editar o fluxo invoices_dev' }, { timeout: 5_000 });
    const created = core.requests.find((r) => r.method === 'POST' && r.path === '/api/v1/flows');
    expect(created?.body).toMatchObject({ environment: 'development', folderId: IDS.devFolder });
    expect(screen.getByText('Versão 1 salva.')).toBeTruthy();

    const edited = await editor('Definição do fluxo invoices_dev');
    type(edited, `${edited.state.doc.toString()}# segunda versão\n`);
    expect(screen.getByText('Há alterações não salvas desde a versão 1.')).toBeTruthy();
    fireEvent.change(screen.getByLabelText('Descrição da versão'), { target: { value: 'comentário' } });
    fireEvent.click(screen.getByRole('button', { name: 'Salvar nova versão' }));
    expect(await screen.findByText('Versão 2 salva.')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Executar o fluxo' }));
    await screen.findByRole('heading', { level: 2, name: 'Última execução iniciada aqui' });
    const run = core.requests.find((r) => r.method === 'POST' && r.path === '/api/v1/runs');
    expect(run?.body).toMatchObject({ version: 2, parameters: {} });
    // Every write of the IDE went to the API with the session's CSRF token: nothing ran in the browser.
    const writes = core.requests.filter((r) => r.method !== 'GET' && r.path !== '/api/v1/session');
    expect(writes.every((r) => r.csrf === core.csrfToken)).toBe(true);
  });

  it('CA_025_5_the_screenshot_of_a_step_run_alone_is_shown_in_the_ide', async () => {
    const core = new FakeCore().develop();
    const { view: page } = start(core);
    await login();
    act(() => navigate(`/ide/flows/${IDS.flowDev}`));
    await editor('Definição do fluxo hello');
    fireEvent.change(screen.getByLabelText('Etapa a executar sozinha (id)'), { target: { value: 'greet' } });
    fireEvent.change(screen.getByLabelText('Entradas (objeto JSON)'), {
      target: { value: '{"name": "Ana"}' },
    });
    fireEvent.click(screen.getByRole('button', { name: 'Executar só esta etapa' }));

    const shot = await screen.findByRole('img', { name: 'Captura de tela tela.png' }, { timeout: 5_000 });
    expect(shot.getAttribute('src')).toMatch(/^\/api\/v1\/artifacts\/[0-9a-f-]+\/content$/);
    expect(screen.getByText('Somente a etapa greet')).toBeTruthy();
    const step = core.requests.find((r) => r.path === '/api/v1/step-executions');
    expect(step?.body).toEqual({
      flow: { id: IDS.flowDev },
      version: 1,
      step: 'greet',
      inputs: { name: 'Ana' },
    });
    await expectAccessible(page.container);
  });

  it('reuses the inputs of an earlier step run and refuses text that is not an object', async () => {
    const core = new FakeCore().develop();
    start(core);
    await login();
    act(() => navigate(`/ide/flows/${IDS.flowDev}`));
    await editor('Definição do fluxo hello');
    fireEvent.change(screen.getByLabelText('Etapa a executar sozinha (id)'), { target: { value: 'greet' } });
    fireEvent.change(screen.getByLabelText('Entradas (objeto JSON)'), { target: { value: '[1]' } });
    fireEvent.click(screen.getByRole('button', { name: 'Executar só esta etapa' }));
    expect((await screen.findByRole('alert')).textContent).toBe('O texto precisa ser um objeto JSON.');
    expect(core.requests.some((r) => r.path === '/api/v1/step-executions')).toBe(false);

    fireEvent.click(screen.getByRole('radio', { name: 'Reusar as entradas de uma execução anterior' }));
    fireEvent.change(screen.getByLabelText(/Id da execução de etapa anterior/), {
      target: { value: IDS.step },
    });
    fireEvent.click(screen.getByRole('button', { name: 'Executar só esta etapa' }));
    await screen.findByText('Somente a etapa greet', undefined, { timeout: 5_000 });
    const step = core.requests.find((r) => r.path === '/api/v1/step-executions');
    expect(step?.body).toEqual({
      flow: { id: IDS.flowDev },
      version: 1,
      step: 'greet',
      fromStepRun: IDS.step,
    });
  });

  it('checks a step type with the core and publishes its files as a ZIP', async () => {
    const core = new FakeCore().develop();
    start(core);
    await login();
    act(() => navigate('/ide/step-types/new'));
    const manifest = await editor('Manifesto do tipo de etapa (manifest.json)');
    await editor('Código da etapa (main.py)');
    type(manifest, '{"name": "outro.nome"}');
    fireEvent.click(screen.getByRole('button', { name: 'Validar o manifesto' }));
    expect(await screen.findByText(/Nome fora do padrão \(mensagem do servidor falso\)\./)).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Publicar no desenvolvimento' }));
    expect(await screen.findByText('custom.new_step 1.0.0 publicado.')).toBeTruthy();
    const sent = core.requests.find((r) => r.method === 'POST' && r.path === '/api/v1/step-types');
    expect(sent?.contentType).toBe('application/zip');
    expect(sent?.search).toBe('environment=development');
    expect(String(sent?.body)).toContain('manifest.json');
    expect(String(sent?.body)).toContain('main.py');
  });

  it('offers the IDE only to a developer and only for development flows', async () => {
    const core = new FakeCore();
    start(core);
    await login();
    expect(screen.queryByRole('link', { name: 'IDE' })).toBeNull();
    act(() => navigate('/flows'));
    await screen.findByRole('grid');
    expect(screen.queryByRole('link', { name: /na IDE/ })).toBeNull();
  });

  it('links a development flow to the IDE for a developer', async () => {
    const core = new FakeCore().develop();
    start(core);
    await login();
    act(() => navigate('/flows'));
    const edit = await screen.findByRole('link', { name: 'Editar o fluxo hello na IDE' });
    expect(edit.getAttribute('href')).toBe(`/ide/flows/${IDS.flowDev}`);
  });
});
