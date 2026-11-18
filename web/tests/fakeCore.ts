// An in-memory stand-in for the core, answering the routes of docs/api/openapi.yaml that the M3 screens use.
// Test code only: the jsdom tests call it through a fetch function, the Playwright tests through an HTTP
// server. All values are obviously fake.
import type { components } from '../src/api/schema.gen';

type S = components['schemas'];

export interface FakeRequest {
  method: string;
  path: string;
  query: URLSearchParams;
  header: (name: string) => string | null;
  cookie: string | undefined;
  body: unknown;
}

export interface FakeResponse {
  status: number;
  body?: unknown;
  headers?: Record<string, string>;
}

export interface FakeEvent {
  type: string;
  id: string;
  data: string;
}

export interface RecordedRequest {
  method: string;
  path: string;
  search: string;
  csrf: string | null;
  background: string | null;
}

export const IDS = {
  user: '0190a000-0000-7000-8000-00000000c001',
  folder: '0190a000-0000-7000-8000-00000000f001',
  flowInvoices: '0190a000-0000-7000-8000-000000000f11',
  flowReport: '0190a000-0000-7000-8000-000000000f12',
  version: '0190a000-0000-7000-8000-000000000e01',
  runQueued: '0190a000-0000-7000-8000-000000000101',
  runDone: '0190a000-0000-7000-8000-000000000102',
  step: '0190a000-0000-7000-8000-000000000b01',
  attempt: '0190a000-0000-7000-8000-000000000a01',
} as const;

export const FAKE_USER = { username: 'ana.teste', password: 'senha-de-teste-falsa' };
export const SESSION_COOKIE = 'arp_test_session';

function problem(status: number, code: string): FakeResponse {
  return {
    status,
    body: { type: `urn:automatrpa:problem:${code}`, title: code, status, code, correlationId: 'corr-fake-1' },
    headers: { 'Content-Type': 'application/problem+json' },
  };
}

export class FakeCore {
  readonly requests: RecordedRequest[] = [];
  readonly csrfToken = 'csrf-fake-token-1';
  private sessionId: string | undefined;
  private epoch = 7;
  private sequence = 40;
  private readonly listeners = new Set<(e: FakeEvent) => void>();
  private readonly logListeners = new Map<string, Set<(e: FakeEvent) => void>>();
  /** When true, GET /events answers 503: the stream cannot be opened (degraded mode). */
  eventsDown = false;
  /** When true, the whole API answers 503 (a core outage or maintenance): the events stream too. */
  down = false;

  readonly flows: S['Flow'][] = [
    {
      id: IDS.flowInvoices,
      key: 'invoices',
      environment: 'production',
      folderId: IDS.folder,
      description: 'Conciliação de faturas <b>falsa</b>',
      activeVersion: {
        id: IDS.version,
        number: 3,
        contentHash: `sha256:${'0'.repeat(64)}`,
        createdAt: '2026-11-01T12:00:00Z',
      },
      version: 1,
    },
    { id: IDS.flowReport, key: 'daily_report', environment: 'production', folderId: IDS.folder, version: 1 },
  ];

  readonly runs: S['Run'][] = [
    {
      id: IDS.runQueued,
      environment: 'production',
      flow: { id: IDS.flowInvoices, key: 'invoices' },
      flowVersion: { id: IDS.version, number: 3 },
      state: 'queued',
      priority: 'normal',
      triggerKind: 'manual',
      triggeredBy: 'ana.teste',
      queue: { position: 1, reason: 'waiting_slot' },
      requestedAt: '2026-11-12T10:00:00Z',
      version: 1,
    },
    {
      id: IDS.runDone,
      environment: 'production',
      flow: { id: IDS.flowReport, key: 'daily_report' },
      flowVersion: { id: IDS.version, number: 1 },
      state: 'succeeded',
      priority: 'normal',
      triggerKind: 'schedule',
      requestedAt: '2026-11-12T09:00:00Z',
      startedAt: '2026-11-12T09:00:01Z',
      finishedAt: '2026-11-12T09:00:05Z',
      version: 4,
    },
  ];

