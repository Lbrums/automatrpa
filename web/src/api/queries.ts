// Query keys and query functions of the screens. Every read goes through the generated client.
import { queryOptions } from '@tanstack/react-query';
import { validLogLine } from '../logs/logStream';
import { isBackgroundFetch } from './background';
import { ApiError, unwrap, type ApiClient, type Schemas } from './client';

export type EnvironmentName = Schemas['EnvironmentName'];
export type RunState = Schemas['RunState'];

export type TriggerKind = Schemas['TriggerKind'];

/** The filters of the history (CA-015.3), the query parameters of GET /runs. */
export interface RunFilters {
  environment?: EnvironmentName | undefined;
  flow?: string | undefined;
  folder?: string | undefined;
  state?: RunState | undefined;
  trigger?: TriggerKind | undefined;
  schedule?: string | undefined;
  /** RFC 3339 instants, from the period fields in the user's time zone. */
  requestedFrom?: string | undefined;
  requestedTo?: string | undefined;
  sort?: '-requestedAt' | 'queue' | undefined;
  cursor?: string | undefined;
}

export interface FlowFilters {
  environment?: EnvironmentName | undefined;
  folder?: string | undefined;
  q?: string | undefined;
  cursor?: string | undefined;
}

export type PromotionStatus = Schemas['PromotionRequest']['status'];

export const PAGE_SIZE = 50;
export const LOG_PAGE_SIZE = 200;

export const queryKeys = {
  session: ['session'] as const,
  installation: ['installation'] as const,
  flowsAll: ['flows'] as const,
  flows: (filters: FlowFilters) => ['flows', filters] as const,
  runsAll: ['runs'] as const,
  runs: (filters: RunFilters) => ['runs', filters] as const,
  attempt: (attemptId: string) => ['attempt', attemptId] as const,
  runAll: ['run'] as const,
  run: (runId: string) => ['run', runId] as const,
  stepRunsAll: ['stepRuns'] as const,
  stepRuns: (runId: string) => ['stepRuns', runId] as const,
  artifacts: (runId: string) => ['artifacts', runId] as const,
  logs: (attemptId: string, level: string | undefined, q: string | undefined) =>
    ['logs', attemptId, level ?? '', q ?? ''] as const,
  folders: (environment: EnvironmentName | undefined) => ['folders', environment ?? ''] as const,
  flow: (flowId: string) => ['flow', flowId] as const,
  flowContent: (versionId: string) => ['flowVersionContent', versionId] as const,
  flowVersions: (flowId: string, cursor: string | undefined) =>
    ['flow', flowId, 'versions', cursor ?? ''] as const,
  flowSettings: (flowId: string) => ['flowSettings', flowId] as const,
  stateVariables: (flowId: string) => ['stateVariables', flowId] as const,
  schedulesAll: ['schedules'] as const,
  schedules: (
    environment: EnvironmentName | undefined,
    flowId: string | undefined,
    cursor: string | undefined,
  ) => ['schedules', environment ?? '', flowId ?? '', cursor ?? ''] as const,
  scheduleAll: ['schedule'] as const,
  schedule: (scheduleId: string) => ['schedule', scheduleId] as const,
  fires: (scheduleId: string, cursor: string | undefined) => ['fires', scheduleId, cursor ?? ''] as const,
  promotionsAll: ['promotions'] as const,
  promotions: (status: PromotionStatus | undefined) => ['promotions', status ?? ''] as const,
  calendarsAll: ['calendars'] as const,
  calendars: (environment: EnvironmentName | undefined) => ['calendars', environment ?? ''] as const,
  calendar: (calendarId: string) => ['calendar', calendarId] as const,
  health: ['health'] as const,
  metrics: (environment: EnvironmentName | undefined) => ['metrics', environment ?? ''] as const,
  notifications: (flowId: string) => ['notifications', flowId] as const,
  users: ['users'] as const,
};

export function foldersQuery(client: ApiClient, environment: EnvironmentName | undefined) {
  return queryOptions({
    queryKey: queryKeys.folders(environment),
    queryFn: async ({ signal }) =>
      unwrap(await client.GET('/folders', { signal, params: { query: { environment } } })),
    staleTime: 60_000,
  });
}

