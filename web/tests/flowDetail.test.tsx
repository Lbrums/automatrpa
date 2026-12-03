// The flow screen over the fake core: what the API tells about a flow, and the drawing of its file, which is
// display only (ADR-008).
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { navigate, paths } from '../src/app/router';
import { diffLines } from '../src/flow/diff';
import { allSteps, readFlow } from '../src/flow/model';
import { FakeCore, IDS } from './fakeCore';
import { expectAccessible, login, start } from './harness';

beforeEach(() => {
  window.history.replaceState(null, '', '/runs');
});
afterEach(() => {
  window.history.replaceState(null, '', '/');
});

const writes = (core: FakeCore, method: string, path: string) =>
  core.requests.filter((r) => r.method === method && r.path === `/api/v1${path}`);

describe('reading a flow file to draw it', () => {
  it('keeps branches, credentials and parameters, and never fails on a broken text', () => {
    const model = readFlow(
      'params:\n  month: { type: string, required: true }\nsteps:\n  - id: a\n    choose:\n      - when: x\n        steps:\n          - id: b\n            uses: custom.b@1.0.0\n            credentials: { auth: portal }\n      - otherwise:\n          - id: c\n            stop: { status: failed }\n',
    );
    expect(model.params).toEqual([
      { name: 'month', type: 'string', required: true, fallback: '', description: '' },
    ]);
    expect(allSteps(model.steps).map((s) => [s.step.id, s.step.kind, s.depth])).toEqual([
      ['a', 'choose', 0],
      ['b', 'step', 1],
      ['c', 'stop', 1],
    ]);
    expect(allSteps(model.steps)[1]?.step.credentials).toEqual([['auth', 'portal']]);
    for (const broken of ['', 'steps: [', 'steps: 3', `${'- '.repeat(200)}x`, '__proto__: { a: 1 }'])
      expect(readFlow(broken).steps).toEqual([]);
  });

  it('lists the lines removed and added between two texts', () => {
    expect(diffLines('a\nb\nc', 'a\nc\nd')).toEqual([
      { kind: 'same', text: 'a' },
      { kind: 'removed', text: 'b' },
      { kind: 'same', text: 'c' },
      { kind: 'added', text: 'd' },
    ]);
  });
});

describe('flow detail', () => {
  it('goes from the list to the overview and through its sections', async () => {
    const core = new FakeCore();
    const { view } = start(core);
    await login();
    act(() => navigate('/flows'));
    fireEvent.click(await screen.findByRole('link', { name: 'Abrir o fluxo invoices' }));
    await screen.findByRole('heading', { level: 1, name: 'invoices' });
    expect(await screen.findByText('each_invoice')).toBeTruthy();
    // A production flow is not edited here (DEC-25).
    expect(screen.queryByRole('link', { name: /Editar o fluxo/ })).toBeNull();
    await expectAccessible(view.container);

    const sections = () => screen.getByRole('navigation', { name: 'Seções do fluxo' });
    fireEvent.click(within(sections()).getByRole('link', { name: 'Etapas' }));
    fireEvent.click(await screen.findByRole('button', { name: 'notify' }));
    const inspector = screen.getByRole('region', { name: 'Propriedades da etapa' });
    expect(within(inspector).getByText('mail_sender')).toBeTruthy();
    await expectAccessible(view.container);

    fireEvent.click(within(sections()).getByRole('link', { name: 'Entradas e saídas' }));
    const inputs = await screen.findByRole('grid', { name: 'Entradas' });
    expect(within(inputs).getByText('month')).toBeTruthy();
    await expectAccessible(view.container);

    fireEvent.click(within(sections()).getByRole('link', { name: 'Execuções' }));
    await screen.findByRole('grid', { name: 'Execuções recentes' });
    fireEvent.click(within(sections()).getByRole('link', { name: 'Agendas' }));
    await screen.findByRole('grid', { name: 'Agendas do ambiente' });
  });

  it('saves the run settings with the ETag it read (RF-008)', async () => {
    const core = new FakeCore();
    start(core);
    await login();
    act(() => navigate(paths.flow(IDS.flowInvoices)));
    const limit = await screen.findByRole('textbox', { name: /^Execuções simultâneas/ });
    fireEvent.change(limit, { target: { value: '2' } });
    fireEvent.click(screen.getByRole('button', { name: 'Salvar regras' }));
    const path = `/flows/${IDS.flowInvoices}/settings`;
    await waitFor(() => expect(writes(core, 'PUT', path)).toHaveLength(1));
    expect(writes(core, 'PUT', path)[0]?.ifMatch).toBe('"0"');
    expect(writes(core, 'PUT', path)[0]?.body).toEqual({
      overlapPolicy: 'queue',
      defaultPriority: 'normal',
      maxConcurrentRuns: 2,
      maxQueueWaitMs: null,
    });
  });

  it('compares a version with the active one and reverts to it (RF-027)', async () => {
    const core = new FakeCore();
    core.roles = [
      { role: 'administrator', environment: 'production', folderId: null },
      { role: 'approver', environment: 'production', folderId: null },
    ];
    const { view } = start(core);
    await login();
    act(() => navigate(paths.flow(IDS.flowInvoices, 'variables')));
    const state = await screen.findByRole('grid', { name: 'Estado do fluxo' });
    expect(await within(state).findByText('4812')).toBeTruthy();

    act(() => navigate(paths.flow(IDS.flowInvoices, 'versions')));
    fireEvent.click(await screen.findByRole('button', { name: 'Comparar a versão 2 com a ativa' }));
    expect(await screen.findByText(/- \s*max_parallel: 2/)).toBeTruthy();
    expect(screen.getByText(/\+ \s*max_parallel: 4/)).toBeTruthy();
    await expectAccessible(view.container);

    fireEvent.click(screen.getByRole('button', { name: 'Voltar para a versão ativa anterior' }));
    await waitFor(() => expect(writes(core, 'POST', `/flows/${IDS.flowInvoices}/revert`)).toHaveLength(1));
    expect(writes(core, 'POST', `/flows/${IDS.flowInvoices}/revert`)[0]?.ifMatch).not.toBeNull();
  });

  it('draws the text being edited beside the editor of a development flow', async () => {
    const core = new FakeCore().develop();
    start(core);
    await login();
    act(() => navigate(paths.ideFlow(IDS.flowDev)));
    await screen.findByRole('textbox', { name: 'Definição do fluxo hello' }, { timeout: 5_000 });
    fireEvent.click(await screen.findByRole('radio', { name: 'Visual' }, { timeout: 5_000 }));
    const inspector = screen.getByRole('region', { name: 'Propriedades da etapa' });
    expect(within(inspector).getByRole('heading', { name: 'greet' })).toBeTruthy();
  });
});
