// API client: CSRF header on every method that changes data (api-specification 2.3, Q-AP.12), the
// background marker of ADR-009, errors by stable code (2.5) and the 401 handler.
import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { describe, expect, it, vi } from 'vitest';
import { refetchInBackground } from './background';
import { ApiError, createApiClient, CsrfStore, streamUrl, unwrap } from './client';
import { createQueryClient } from '../app/App';
import { fetchLogPage, flowsQuery, runQuery } from './queries';

const RUN = '0190a000-0000-7000-8000-000000000001';

function recordingFetch(status = 200, body: unknown = {}) {
  const requests: Request[] = [];
  const fetch = vi.fn(async (request: Request) => {
    requests.push(request);
    return new Response(status === 204 ? null : JSON.stringify(body), {
      status,
      headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
    });
  });
  return { fetch, requests };
}

function client(fetch: (r: Request) => Promise<Response>, token?: string, onUnauthorized?: () => void) {
  const csrf = new CsrfStore();
  csrf.set(token);
  return createApiClient({
    csrf,
    fetch,
    origin: 'https://core.example.test',
    ...(onUnauthorized ? { onUnauthorized } : {}),
  });
}

describe('CSRF header', () => {
  it('is sent on POST and DELETE with the token of GET /session', async () => {
    const { fetch, requests } = recordingFetch(202, {});
    const api = client(fetch, 'csrf-fake-token');
    await api.POST('/runs/{runId}/cancel', { params: { path: { runId: RUN } } });
    await api.DELETE('/session');
    expect(requests.map((r) => r.method)).toEqual(['POST', 'DELETE']);
    for (const r of requests) expect(r.headers.get('X-CSRF-Token')).toBe('csrf-fake-token');
  });

  it('is sent on PUT', async () => {
    const { fetch, requests } = recordingFetch(200, {});
    const api = client(fetch, 'csrf-fake-token');
    await api.PUT('/secrets/{secretId}/value', {
      params: { path: { secretId: RUN }, header: { 'If-Match': '3' } },
      body: {},
    });
    expect(requests[0]?.headers.get('X-CSRF-Token')).toBe('csrf-fake-token');
  });

  it('is never sent on GET', async () => {
    const { fetch, requests } = recordingFetch(200, { items: [], page: { limit: 50 } });
    const api = client(fetch, 'csrf-fake-token');
    await api.GET('/flows');
    expect(requests[0]?.headers.has('X-CSRF-Token')).toBe(false);
  });

  it('is absent before a session exists (the login itself)', async () => {
    const { fetch, requests } = recordingFetch(200, {});
    const api = client(fetch, undefined);
    await api.POST('/session', { body: { username: 'ana', password: 'fake-password' } });
    expect(requests[0]?.headers.has('X-CSRF-Token')).toBe(false);
  });

  it('sends only same-origin credentials to /api/v1', async () => {
    const { fetch, requests } = recordingFetch(200, { items: [], page: { limit: 50 } });
    await client(fetch).GET('/flows');
    expect(requests[0]?.url).toBe('https://core.example.test/api/v1/flows');
    expect(requests[0]?.credentials).toBe('same-origin');
  });
});