export function flowQuery(client: ApiClient, flowId: string) {
  return queryOptions({
    queryKey: queryKeys.flow(flowId),
    queryFn: async ({ signal }) =>
      unwrap(await client.GET('/flows/{flowId}', { signal, params: { path: { flowId } } })),
  });
}

/** GET /schedules of one environment (RF-007, CA-007.2), oldest first. */
export function schedulesQuery(
  client: ApiClient,
  environment: EnvironmentName | undefined,
  flowId: string | undefined,
  cursor: string | undefined,
) {
  return queryOptions({
    queryKey: queryKeys.schedules(environment, flowId, cursor),
    queryFn: async ({ signal }) =>
      unwrap(
        await client.GET('/schedules', {
          signal,
          params: { query: { environment, flowId, cursor, limit: PAGE_SIZE } },
        }),
      ),
  });
}

export function scheduleQuery(client: ApiClient, scheduleId: string) {
  return queryOptions({
    queryKey: queryKeys.schedule(scheduleId),
    queryFn: async ({ signal }) =>
      unwrap(await client.GET('/schedules/{scheduleId}', { signal, params: { path: { scheduleId } } })),
  });
}

/** GET /schedules/{id}/fires: the fire history, missed and skipped fires included (CA-007.5). */
export function firesQuery(client: ApiClient, scheduleId: string, cursor: string | undefined) {
  return queryOptions({
    queryKey: queryKeys.fires(scheduleId, cursor),
    queryFn: async ({ signal }) =>
      unwrap(
        await client.GET('/schedules/{scheduleId}/fires', {
          signal,
          params: { path: { scheduleId }, query: { cursor, limit: PAGE_SIZE } },
        }),
      ),
  });
}

export function calendarsQuery(client: ApiClient, environment: EnvironmentName | undefined) {
  return queryOptions({
    queryKey: queryKeys.calendars(environment),
    queryFn: async ({ signal }) =>
      unwrap(await client.GET('/calendars', { signal, params: { query: { environment } } })),
  });
}

export function calendarQuery(client: ApiClient, calendarId: string) {
  return queryOptions({
    queryKey: queryKeys.calendar(calendarId),
    queryFn: async ({ signal }) =>
      unwrap(await client.GET('/calendars/{calendarId}', { signal, params: { path: { calendarId } } })),
  });
}

/**
 * GET /health. A 503 still carries the health (the database does not answer, or maintenance), so that answer
 * is data for the screen, not an error.
 */
export function healthQuery(client: ApiClient) {
  return queryOptions({
    queryKey: queryKeys.health,
    queryFn: async ({ signal }): Promise<Schemas['Health']> => {
      const outcome = await client.GET('/health', { signal });
      if (outcome.response.status === 503 && isHealth(outcome.error)) return outcome.error;
      return unwrap(outcome);
    },
  });
}

function isHealth(value: unknown): value is Schemas['Health'] {
  return (
    typeof value === 'object' &&
    value !== null &&
    typeof (value as { status?: unknown }).status === 'string' &&
    Array.isArray((value as { environments?: unknown }).environments)
  );
}

/** GET /metrics, in the Prometheus text format (RF-015, CA-015.6). */
export function metricsQuery(client: ApiClient, environment: EnvironmentName | undefined) {
  return queryOptions({
    queryKey: queryKeys.metrics(environment),
    queryFn: async ({ signal }) =>
      unwrap(
        await client.GET('/metrics', {
          signal,
          params: { query: { environment } },
          parseAs: 'text',
        }),
      ),
  });
}

export function notificationsQuery(client: ApiClient, flowId: string) {
  return queryOptions({
    queryKey: queryKeys.notifications(flowId),
    queryFn: async ({ signal }) =>
      unwrap(await client.GET('/flows/{flowId}/notifications', { signal, params: { path: { flowId } } })),
  });
}

/** GET /users: only for whoever manages users; others name a user by its id. */
export function usersQuery(client: ApiClient) {
  return queryOptions({
    queryKey: queryKeys.users,
    queryFn: async ({ signal }) =>
      unwrap(await client.GET('/users', { signal, params: { query: { limit: 200 } } })),
    staleTime: 60_000,
  });
}