  readonly steps = new Map<string, S['StepRun'][]>([
    [IDS.runQueued, []],
    [
      IDS.runDone,
      [
        {
          id: IDS.step,
          nodeId: 'build_report',
          kind: 'step',
          state: 'succeeded',
          attemptsUsed: 1,
          maxAttempts: 3,
          startedAt: '2026-11-12T09:00:01Z',
          finishedAt: '2026-11-12T09:00:05Z',
          attempts: [
            {
              id: IDS.attempt,
              number: 1,
              state: 'succeeded',
              agent: 'agent-01',
              dispatchedAt: '2026-11-12T09:00:01Z',
              rejectedResults: [{ reason: 'obsolete', receivedAt: '2026-11-12T09:00:06Z' }],
              version: 3,
            },
          ],
          version: 3,
        },
      ],
    ],
  ]);

  readonly logs = new Map<string, S['LogLine'][]>([
    [
      IDS.attempt,
      [
        { seq: 1, at: '2026-11-12T09:00:02Z', level: 'info', source: 'step', message: 'Iniciando relatório' },
        {
          seq: 2,
          at: '2026-11-12T09:00:03Z',
          level: 'warning',
          source: 'stdout',
          message: '<img src=x onerror="window.__pwned=1"> não é HTML',
        },
      ],
    ],
  ]);

  get loggedIn(): boolean {
    return this.sessionId !== undefined;
  }

  position(): string {
    return `${this.epoch}-${this.sequence}`;
  }

