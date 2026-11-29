// The application over the fake core in jsdom, shared by the screen tests.
import { fireEvent, render, screen } from '@testing-library/react';
import axe from 'axe-core';
import { expect } from 'vitest';
import { ActivityStore, createApiClient, CsrfStore } from '../src/api/client';
import { App, createQueryClient } from '../src/app/App';
import { FakeEventSources } from './fakeEventSource';
import { FAKE_USER, type FakeCore, fakeFetch } from './fakeCore';

export function start(core: FakeCore) {
  const sources = new FakeEventSources();
  const csrf = new CsrfStore();
  let onUnauthorized: () => void = () => undefined;
  const activity = new ActivityStore();
  const client = createApiClient({
    csrf,
    activity,
    fetch: fakeFetch(core),
    onUnauthorized: () => onUnauthorized(),
  });
  const queryClient = createQueryClient();
  const view = render(
    <App
      client={client}
      csrf={csrf}
      activity={activity}
      queryClient={queryClient}
      createEventSource={sources.factory}
      bindUnauthorized={(h) => {
        onUnauthorized = h;
      }}
    />,
  );
  return { sources, view, queryClient, client };
}

export async function login() {
  fireEvent.change(await screen.findByLabelText(/Usuário/), { target: { value: FAKE_USER.username } });
  fireEvent.change(screen.getByLabelText(/Senha/), { target: { value: FAKE_USER.password } });
  fireEvent.click(screen.getByRole('button', { name: 'Entrar' }));
  await screen.findByRole('heading', { level: 1, name: 'Execuções' });
}

export async function expectAccessible(container: HTMLElement) {
  const result = await axe.run(container, {
    // jsdom has no layout: contrast is checked in the browser tests.
    rules: { 'color-contrast': { enabled: false } },
  });
  const serious = result.violations.filter((v) => v.impact === 'critical' || v.impact === 'serious');
  expect(serious.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`)).toEqual([]);
}