/** GET /flows of one environment, the first 200, for the pickers of the filters and forms. */
export function flowChoicesQuery(client: ApiClient, environment: EnvironmentName | undefined) {
  return queryOptions({
    queryKey: ['flowChoices', environment ?? ''] as const,
    queryFn: async ({ signal }) =>
      unwrap(await client.GET('/flows', { signal, params: { query: { environment, limit: 200 } } })),
    staleTime: 60_000,
  });
}

/** GET /session; null when there is no session (401). */
export function sessionQuery(client: ApiClient) {
  return queryOptions({
    queryKey: queryKeys.session,
    queryFn: async ({ signal }): Promise<Schemas['Session'] | null> => {
      try {
        return unwrap(await client.GET('/session', { signal }));
      } catch (err) {
        if (err instanceof ApiError && err.status === 401) return null;
        throw err;
      }
    },
    staleTime: Infinity,
  });
}

export function installationQuery(client: ApiClient) {
  return queryOptions({
    queryKey: queryKeys.installation,
    queryFn: async ({ signal }) => unwrap(await client.GET('/installation', { signal })),
    staleTime: Infinity,
  });
}

export function flowsQuery(client: ApiClient, filters: FlowFilters) {
  return queryOptions({
    queryKey: queryKeys.flows(filters),
    // GET /flows does not declare X-Arp-Background (api gap): flows have no live notices, so the list is only
    // read when the user opens or changes it.
    queryFn: async ({ signal }) =>
      unwrap(
        await client.GET('/flows', {
          signal,
          params: {
            query: {
              environment: filters.environment,
              folder: filters.folder,
              q: filters.q || undefined,
              cursor: filters.cursor,
              limit: PAGE_SIZE,
            },
          },
        }),
      ),
  });
}

/** GET /promotions: the requests to production of mixed mode, newest first (RF-027). */
export function promotionsQuery(client: ApiClient, status: PromotionStatus | undefined) {
  return queryOptions({
    queryKey: queryKeys.promotions(status),
    // Promotions have no live notices: the list is read when the user opens it or acts on it.
    queryFn: async ({ signal }) =>
      unwrap(
        await client.GET('/promotions', {
          signal,
          params: { query: { environment: 'production', status, limit: PAGE_SIZE } },
        }),
      ),
  });
}

export function runsQuery(client: ApiClient, filters: RunFilters) {
  return queryOptions({
    queryKey: queryKeys.runs(filters),
    queryFn: async ({ signal, queryKey }) =>
      unwrap(
        await client.GET('/runs', {
          signal,
          params: {
            query: {
              environment: filters.environment,
              flow: filters.flow,
              folder: filters.folder,
              state: filters.state ? [filters.state] : undefined,
              trigger: filters.trigger,
              schedule: filters.schedule,
              requestedFrom: filters.requestedFrom,
              requestedTo: filters.requestedTo,
              sort: filters.sort,
              cursor: filters.cursor,
              limit: PAGE_SIZE,
            },
            header: isBackgroundFetch(queryKey) ? { 'X-Arp-Background': '1' } : {},
          },
        }),
      ),
  });
}

export function runQuery(client: ApiClient, runId: string) {
  return queryOptions({
    queryKey: queryKeys.run(runId),
    queryFn: async ({ signal, queryKey }) =>
      unwrap(
        await client.GET('/runs/{runId}', {
          signal,
          params: {
            path: { runId },
            header: isBackgroundFetch(queryKey) ? { 'X-Arp-Background': '1' } : {},
          },
        }),
      ),
  });
}

/** GET /attempts/{id}: one attempt, with its masked error for whoever holds data.view (DEC-161). */
export function attemptQuery(client: ApiClient, attemptId: string) {
  return queryOptions({
    queryKey: queryKeys.attempt(attemptId),
    queryFn: async ({ signal }) =>
      unwrap(await client.GET('/attempts/{attemptId}', { signal, params: { path: { attemptId } } })),
  });
}

