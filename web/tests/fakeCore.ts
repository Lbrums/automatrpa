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
  /** A text answer (GET /metrics), sent as text/plain instead of JSON. */
  text?: string;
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
  ifMatch: string | null;
  contentType: string | null;
  body: unknown;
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
  schedule: '0190a000-0000-7000-8000-000000000501',
  fire: '0190a000-0000-7000-8000-000000000601',
  calendar: '0190a000-0000-7000-8000-000000000701',
  otherUser: '0190a000-0000-7000-8000-00000000c002',
  devFolder: '0190a000-0000-7000-8000-00000000f002',
  flowDev: '0190a000-0000-7000-8000-000000000f13',
  devVersion: '0190a000-0000-7000-8000-000000000e02',
  greetVersion: '0190a000-0000-7000-8000-000000000c41',
} as const;

/** A flow the fake validator refuses: it names a step type the catalog lacks. */
export const UNKNOWN_STEP_TYPE = 'nao_existe.etapa@1.0.0';

const PREVIOUS_VERSION = '0190a000-0000-7000-8000-000000000ef2';
/** A fictitious flow with branches, a loop, credentials and state, for the flow screens. */
const INVOICES_YAML = `schema: automatrpa/flow/v1
id: invoices
description: Baixa as faturas do portal e confere os valores
params:
  month:
    type: string
    required: true
    description: Mês de referência
state:
  variables:
    last_invoice:
      type: int
      default: 0
steps:
  - id: download
    uses: std.http.request@1.0.0
    with:
      url: https://portal.exemplo.test/faturas
    credentials:
      auth: portal_login
    retry:
      max: 3
  - id: each_invoice
    foreach:
      items: \${{ steps.download.outputs.items }}
      as: invoice
      max_parallel: 4
      steps:
        - id: check
          uses: custom.check_invoice@1.0.0
          with:
            number: \${{ invoice.number }}
  - id: decide
    choose:
      - when: \${{ steps.each_invoice.outputs.total > 0 }}
        steps:
          - id: notify
            uses: std.mail.send@1.0.0
            credentials:
              smtp: mail_sender
      - otherwise:
          - id: nothing
            stop:
              status: succeeded
              message: Nenhuma fatura no mês
outputs:
  total: \${{ steps.each_invoice.outputs.total }}
finally:
  - id: cleanup
    uses: std.files.delete@1.0.0
`;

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
  /** The state of the fake person's second factor (DEC-144). */
  secondFactor: 'none' | 'pending' | 'active' = 'none';
  /** The idle time of a session (DEC-158). */
  idleTimeoutMs = 30 * 60 * 1000;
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
      scheduleId: IDS.schedule,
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

  /** The masked error of an attempt as GET /attempts/{id} serves it to a holder of data.view (DEC-161). */
  readonly attemptErrors = new Map<string, NonNullable<S['Attempt']['error']>>();

  /** Kept files by run; `forbidden` answers 403 as for a user without data.view on the folder. */
  readonly artifacts = new Map<string, S['Artifact'][] | 'forbidden'>([
    [IDS.runQueued, 'forbidden'],
    [
      IDS.runDone,
      [
        {
          id: '0190a000-0000-7000-8000-000000000d01',
          runId: IDS.runDone,
          stepRunId: IDS.step,
          attemptId: IDS.attempt,
          name: '<b>falha</b>.png',
          kind: 'screenshot',
          mediaType: 'image/png',
          sizeBytes: 2048,
          sha256: 'a'.repeat(64),
        },
        {
          id: '0190a000-0000-7000-8000-000000000d02',
          runId: IDS.runDone,
          stepRunId: IDS.step,
          attemptId: IDS.attempt,
          name: 'trace.zip',
          kind: 'trace',
          mediaType: 'application/zip',
          sizeBytes: 4096,
          sha256: 'b'.repeat(64),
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

  installation: S['Installation'] = {
    name: 'fake',
    mode: 'production',
    environments: ['production'],
    apiVersion: 'v1',
    productVersion: '0.1.0',
  };

  /** Flow sources by version id, for the IDE (GET /flow-versions/{id}/content). */
  readonly flowSources = new Map<string, string>();
  /** The runtime settings by flow, with their revision (RF-008). */
  readonly flowSettings = new Map<string, { settings: S['FlowSettings']; revision: number }>();
  /** The persistent state of the production flow `invoices` (RF-028). */
  readonly variables: S['StateVariable'][] = [
    {
      id: '0190a000-0000-7000-8000-000000000b01',
      environment: 'production',
      scope: 'flow',
      flowId: null,
      name: 'last_invoice',
      type: 'int',
      value: 4812,
      writers: [],
      revision: 7,
      updatedBy: 'ana.teste',
      updatedAt: '2026-11-20T11:00:00Z',
    },
  ];
  /** The promotion requests of mixed mode (RF-027). */
  readonly promotions: S['PromotionRequest'][] = [];
  /** Whether self-approval is on in the fake installation (DEC-53). */
  selfApprovalAllowed = true;
  /** When set, POST /promotions answers 409 promotion.validation_failed with these problems (CA-027.3). */
  promotionProblems: S['Diagnostic'][] | undefined;

  /**
   * A mixed installation where the session is a developer in development and an approver in production: the
   * world of internal promotion (RF-026, RF-027), with the development flow `hello`.
   */
  mix(): this {
    this.develop();
    this.installation = { ...this.installation, mode: 'mixed', environments: ['development', 'production'] };
    this.roles = [
      { role: 'developer', environment: 'development', folderId: null },
      { role: 'approver', environment: 'production', folderId: null },
    ];
    return this;
  }

  /** The step types published through the IDE, by name. */
  readonly stepTypes: S['StepTypeVersion'][] = [];
  private created = 0;

  /**
   * A development installation where the session is a developer: the IDE's world (RF-025). The flow `hello` has
   * one version, whose step type the fake validator does not know.
   */
  develop(): this {
    this.installation = { ...this.installation, mode: 'development', environments: ['development'] };
    this.roles = [{ role: 'developer', environment: 'development', folderId: null }];
    this.flows.push({
      id: IDS.flowDev,
      key: 'hello',
      environment: 'development',
      folderId: IDS.devFolder,
      activeVersion: {
        id: IDS.devVersion,
        number: 1,
        contentHash: `sha256:${'1'.repeat(64)}`,
        createdAt: '2026-11-20T12:00:00Z',
      },
      version: 1,
    });
    this.flowSources.set(
      IDS.devVersion,
      `schema: automatrpa/flow/v1\nid: hello\nsteps:\n  - id: greet\n    uses: ${UNKNOWN_STEP_TYPE}\n`,
    );
    return this;
  }

  /** The fake's validator: one rule, a step type it does not know, answered as the core does (line, code). */
  private validate(content: string): S['ValidationResult'] {
    const lines = content.split('\n');
    const index = lines.findIndex((l) => l.includes(UNKNOWN_STEP_TYPE));
    if (index < 0) return { valid: true, diagnostics: [], contentHash: `sha256:${'2'.repeat(64)}` };
    return {
      valid: false,
      contentHash: null,
      diagnostics: [
        {
          code: 'F104',
          message: 'Tipo de etapa desconhecido (mensagem do servidor falso).',
          line: index + 1,
          column: 11,
          path: '/steps/0/uses',
        },
      ],
    };
  }

  /** A run the IDE started: the fake ends it at once, with a screenshot kept (CA-025.5). */
  private ideRun(flow: S['Flow'], number: number, isolatedStep: string | null): S['Run'] {
    this.created += 1;
    const id = `0190a000-0000-7000-8000-0000000002${String(this.created).padStart(2, '0')}`;
    const run: S['Run'] = {
      id,
      environment: flow.environment,
      flow: { id: flow.id, key: flow.key },
      flowVersion: { id: flow.activeVersion?.id ?? IDS.devVersion, number },
      state: 'succeeded',
      priority: 'normal',
      triggerKind: 'ide',
      triggeredBy: 'ana.teste',
      isolatedStep,
      requestedAt: '2026-11-20T12:01:00Z',
      version: 3,
    };
    this.runs.push(run);
    this.artifacts.set(id, [
      {
        id: `0190a000-0000-7000-8000-0000000003${String(this.created).padStart(2, '0')}`,
        runId: id,
        stepRunId: IDS.step,
        attemptId: IDS.attempt,
        name: 'tela.png',
        kind: 'screenshot',
        mediaType: 'image/png',
        sizeBytes: 1024,
        sha256: 'c'.repeat(64),
      },
    ]);
    return run;
  }

  /** The versions of a flow, newest first; `invoices` also keeps the one before the active. */
  private versionsOf(flow: S['Flow']): S['FlowVersionSummary'][] {
    const active = flow.activeVersion;
    if (!active) return [];
    const summary = { ...active, origin: 'ide' as const, createdBy: 'ana.teste' };
    if (flow.key !== 'invoices') return [summary];
    const earlier = {
      id: PREVIOUS_VERSION,
      number: 2,
      contentHash: `sha256:${'b'.repeat(64)}`,
      createdAt: '2026-11-01T12:00:00Z',
      origin: 'ide' as const,
      createdBy: 'bruno.teste',
    };
    return [summary, earlier];
  }

  /** The routes of the flow detail screen: versions, settings, state and the production files. */
  private handleFlowDetail(req: FakeRequest, p: string): FakeResponse | undefined {
    const method = req.method;
    const yaml = (text: string) => ({
      status: 200,
      text,
      headers: { 'Content-Type': 'text/yaml; charset=utf-8' },
    });
    if (method === 'GET' && p === `/flow-versions/${IDS.version}/content`) return yaml(INVOICES_YAML);
    if (method === 'GET' && p === `/flow-versions/${PREVIOUS_VERSION}/content`)
      return yaml(INVOICES_YAML.replace('max_parallel: 4', 'max_parallel: 2'));
    if (p === '/state/variables' && method === 'GET') {
      const flowId = req.query.get('flowId');
      const items = this.variables.map((v) => ({ ...v, flowId }));
      return { status: 200, body: { items } };
    }
    const m = /^\/flows\/([^/]+)\/(versions|settings|active-version|revert)$/.exec(p);
    if (!m) return undefined;
    const flow = this.flows.find((f) => f.id === m[1]);
    if (!flow) return problem(404, 'resource.not_found');
    if (m[2] === 'versions' && method === 'GET')
      return {
        status: 200,
        body: { items: this.versionsOf(flow), page: { limit: 50, nextCursor: null } },
      };
    if (m[2] === 'settings') {
      const stored = this.flowSettings.get(flow.id) ?? { settings: {}, revision: 0 };
      if (method === 'PUT') {
        if (req.header('If-Match') !== `"${stored.revision}"`)
          return problem(412, 'resource.version_mismatch');
        stored.settings = req.body as S['FlowSettings'];
        stored.revision += 1;
        this.flowSettings.set(flow.id, stored);
      }
      return { status: 200, body: stored.settings, headers: { ETag: `"${stored.revision}"` } };
    }
    const wanted =
      m[2] === 'revert'
        ? this.versionsOf(flow)[1]
        : this.versionsOf(flow).find(
            (v) => v.id === (req.body as { versionId?: string } | undefined)?.versionId,
          );
    if (m[2] === 'versions') return undefined;
    if (!wanted) return problem(409, 'flow.no_previous_version');
    flow.activeVersion = wanted;
    flow.version += 1;
    return { status: 200, body: flow };
  }

  /** The routes of the IDE (RF-025): validation, flow versions, runs of a step alone and step types. */
  private handleIde(req: FakeRequest, p: string): FakeResponse | undefined {
    const method = req.method;
    const body = (req.body ?? {}) as Record<string, unknown>;
    if (method === 'GET' && p === '/folders' && req.query.get('environment') === 'development')
      return {
        status: 200,
        body: {
          items: [{ id: IDS.devFolder, name: 'equipe-dev', environment: 'development' }],
        } satisfies S['FolderList'],
      };
    if (method === 'GET' && p === '/step-types')
      return {
        status: 200,
        body: {
          items: [
            {
              id: '0190a000-0000-7000-8000-000000000c40',
              name: 'custom.greet',
              description: 'Cumprimenta',
              environment: 'development',
              origin: 'custom',
              createdAt: '2026-11-20T12:00:00Z',
              versions: [
                {
                  id: IDS.greetVersion,
                  version: '1.0.0',
                  contentHash: `sha256:${'6'.repeat(64)}`,
                  createdAt: '2026-11-20T12:00:00Z',
                  createdBy: 'ana.teste',
                },
              ],
            },
          ],
        } satisfies S['StepTypeList'],
      };
    if (method === 'GET' && p === `/step-type-versions/${IDS.greetVersion}`)
      return {
        status: 200,
        body: {
          id: IDS.greetVersion,
          stepTypeId: '0190a000-0000-7000-8000-000000000c40',
          name: 'custom.greet',
          version: '1.0.0',
          contentHash: `sha256:${'6'.repeat(64)}`,
          createdAt: '2026-11-20T12:00:00Z',
          createdBy: 'ana.teste',
          files: [],
          manifest: { inputs: { name: { type: 'string', required: true } } } as unknown as Record<
            string,
            never
          >,
        } satisfies S['StepTypeVersion'],
      };
    if (method === 'POST' && p === '/flows/validate')
      return { status: 200, body: this.validate(String(body.content ?? '')) };
    if (method === 'POST' && p === '/flows') {
      const content = String(body.content ?? '');
      const result = this.validate(content);
      if (!result.valid)
        return {
          status: 422,
          body: { ...(problem(422, 'flow.invalid').body as object), errors: result.diagnostics },
        };
      const key = /^id: (\S+)$/m.exec(content)?.[1] ?? 'new_flow';
      const id = '0190a000-0000-7000-8000-000000000f14';
      const versionId = '0190a000-0000-7000-8000-000000000e03';
      this.flowSources.set(versionId, content);
      const flow: S['Flow'] = {
        id,
        key,
        environment: 'development',
        folderId: String(body.folderId),
        activeVersion: {
          id: versionId,
          number: 1,
          contentHash: `sha256:${'3'.repeat(64)}`,
          createdAt: '2026-11-20T12:00:00Z',
        },
        version: 1,
      };
      this.flows.push(flow);
      return { status: 201, body: flow };
    }
    let m = /^\/flow-versions\/([^/]+)\/content$/.exec(p);
    if (m && method === 'GET') {
      const text = this.flowSources.get(m[1] ?? '');
      return text === undefined
        ? problem(404, 'resource.not_found')
        : { status: 200, text, headers: { 'Content-Type': 'text/yaml; charset=utf-8' } };
    }
    m = /^\/flows\/([^/]+)\/versions$/.exec(p);
    if (m && method === 'POST') {
      const flow = this.flows.find((f) => f.id === m?.[1]);
      if (!flow) return problem(404, 'resource.not_found');
      const content = String(body.content ?? '');
      if (!this.validate(content).valid) return problem(422, 'flow.invalid');
      const number = (flow.activeVersion?.number ?? 0) + 1;
      const version = {
        id: `0190a000-0000-7000-8000-0000000004${String(number).padStart(2, '0')}`,
        number,
        contentHash: `sha256:${'4'.repeat(64)}`,
        createdAt: '2026-11-20T12:00:30Z',
        origin: 'ide' as const,
      };
      this.flowSources.set(version.id, content);
      flow.activeVersion = version;
      flow.version += 1;
      return { status: 201, body: { ...version, flowId: flow.id, content } satisfies S['FlowVersion'] };
    }
    if (method === 'POST' && (p === '/runs' || p === '/step-executions')) {
      const id = (body.flow as { id?: string } | undefined)?.id;
      const flow = this.flows.find((f) => f.id === id);
      if (!flow) return problem(404, 'resource.not_found');
      if (flow.environment !== 'development' && p === '/step-executions')
        return problem(403, 'run.environment_not_allowed');
      const step = p === '/step-executions' ? String(body.step) : null;
      return { status: 201, body: this.ideRun(flow, Number(body.version), step) };
    }
    if (method === 'POST' && p === '/step-types/validate') {
      const name = typeof body.name === 'string' ? body.name : '';
      return {
        status: 200,
        body: (name.startsWith('custom.')
          ? { valid: true, errors: [], missing: [] }
          : {
              valid: false,
              errors: [
                { code: 'M010', path: '/name', message: 'Nome fora do padrão (mensagem do servidor falso).' },
              ],
              missing: [],
            }) satisfies S['StepTypeValidation'],
      };
    }
    if (method === 'POST' && p === '/step-types') {
      const published: S['StepTypeVersion'] = {
        id: '0190a000-0000-7000-8000-000000000c51',
        stepTypeId: '0190a000-0000-7000-8000-000000000c50',
        name: 'custom.new_step',
        version: '1.0.0',
        contentHash: `sha256:${'5'.repeat(64)}`,
        createdAt: '2026-11-20T12:02:00Z',
        createdBy: 'ana.teste',
        files: [],
        manifest: {},
      };
      this.stepTypes.push(published);
      return { status: 201, body: published };
    }
    return undefined;
  }

  /** The roles of the session; the screens show actions from them, the fake core does not enforce them. */
  roles: S['Session']['roles'] = [
    { role: 'operator', environment: 'production', folderId: null },
    { role: 'administrator', environment: 'production', folderId: null },
  ];

  readonly schedules: S['Schedule'][] = [
    {
      id: IDS.schedule,
      name: 'relatorio-diario',
      environment: 'production',
      flowId: IDS.flowReport,
      flowKey: 'daily_report',
      recurrence: { daily: { at: ['08:00'] } },
      timeZone: 'America/Sao_Paulo',
      calendarId: IDS.calendar,
      nonBusinessDayPolicy: 'skip',
      missedFireToleranceMs: 600_000,
      parameters: {},
      status: 'active',
      nextFireAt: '2026-11-13T11:00:00Z',
      nextFireLocal: '2026-11-13T08:00-03:00[America/Sao_Paulo]',
      lastFireAt: '2026-11-12T11:00:00Z',
      createdAt: '2026-11-01T12:00:00Z',
      createdBy: 'ana.teste',
      updatedAt: '2026-11-01T12:00:00Z',
      version: 2,
    },
  ];

  readonly fires = new Map<string, S['ScheduleFire'][]>([
    [
      IDS.schedule,
      [
        {
          id: IDS.fire,
          dueAt: '2026-11-12T11:00:00Z',
          dueLocal: '2026-11-12T08:00-03:00[America/Sao_Paulo]',
          firedAt: '2026-11-12T11:00:01Z',
          outcome: 'run_created',
          runId: IDS.runDone,
        },
        {
          id: '0190a000-0000-7000-8000-000000000602',
          dueAt: '2026-11-11T11:00:00Z',
          dueLocal: '2026-11-11T08:00-03:00[America/Sao_Paulo]',
          firedAt: '2026-11-11T11:20:00Z',
          outcome: 'missed_ignored',
          runId: null,
        },
      ],
    ],
  ]);

  readonly calendars: S['Calendar'][] = [
    {
      id: IDS.calendar,
      name: 'br-nacional',
      environment: 'production',
      businessDays: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'],
      holidayCount: 1,
      holidays: [{ date: '2026-12-25', name: 'Natal' }],
      updatedAt: '2026-11-01T12:00:00Z',
      version: 3,
    },
  ];

  readonly notifications = new Map<string, S['FlowNotifications']['rules']>([
    [
      IDS.flowInvoices,
      [
        {
          event: 'run_failed',
          userId: IDS.user,
          username: 'ana.teste',
          displayName: 'Ana Teste',
          hasEmail: true,
        },
      ],
    ],
  ]);

  readonly users: S['User'][] = [
    {
      id: IDS.user,
      username: 'ana.teste',
      displayName: 'Ana Teste',
      email: 'ana@example.invalid',
      kind: 'local',
      status: 'active',
      createdAt: '2026-11-01T12:00:00Z',
      lastLoginAt: null,
      version: 1,
    },
    {
      id: IDS.otherUser,
      username: 'bruno.teste',
      displayName: 'Bruno Teste',
      email: null,
      kind: 'local',
      status: 'active',
      createdAt: '2026-11-01T12:00:00Z',
      lastLoginAt: null,
      version: 1,
    },
  ];

  health: S['Health'] = {
    status: 'degraded',
    checkedAt: '2026-11-12T10:00:00Z',
    version: '0.3.0',
    core: { status: 'up' },
    database: { status: 'up' },
    notifications: { status: 'up', mailConfigured: true, pending: 0, failed: 0, oldestPendingAt: null },
    environments: [
      {
        environment: 'production',
        status: 'degraded',
        agents: { connected: 0, disconnected: 1, draining: 0, lost: 0, slots: 0 },
      },
    ],
  };

  metrics = [
    '# HELP automatrpa_queue_runs Runs waiting in the queue.',
    '# TYPE automatrpa_queue_runs gauge',
    'automatrpa_queue_runs{environment="production"} 1',
    'automatrpa_runs{environment="production",flow="invoices",state="queued"} 1',
  ].join('\n');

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
      ifMatch: req.header('If-Match'),
      contentType: req.header('Content-Type'),
      body: req.body,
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
    if (p === '/installation') return { status: 200, body: this.installation };
    const secondFactor = this.handleSecondFactor(req, p);
    if (secondFactor) return secondFactor;
    const promotion = this.handlePromotions(req, p);
    if (promotion) return promotion;
    const detail = this.handleFlowDetail(req, p);
    if (detail) return detail;
    const ide = this.handleIde(req, p);
    if (ide) return ide;
    if (p === '/flows') {
      const q = req.query.get('q') ?? '';
      const items = this.flows.filter((f) => f.key.includes(q));
      return { status: 200, body: { items, page: { limit: 50, nextCursor: null } } satisfies S['FlowPage'] };
    }
    if (p === '/runs') {
      const state = req.query.get('state');
      const flow = req.query.get('flow');
      const trigger = req.query.get('trigger');
      const schedule = req.query.get('schedule');
      const from = req.query.get('requestedFrom');
      const to = req.query.get('requestedTo');
      const items = this.runs.filter(
        (r) =>
          (!state || r.state === state) &&
          (!flow || r.flow.id === flow) &&
          (!trigger || r.triggerKind === trigger) &&
          (!schedule || r.scheduleId === schedule) &&
          (!from || r.requestedAt >= from) &&
          (!to || r.requestedAt <= to),
      );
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
    m = /^\/runs\/([^/]+)\/artifacts$/.exec(p);
    if (m) {
      const items = this.artifacts.get(m[1] ?? '');
      if (items === 'forbidden') return problem(403, 'permission.denied');
      return items ? { status: 200, body: { items } } : problem(404, 'resource.not_found');
    }
    m = /^\/attempts\/([^/]+)$/.exec(p);
    if (m) {
      const id = m[1] ?? '';
      const attempt = [...this.steps.values()]
        .flat()
        .flatMap((s) => s.attempts ?? [])
        .find((a) => a.id === id);
      return attempt
        ? {
            status: 200,
            body: { ...attempt, error: this.attemptErrors.get(id) ?? null } satisfies S['Attempt'],
          }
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
    return this.handleOperations(req, p);
  }

  /** The routes of the M5 operation screens: schedules, calendars, health, metrics and notifications. */
  private handleOperations(req: FakeRequest, p: string): FakeResponse {
    const method = req.method;
    const body = (req.body ?? {}) as Record<string, unknown>;
    const stale = (version: number) => {
      const given = req.header('If-Match');
      return given !== null && given.replace(/"/g, '') !== String(version);
    };
    if (p === '/folders')
      return {
        status: 200,
        body: {
          items: [{ id: IDS.folder, name: 'default', environment: 'production' }],
        } satisfies S['FolderList'],
      };
    if (p === '/users' && method === 'GET')
      return { status: 200, body: { items: this.users, page: { limit: 200, nextCursor: null } } };
    if (p === '/health') return { status: this.health.status === 'down' ? 503 : 200, body: this.health };
    if (p === '/metrics')
      return { status: 200, text: this.metrics, headers: { 'Content-Type': 'text/plain; version=0.0.4' } };

    let m = /^\/flows\/([^/]+)$/.exec(p);
    if (m) {
      const flow = this.flows.find((f) => f.id === m?.[1]);
      return flow ? { status: 200, body: flow } : problem(404, 'resource.not_found');
    }
    m = /^\/flows\/([^/]+)\/notifications$/.exec(p);
    if (m) {
      const flowId = m[1] ?? '';
      if (!this.flows.some((f) => f.id === flowId)) return problem(404, 'resource.not_found');
      if (method === 'PUT') {
        const asked = Array.isArray(body.rules) ? (body.rules as { event: string; userId: string }[]) : [];
        const rules: S['FlowNotifications']['rules'] = [];
        for (const r of asked) {
          const user = this.users.find((u) => u.id === r.userId);
          if (!user) return { ...problem(422, 'validation.failed') };
          rules.push({
            event: r.event as S['NotificationEvent'],
            userId: user.id,
            username: user.username,
            displayName: user.displayName,
            hasEmail: Boolean(user.email),
          });
        }
        this.notifications.set(flowId, rules);
      }
      return { status: 200, body: { rules: this.notifications.get(flowId) ?? [] } };
    }

    if (p === '/schedules' && method === 'GET') {
      const flowId = req.query.get('flowId');
      const items = this.schedules.filter((s) => !flowId || s.flowId === flowId);
      return {
        status: 200,
        body: { items, page: { limit: 50, nextCursor: null } } satisfies S['SchedulePage'],
      };
    }
    if (p === '/schedules/preview' && method === 'POST') {
      const invalid = this.invalidRecurrence(body.recurrence);
      if (invalid) return invalid;
      return {
        status: 200,
        body: {
          fires: [
            { at: '2026-11-13T11:00:00Z', local: '2026-11-13T08:00-03:00[America/Sao_Paulo]' },
            { at: '2026-11-16T11:00:00Z', local: '2026-11-16T08:00-03:00[America/Sao_Paulo]' },
          ],
        } satisfies S['SchedulePreview'],
      };
    }
    if (p === '/schedules' && method === 'POST') {
      const invalid = this.invalidRecurrence(body.recurrence);
      if (invalid) return invalid;
      const flow = this.flows.find((f) => f.id === body.flowId);
      if (!flow) return problem(422, 'validation.failed');
      const schedule: S['Schedule'] = {
        id: `0190a000-0000-7000-8000-0000000005${String(this.schedules.length + 1).padStart(2, '0')}`,
        name: String(body.name),
        environment: 'production',
        flowId: flow.id,
        flowKey: flow.key,
        recurrence: body.recurrence as S['Recurrence'],
        timeZone: String(body.timeZone),
        calendarId: (body.calendarId as string | null) ?? null,
        nonBusinessDayPolicy: (body.nonBusinessDayPolicy as S['NonBusinessDayPolicy']) ?? null,
        missedFireToleranceMs: Number(body.missedFireToleranceMs ?? 0),
        parameters: (body.parameters as Record<string, unknown>) ?? {},
        status: body.status === 'paused' ? 'paused' : 'active',
        nextFireAt: body.status === 'paused' ? null : '2026-11-13T11:00:00Z',
        nextFireLocal: body.status === 'paused' ? null : '2026-11-13T08:00-03:00[America/Sao_Paulo]',
        createdAt: '2026-11-12T10:00:00Z',
        createdBy: 'ana.teste',
        updatedAt: '2026-11-12T10:00:00Z',
        version: 1,
      };
      this.schedules.push(schedule);
      this.fires.set(schedule.id, []);
      return { status: 201, body: schedule, headers: { ETag: `"${schedule.version}"` } };
    }
    m = /^\/schedules\/([^/]+)(\/pause|\/resume|\/fires)?$/.exec(p);
    if (m) {
      const index = this.schedules.findIndex((s) => s.id === m?.[1]);
      const schedule = this.schedules[index];
      if (!schedule) return problem(404, 'resource.not_found');
      const action = m[2];
      if (action === '/fires')
        return {
          status: 200,
          body: { items: this.fires.get(schedule.id) ?? [], page: { limit: 50, nextCursor: null } },
        };
      if (method === 'GET')
        return { status: 200, body: schedule, headers: { ETag: `"${schedule.version}"` } };
      if (stale(schedule.version)) return problem(412, 'concurrency.stale');
      if (method === 'DELETE') {
        this.schedules.splice(index, 1);
        return { status: 204 };
      }
      let next: S['Schedule'];
      if (action === '/pause')
        next = { ...schedule, status: 'paused', nextFireAt: null, nextFireLocal: null };
      else if (action === '/resume')
        next = {
          ...schedule,
          status: 'active',
          nextFireAt: '2026-11-13T11:00:00Z',
          nextFireLocal: '2026-11-13T08:00-03:00[America/Sao_Paulo]',
        };
      else {
        const invalid = this.invalidRecurrence(body.recurrence);
        if (invalid) return invalid;
        next = {
          ...schedule,
          name: String(body.name),
          recurrence: body.recurrence as S['Recurrence'],
          timeZone: String(body.timeZone),
        };
      }
      next.version = schedule.version + 1;
      this.schedules[index] = next;
      return { status: 200, body: next, headers: { ETag: `"${next.version}"` } };
    }

    if (p === '/calendars' && method === 'GET') {
      const items = this.calendars.map((c) => {
        const summary: Partial<S['Calendar']> = { ...c };
        delete summary.holidays;
        return summary as S['CalendarSummary'];
      });
      return { status: 200, body: { items } satisfies S['CalendarList'] };
    }
    if (p === '/calendars' && method === 'POST') {
      if (this.calendars.some((c) => c.name === body.name)) return problem(409, 'resource.name_taken');
      const calendar: S['Calendar'] = {
        id: `0190a000-0000-7000-8000-0000000007${String(this.calendars.length + 1).padStart(2, '0')}`,
        name: String(body.name),
        environment: 'production',
        businessDays: (body.businessDays as S['Weekday'][]) ?? [],
        holidayCount: 0,
        holidays: [],
        updatedAt: '2026-11-12T10:00:00Z',
        version: 1,
      };
      this.calendars.push(calendar);
      return { status: 201, body: calendar };
    }
    m = /^\/calendars\/([^/]+)(\/holidays|\/holidays\/import|\/seed)?$/.exec(p);
    if (m) {
      const index = this.calendars.findIndex((c) => c.id === m?.[1]);
      const calendar = this.calendars[index];
      if (!calendar) return problem(404, 'resource.not_found');
      const action = m[2];
      if (method === 'GET' && !action) return { status: 200, body: calendar };
      if (stale(calendar.version)) return problem(412, 'concurrency.stale');
      const store = (holidays: S['Holiday'][], changes: Partial<S['Calendar']> = {}) => {
        const sorted = [...holidays].sort((a, b) => a.date.localeCompare(b.date));
        const next: S['Calendar'] = {
          ...calendar,
          ...changes,
          holidays: sorted,
          holidayCount: sorted.length,
          version: calendar.version + 1,
        };
        this.calendars[index] = next;
        return next;
      };
      if (method === 'DELETE') {
        if (this.schedules.some((s) => s.calendarId === calendar.id)) return problem(409, 'calendar.in_use');
        this.calendars.splice(index, 1);
        return { status: 204 };
      }
      if (method === 'PUT' && !action) {
        const next = store(calendar.holidays, {
          name: String(body.name),
          businessDays: (body.businessDays as S['Weekday'][]) ?? [],
        });
        return { status: 200, body: next };
      }
      if (method === 'PUT' && action === '/holidays') {
        const items = Array.isArray(body.items) ? (body.items as S['Holiday'][]) : [];
        if (items.some((h) => !/^\d{4}-\d{2}-\d{2}$/.test(h.date))) return problem(422, 'validation.failed');
        const next = store(items);
        return { status: 200, body: { items: next.holidays, version: next.version } };
      }
      if (method === 'POST' && action === '/holidays/import') {
        if (!req.header('Content-Type')?.startsWith('text/csv')) return problem(400, 'request.malformed');
        const text = typeof req.body === 'string' ? req.body : '';
        const added: S['Holiday'][] = [];
        for (const line of text.split(/\r?\n/)) {
          if (line.trim() === '') continue;
          const [date, name] = line.split(';');
          if (!date || !name || !/^\d{4}-\d{2}-\d{2}$/.test(date)) return problem(422, 'validation.failed');
          added.push({ date, name });
        }
        const kept = calendar.holidays.filter((h) => !added.some((a) => a.date === h.date));
        const next = store([...kept, ...added]);
        return {
          status: 200,
          body: {
            added: added.length,
            updated: 0,
            kept: kept.length,
            calendar: next,
          } satisfies S['HolidayMerge'],
        };
      }
      if (method === 'POST' && action === '/seed') {
        const from = Number(body.fromYear);
        const added: S['Holiday'][] = [{ date: `${from}-01-01`, name: 'Confraternização Universal' }];
        const next = store([...calendar.holidays, ...added]);
        return {
          status: 200,
          body: {
            added: 1,
            updated: 0,
            kept: calendar.holidays.length,
            calendar: next,
          } satisfies S['HolidayMerge'],
        };
      }
    }
    return problem(404, 'resource.not_found');
  }

  /** The fake checks one rule of the recurrence schema, to answer as the API does: 422 with diagnostics. */
  private invalidRecurrence(recurrence: unknown): FakeResponse | undefined {
    const cron = (recurrence as { cron?: unknown } | undefined)?.cron;
    const ok =
      typeof recurrence === 'object' &&
      recurrence !== null &&
      (cron === undefined || (typeof cron === 'string' && cron.split(' ').length === 5));
    if (ok) return undefined;
    const refused = problem(422, 'schedule.recurrence_invalid');
    return {
      ...refused,
      body: {
        ...(refused.body as object),
        errors: [
          {
            code: 'R002',
            path: 'recurrence.cron',
            message: 'Expressão cron inválida (mensagem do servidor falso).',
          },
        ],
      },
    };
  }

  // Internal promotion (RF-027): a request of a development flow's active version, decided by an approver.
  private handlePromotions(req: FakeRequest, p: string): FakeResponse | null {
    if (p === '/promotions' && req.method === 'GET') {
      const status = req.query.get('status');
      const items = this.promotions
        .filter((r) => !status || r.status === status)
        .map((r) => ({ ...r, selfApprovalAllowed: this.selfApprovalAllowed }));
      return { status: 200, body: { items } };
    }
    if (p === '/promotions' && req.method === 'POST') {
      const body = (req.body ?? {}) as { flowId?: string };
      const flow = this.flows.find((f) => f.id === body.flowId && f.environment === 'development');
      if (!flow?.activeVersion) return problem(404, 'resource.not_found');
      if (this.promotionProblems) {
        const refused = problem(409, 'promotion.validation_failed');
        return { ...refused, body: { ...(refused.body as object), errors: this.promotionProblems } };
      }
      const request: S['PromotionRequest'] = {
        id: `0190a000-0000-7000-8000-00000009${String(this.promotions.length + 1).padStart(4, '0')}`,
        flowKey: flow.key,
        sourceFlowId: flow.id,
        sourceVersionId: flow.activeVersion.id,
        versionNumber: flow.activeVersion.number,
        sourceEnvironment: 'development',
        targetEnvironment: 'production',
        status: 'pending',
        requestedBy: IDS.user,
        requestedAt: '2026-11-29T12:00:00Z',
        selfApprovalAllowed: this.selfApprovalAllowed,
        version: 1,
      };
      this.promotions.unshift(request);
      return { status: 201, body: request };
    }
    const m = /^\/promotions\/([^/]+)\/(approve|reject|withdraw)$/.exec(p);
    if (!m || req.method !== 'POST') return null;
    const request = this.promotions.find((r) => r.id === m[1]);
    if (!request) return problem(404, 'resource.not_found');
    const given = req.header('If-Match');
    if (given !== null && given.replace(/"/g, '') !== String(request.version))
      return problem(412, 'concurrency.stale');
    if (request.status !== 'pending') return problem(409, 'promotion.not_pending');
    const self = request.requestedBy === IDS.user;
    if (m[2] === 'approve' && self && !this.selfApprovalAllowed)
      return problem(403, 'promotion.self_approval_disabled');
    request.status = m[2] === 'approve' ? 'approved' : m[2] === 'reject' ? 'rejected' : 'withdrawn';
    if (m[2] === 'approve') request.selfApproved = self;
    request.decidedBy = IDS.user;
    request.version += 1;
    return { status: 200, body: request };
  }

  // The second factor of the fake person: password FAKE_USER.password, code 123456 (DEC-144).
  private handleSecondFactor(req: FakeRequest, p: string): FakeResponse | null {
    if (req.method !== 'POST' || !p.startsWith('/session/second-factor')) return null;
    const body = (req.body ?? {}) as { password?: string; otp?: string };
    if (p === '/session/second-factor') {
      if (body.password !== FAKE_USER.password) return problem(403, 'auth.invalid_credentials');
      this.secondFactor = 'pending';
      return {
        status: 200,
        body: {
          secret: 'FAKESECRETFAKESECRETFAKESECRET23',
          uri: 'otpauth://totp/AutomatRPA%3Aana.teste?secret=FAKESECRETFAKESECRETFAKESECRET23&issuer=AutomatRPA',
        },
      };
    }
    if (p === '/session/second-factor/confirm') {
      if (body.otp !== '123456') return problem(422, 'auth.second_factor_invalid');
      this.secondFactor = 'active';
      return { status: 204 };
    }
    if (p === '/session/second-factor/disable') {
      if (body.password !== FAKE_USER.password) return problem(403, 'auth.invalid_credentials');
      this.secondFactor = 'none';
      return { status: 204 };
    }
    return null;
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
      roles: this.roles,
      csrfToken: this.csrfToken,
      expiresAt: '2026-11-12T18:00:00Z',
      idleTimeoutMs: this.idleTimeoutMs,
      secondFactor: this.secondFactor,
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
      body: parseBody(text, request.headers.get('Content-Type')),
    });
    const setCookie = res.headers?.['Set-Cookie'];
    if (setCookie) cookie = /=([^;]+)/.exec(setCookie)?.[1];
    const headers = { 'Content-Type': 'application/json', ...res.headers };
    delete (headers as Record<string, string>)['Set-Cookie'];
    return new Response(res.status === 204 ? null : (res.text ?? JSON.stringify(res.body ?? {})), {
      status: res.status,
      headers,
    });
  };
}

/** A JSON body as its value; any other (the CSV of the holiday import) as its text. */
export function parseBody(text: string, contentType: string | null | undefined): unknown {
  if (!text) return undefined;
  if (contentType && !contentType.startsWith('application/json')) return text;
  return JSON.parse(text) as unknown;
}