  subscribe(listener: (e: FakeEvent) => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  subscribeLogs(attemptId: string, listener: (e: FakeEvent) => void): () => void {
    const set = this.logListeners.get(attemptId) ?? new Set();
    set.add(listener);
    this.logListeners.set(attemptId, set);
    return () => set.delete(listener);
  }

  /** Changes the state of a run as the core would, and publishes the notice after the "commit". */
  transition(runId: string, to: S['RunState']): FakeEvent {
    const run = this.runs.find((r) => r.id === runId);
    if (!run) throw new Error(`no run ${runId}`);
    const from = run.state;
    run.state = to;
    run.version += 1;
    if (to !== 'queued') run.queue = null;
    if (to === 'running') run.startedAt = '2026-11-12T10:00:02Z';
    return this.publish('run.state', {
      type: 'run.state',
      id: run.id,
      flowId: run.flow.id,
      folderId: IDS.folder,
      environment: run.environment,
      from,
      to,
      at: '2026-11-12T10:00:02Z',
      version: run.version,
    });
  }

  /** A core restart: new epoch; clients that resume get `reset`. */
  restart(): FakeEvent {
    this.epoch += 1;
    this.sequence = 0;
    return this.publish('reset', {});
  }

  publish(type: string, payload: unknown): FakeEvent {
    this.sequence += 1;
    const event = { type, id: this.position(), data: JSON.stringify(payload) };
    for (const l of this.listeners) l(event);
    return event;
  }

  addLog(attemptId: string, message: string): FakeEvent {
    const lines = this.logs.get(attemptId) ?? [];
    const line: S['LogLine'] = {
      seq: lines.length + 1,
      at: '2026-11-12T10:00:09Z',
      level: 'info',
      source: 'stdout',
      message,
    };
    lines.push(line);
    this.logs.set(attemptId, lines);
    const event = { type: 'log', id: String(line.seq), data: JSON.stringify(line) };
    for (const l of this.logListeners.get(attemptId) ?? []) l(event);
    return event;
  }

  expireSession(): void {
    this.sessionId = undefined;
  }

  authorized(cookie: string | undefined): boolean {
    return this.sessionId !== undefined && cookie === this.sessionId;
  }

  handle(req: FakeRequest): FakeResponse {
    this.requests.push({
      method: req.method,
      path: req.path,
      search: req.query.toString(),
      csrf: req.header('X-CSRF-Token'),
      background: req.header('X-Arp-Background'),
    });
    const p = req.path.replace(/^\/api\/v1/, '');
    if (this.down) {
      const unavailable = problem(503, 'installation.maintenance');
      return { ...unavailable, headers: { ...unavailable.headers, 'Retry-After': '60' } };
    }
    if (req.method === 'POST' && p === '/session') return this.login(req);
    if (!this.authorized(req.cookie)) return problem(401, 'auth.session_expired');
    const unsafe = !['GET', 'HEAD'].includes(req.method);
    if (unsafe && req.header('X-CSRF-Token') !== this.csrfToken) return problem(403, 'csrf.invalid');

    if (p === '/session' && req.method === 'GET') return { status: 200, body: this.session() };
    if (p === '/session' && req.method === 'DELETE') {
      this.sessionId = undefined;
      return { status: 204 };
    }
    if (p === '/installation') {
      return {
        status: 200,
        body: {
          name: 'fake',
          mode: 'production',
          environments: ['production'],
          apiVersion: 'v1',
          productVersion: '0.1.0',
        } satisfies S['Installation'],
      };
    }
    if (p === '/flows') {
      const q = req.query.get('q') ?? '';
      const items = this.flows.filter((f) => f.key.includes(q));
      return { status: 200, body: { items, page: { limit: 50, nextCursor: null } } satisfies S['FlowPage'] };
    }
    if (p === '/runs') {
      const state = req.query.get('state');
      const flow = req.query.get('flow');
      const items = this.runs.filter((r) => (!state || r.state === state) && (!flow || r.flow.id === flow));
      return {
        status: 200,
        body: {
          items,
          page: { limit: 50, nextCursor: null },
          position: this.position(),
        } satisfies S['RunPage'],
      };
    }
    let m = /^\/runs\/([^/]+)$/.exec(p);
    if (m) {
      const run = this.runs.find((r) => r.id === m?.[1]);
      return run ? { status: 200, body: run } : problem(404, 'resource.not_found');
    }
    m = /^\/runs\/([^/]+)\/step-runs$/.exec(p);
    if (m) {
      const items = this.steps.get(m[1] ?? '');
      return items
        ? { status: 200, body: { items, position: this.position() } satisfies S['StepRunList'] }
        : problem(404, 'resource.not_found');
    }
    m = /^\/attempts\/([^/]+)\/logs$/.exec(p);
    if (m) {
      const after = Number(req.query.get('after') ?? '0');
      const limit = Number(req.query.get('limit') ?? '200');
      const level = req.query.get('level');
      const q = req.query.get('q');
      const all = this.logs.get(m[1] ?? '');
      if (!all) return problem(404, 'resource.not_found');
      const items = all
        .filter((l) => l.seq > after && (!level || l.level === level) && (!q || l.message.includes(q)))
        .slice(0, limit);
      return {
        status: 200,
        body: { items, position: items.at(-1)?.seq ?? after } satisfies S['LogPage'],
      };
    }
    return problem(404, 'resource.not_found');
  }

  private login(req: FakeRequest): FakeResponse {
    const body = req.body as Partial<S['SessionLogin']> | undefined;
    if (body?.username !== FAKE_USER.username || body.password !== FAKE_USER.password) {
      return problem(401, 'auth.invalid_credentials');
    }
    this.sessionId = 'fake-session-id-1';
    return {
      status: 200,
      body: this.session(),
      headers: { 'Set-Cookie': `${SESSION_COOKIE}=${this.sessionId}; Path=/; HttpOnly; SameSite=Strict` },
    };
  }

  private session(): S['Session'] {
    return {
      user: { id: IDS.user, username: FAKE_USER.username, displayName: 'Ana Teste' },
      roles: [{ role: 'operator', environment: 'production', folderId: null }],
      csrfToken: this.csrfToken,
      expiresAt: '2026-11-12T18:00:00Z',
    };
  }
}

/** A fetch function over the fake core, for the jsdom tests; the session cookie is simulated. */
export function fakeFetch(core: FakeCore): (request: Request) => Promise<Response> {
  let cookie: string | undefined;
  return async (request: Request) => {
    const url = new URL(request.url);
    const text = request.method === 'GET' ? '' : await request.text();
    const res = core.handle({
      method: request.method,
      path: url.pathname,
      query: url.searchParams,
      header: (name) => request.headers.get(name),
      cookie,
      body: text ? (JSON.parse(text) as unknown) : undefined,
    });
    const setCookie = res.headers?.['Set-Cookie'];
    if (setCookie) cookie = /=([^;]+)/.exec(setCookie)?.[1];
    const headers = { 'Content-Type': 'application/json', ...res.headers };
    delete (headers as Record<string, string>)['Set-Cookie'];
    return new Response(res.status === 204 ? null : JSON.stringify(res.body ?? {}), {
      status: res.status,
      headers,
    });
  };
}