export function stepRunsQuery(client: ApiClient, runId: string) {
  return queryOptions({
    queryKey: queryKeys.stepRuns(runId),
    queryFn: async ({ signal, queryKey }) =>
      unwrap(
        await client.GET('/runs/{runId}/step-runs', {
          signal,
          params: {
            path: { runId },
            header: isBackgroundFetch(queryKey) ? { 'X-Arp-Background': '1' } : {},
          },
        }),
      ),
  });
}

/** The kept files of a run (CA-013.3): readable only with data.view on the run's folder. */
export function runArtifactsQuery(client: ApiClient, runId: string) {
  return queryOptions({
    queryKey: queryKeys.artifacts(runId),
    queryFn: async ({ signal, queryKey }) =>
      unwrap(
        await client.GET('/runs/{runId}/artifacts', {
          signal,
          params: {
            path: { runId },
            header: isBackgroundFetch(queryKey) ? { 'X-Arp-Background': '1' } : {},
          },
        }),
      ),
    // A refusal (403) or a purged run is an answer, not a fault to retry.
    retry: false,
  });
}

/**
 * One page of log lines after `after`, optionally filtered by level and text. Lines are untrusted (T-09):
 * each is checked against the LogLine contract, and a malformed one is dropped. The route does not declare
 * X-Arp-Background (api gap), so it is never sent; a degraded log polling therefore renews the session.
 */
export async function fetchLogPage(
  client: ApiClient,
  attemptId: string,
  params: {
    after: number;
    level?: Schemas['LogLevel'] | undefined;
    q?: string | undefined;
  },
  signal?: AbortSignal,
): Promise<LogPageResult> {
  const page = unwrap(
    await client.GET('/attempts/{attemptId}/logs', {
      ...(signal ? { signal } : {}),
      params: {
        path: { attemptId },
        query: { after: params.after, level: params.level, q: params.q || undefined, limit: LOG_PAGE_SIZE },
      },
    }),
  );
  const items = Array.isArray(page.items) ? page.items : [];
  const lines = items.flatMap((item) => {
    const line = validLogLine(item);
    return line ? [line] : [];
  });
  const position = Number.isSafeInteger(page.position) ? page.position : (lines.at(-1)?.seq ?? params.after);
  return { items: lines, position, full: items.length >= LOG_PAGE_SIZE };
}

export interface LogPageResult {
  items: Schemas['LogLine'][];
  /** `seq` of the last line read: the `after` of the next page. */
  position: number;
  /** The page was full: more lines may follow. */
  full: boolean;
}

/** The normalized text of a flow version, which never changes. */
export function flowContentQuery(client: ApiClient, versionId: string) {
  return queryOptions({
    queryKey: queryKeys.flowContent(versionId),
    queryFn: async ({ signal }) =>
      unwrap(
        await client.GET('/flow-versions/{versionId}/content', {
          signal,
          params: { path: { versionId } },
          parseAs: 'text',
        }),
      ),
    staleTime: Infinity,
  });
}

export function flowVersionsQuery(client: ApiClient, flowId: string, cursor: string | undefined) {
  return queryOptions({
    queryKey: queryKeys.flowVersions(flowId, cursor),
    queryFn: async ({ signal }) =>
      unwrap(
        await client.GET('/flows/{flowId}/versions', {
          signal,
          params: { path: { flowId }, query: { cursor, limit: PAGE_SIZE } },
        }),
      ),
  });
}

/** The runtime settings with the ETag their change asks for (RF-008). */
export function flowSettingsQuery(client: ApiClient, flowId: string) {
  return queryOptions({
    queryKey: queryKeys.flowSettings(flowId),
    queryFn: async ({ signal }) => {
      const outcome = await client.GET('/flows/{flowId}/settings', { signal, params: { path: { flowId } } });
      const settings = unwrap(outcome);
      return { settings, etag: outcome.response.headers.get('ETag') ?? '"0"' };
    },
  });
}

export function stateVariablesQuery(client: ApiClient, environment: EnvironmentName, flowId: string) {
  return queryOptions({
    queryKey: queryKeys.stateVariables(flowId),
    queryFn: async ({ signal }) =>
      unwrap(await client.GET('/state/variables', { signal, params: { query: { environment, flowId } } })),
  });
}