describe('background refetch', () => {
  it('marks refetches caused by notices with X-Arp-Background, not the first read', async () => {
    const { fetch, requests } = recordingFetch(200, { id: RUN, version: 1 });
    const api = client(fetch);
    const queryClient = new QueryClient();
    // An observer makes the query active, as a mounted screen does.
    const observer = new QueryObserver(queryClient, runQuery(api, RUN));
    const stop = observer.subscribe(() => undefined);
    await vi.waitFor(() => expect(requests).toHaveLength(1));
    expect(requests[0]?.headers.has('X-Arp-Background')).toBe(false);
    await refetchInBackground(queryClient, [['run']]);
    expect(requests).toHaveLength(2);
    expect(requests[1]?.headers.get('X-Arp-Background')).toBe('1');
    // A refetch the user asks for is not a background one.
    await observer.refetch();
    expect(requests[2]?.headers.has('X-Arp-Background')).toBe(false);
    stop();
  });

  it('keeps X-Arp-Background on every retry of a background refetch', async () => {
    const requests: Request[] = [];
    let calls = 0;
    const fetch = vi.fn(async (request: Request) => {
      requests.push(request);
      calls += 1;
      // The first read works; the background refetch fails twice (an outage), then works.
      const ok = calls === 1 || calls === 4;
      return new Response(JSON.stringify(ok ? { id: RUN, version: calls } : { status: 503, code: 'x' }), {
        status: ok ? 200 : 503,
        headers: { 'Content-Type': ok ? 'application/json' : 'application/problem+json' },
      });
    });
    const api = client(fetch);
    const queryClient = createQueryClient();
    queryClient.setDefaultOptions({ queries: { ...queryClient.getDefaultOptions().queries, retryDelay: 0 } });
    const observer = new QueryObserver(queryClient, runQuery(api, RUN));
    const stop = observer.subscribe(() => undefined);
    await vi.waitFor(() => expect(requests).toHaveLength(1));
    await refetchInBackground(queryClient, [['run']]);
    expect(requests).toHaveLength(4);
    expect(requests.slice(1).map((r) => r.headers.get('X-Arp-Background'))).toEqual(['1', '1', '1']);
    expect(observer.getCurrentResult().data).toMatchObject({ version: 4 });
    stop();
  });

  it('never refetches by itself on reconnect or focus, which would go out unmarked', () => {
    const defaults = createQueryClient().getDefaultOptions().queries;
    expect(defaults?.refetchOnReconnect).toBe(false);
    expect(defaults?.refetchOnWindowFocus).toBe(false);
  });

  it('does not send X-Arp-Background on routes whose OpenAPI does not declare it', async () => {
    const { fetch, requests } = recordingFetch(200, { items: [], page: { limit: 50 }, position: 0 });
    const api = client(fetch);
    const queryClient = new QueryClient();
    const observer = new QueryObserver(queryClient, flowsQuery(api, {}));
    const stop = observer.subscribe(() => undefined);
    await vi.waitFor(() => expect(requests).toHaveLength(1));
    await refetchInBackground(queryClient, [['flows']]);
    await fetchLogPage(api, RUN, { after: 0 });
    expect(requests.map((r) => r.headers.has('X-Arp-Background'))).toEqual([false, false, false]);
    stop();
  });
});

describe('log pages', () => {
  it('drops lines that do not match the LogLine contract and keeps paging by the raw page size', async () => {
    const good = { seq: 1, at: '2026-11-12T10:00:00Z', level: 'info', source: 'stdout', message: 'ok' };
    const items = [good, { ...good, seq: 2, level: 'fatal' }, { seq: 3, message: '<b>x</b>' }, 'text'];
    const { fetch } = recordingFetch(200, { items, position: 3 });
    const page = await fetchLogPage(client(fetch), RUN, { after: 0 });
    expect(page.items).toEqual([good]);
    expect(page.position).toBe(3);
    expect(page.full).toBe(false);
  });
});

describe('errors', () => {
  it('turns a problem+json answer into an ApiError with its code and correlation id', async () => {
    const { fetch } = recordingFetch(409, {
      type: 'about:blank',
      title: 'Conflict',
      status: 409,
      code: 'run.not_cancellable',
      correlationId: 'c-1',
    });
    const api = client(fetch, 'csrf-fake-token');
    const outcome = await api.POST('/runs/{runId}/cancel', { params: { path: { runId: RUN } } });
    expect(() => unwrap(outcome)).toThrow(ApiError);
    try {
      unwrap(outcome);
    } catch (err) {
      expect(err).toMatchObject({ status: 409, code: 'run.not_cancellable', correlationId: 'c-1' });
    }
  });

  it('calls the 401 handler for an expired session but not for a refused login', async () => {
    const onUnauthorized = vi.fn();
    const problem = {
      type: 'x',
      title: 'x',
      status: 401,
      code: 'auth.invalid_credentials',
      correlationId: 'c',
    };
    const { fetch } = recordingFetch(401, problem);
    const api = client(fetch, undefined, onUnauthorized);
    await api.POST('/session', { body: { username: 'ana', password: 'wrong-fake' } });
    expect(onUnauthorized).not.toHaveBeenCalled();
    await api.GET('/runs');
    expect(onUnauthorized).toHaveBeenCalledTimes(1);
  });
});

describe('stream URLs', () => {
  it('builds the SSE routes of the specification with encoded parameters', () => {
    expect(streamUrl('/events', {}, { run: RUN, lastEventId: '3-4', environment: undefined })).toBe(
      `/api/v1/events?run=${RUN}&lastEventId=3-4`,
    );
    expect(streamUrl('/attempts/{attemptId}/logs/stream', { attemptId: 'a/b' }, { after: 12 })).toBe(
      '/api/v1/attempts/a%2Fb/logs/stream?after=12',
    );
  });
});
