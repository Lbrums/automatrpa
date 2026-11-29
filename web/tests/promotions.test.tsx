// The promotion screens of mixed mode in jsdom, over the fake core (RF-027, DEC-139): a developer asks to promote
// the active version of a development flow, a failed check lists its problems (CA-027.3), an approver approves
// or rejects with If-Match, the requester withdraws, and while self-approval is on the screen warns and
// recommends turning it off (DEC-53, P-04).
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

function first(core: FakeCore) {
  const request = core.promotions[0];
  if (!request) throw new Error('no promotion request');
  return request;
}

async function openFlows() {
  act(() => navigate('/flows'));
  return screen.findByRole('grid', { name: 'Fluxos visíveis' });
}

describe('promotion', () => {
  it('RF_027_a_developer_asks_to_promote_and_an_approver_is_warned_of_self_approval_before_approving', async () => {
    const core = new FakeCore().mix();
    const { view } = start(core);
    await login();
    expect(screen.getByRole('link', { name: 'Promoções' })).toBeTruthy();

    const flows = await openFlows();
    fireEvent.click(within(flows).getByRole('button', { name: 'Pedir a promoção de hello para a produção' }));

    await screen.findByRole('heading', { level: 1, name: 'Promoções para a produção' });
    expect(lastRequest(core, 'POST', '/promotions')?.body).toEqual({ flowId: IDS.flowDev });
    const table = await screen.findByRole('grid', { name: 'Pedidos de promoção' });
    const row = within(table).getByRole('row', { name: /hello/ });
    expect(within(row).getByText('Pendente')).toBeTruthy();
    expect(within(row).getByText('Você')).toBeTruthy();
    const warning = screen.getByRole('note', { name: 'Autoaprovação ativa' });
    expect(within(warning).getByText('automatrpa promotion self-approval --refuse')).toBeTruthy();
    await expectAccessible(view.container);

    fireEvent.click(within(row).getByRole('button', { name: 'Aprovar' }));
    const dialog = await screen.findByRole('alertdialog');
    expect(within(dialog).getByText(/aprová-la é uma autoaprovação, registrada na auditoria/)).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Aprovar' }));

    await waitFor(() =>
      expect(lastRequest(core, 'POST', `/promotions/${first(core).id}/approve`)).toBeTruthy(),
    );
    expect(lastRequest(core, 'POST', `/promotions/${first(core).id}/approve`)?.ifMatch).toBe('"1"');
    expect(first(core).status).toBe('approved');
    // The default filter shows pending requests: the decided one leaves the list.
    await waitFor(() =>
      expect(
        within(screen.getByRole('grid', { name: 'Pedidos de promoção' })).queryByText('hello'),
      ).toBeNull(),
    );
  });

  it('CA_027_3_a_failed_check_lists_the_missing_libraries_and_credentials', async () => {
    const core = new FakeCore().mix();
    core.promotionProblems = [
      {
        code: 'promotion.library_missing',
        message: 'A biblioteca requests==2.32.3 falta no catálogo (falso).',
        path: 'libraries',
      },
      {
        code: 'promotion.credential_missing',
        message: 'A credencial erp-api falta na produção (falso).',
        path: 'credentials',
      },
    ];
    start(core);
    await login();
    const flows = await openFlows();

    fireEvent.click(within(flows).getByRole('button', { name: 'Pedir a promoção de hello para a produção' }));

    const alert = await screen.findByRole('alert');
    expect(
      within(alert).getByText('A versão não passa nas conferências da produção. Veja os problemas abaixo.'),
    ).toBeTruthy();
    expect(within(alert).getByText(/requests==2.32.3/)).toBeTruthy();
    expect(within(alert).getByText(/erp-api/)).toBeTruthy();
    expect(core.promotions).toHaveLength(0);
  });

  it('the requester withdraws, an approver rejects, and with self-approval off there is no warning', async () => {
    const core = new FakeCore().mix();
    core.selfApprovalAllowed = false;
    start(core);
    await login();
    const flows = await openFlows();
    fireEvent.click(within(flows).getByRole('button', { name: 'Pedir a promoção de hello para a produção' }));
    let table = await screen.findByRole('grid', { name: 'Pedidos de promoção' });
    expect(screen.queryByRole('note', { name: 'Autoaprovação ativa' })).toBeNull();

    fireEvent.click(
      within(within(table).getByRole('row', { name: /hello/ })).getByRole('button', { name: 'Retirar' }),
    );
    await waitFor(() => expect(first(core).status).toBe('withdrawn'));

    // Self-approval refused by the core is said with its catalog message.
    core.promotions.unshift({
      ...first(core),
      id: '0190a000-0000-7000-8000-000000099999',
      status: 'pending',
      version: 1,
    });
    act(() => navigate('/runs'));
    act(() => navigate('/promotions'));
    table = await screen.findByRole('grid', { name: 'Pedidos de promoção' });
    const row = await within(table).findByRole('row', { name: /hello/ });
    fireEvent.click(within(row).getByRole('button', { name: 'Aprovar' }));
    fireEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Aprovar' }));
    expect(
      await screen.findByText(
        'A autoaprovação está desativada: outra pessoa com o papel de aprovador precisa aprovar.',
      ),
    ).toBeTruthy();

    fireEvent.click(within(row).getByRole('button', { name: 'Rejeitar' }));
    await waitFor(() => expect(first(core).status).toBe('rejected'));
  });

  it('a production-only installation offers no promotion', async () => {
    const core = new FakeCore();
    start(core);
    await login();
    expect(screen.queryByRole('link', { name: 'Promoções' })).toBeNull();
    const flows = await openFlows();
    expect(within(flows).queryByRole('button', { name: /Pedir a promoção/ })).toBeNull();
  });
});
