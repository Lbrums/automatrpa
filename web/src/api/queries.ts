// Query keys and query functions of the screens. Every read goes through the generated client.
import { queryOptions } from '@tanstack/react-query';
import { validLogLine } from '../logs/logStream';
import { isBackgroundFetch } from './background';
import { ApiError, unwrap, type ApiClient, type Schemas } from './client';

export type EnvironmentName = Schemas['EnvironmentName'];
export type RunState = Schemas['RunState'];

export interface RunFilters {
  environment?: EnvironmentName | undefined;
  flow?: string | undefined;
  state?: RunState | undefined;
  sort?: '-requestedAt' | 'queue' | undefined;
  cursor?: string | undefined;
}

export interface FlowFilters {
  environment?: EnvironmentName | undefined;
  q?: string | undefined;
  cursor?: string | undefined;
}

export const PAGE_SIZE = 50;
export const LOG_PAGE_SIZE = 200;

export const queryKeys = {
  session: ['session'] as const,
  installation: ['installation'] as const,
  flowsAll: ['flows'] as const,
  flows: (filters: FlowFilters) => ['flows', filters] as const,
  runsAll: ['runs'] as const,
  runs: (filters: RunFilters) => ['runs', filters] as const,
  runAll: ['run'] as const,
  run: (runId: string) => ['run', runId] as const,
  stepRunsAll: ['stepRuns'] as const,
  stepRuns: (runId: string) => ['stepRuns', runId] as const,
  logs: (attemptId: string, level: string | undefined, q: string | undefined) =>
    ['logs', attemptId, level ?? '', q ?? ''] as const,
};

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
              q: filters.q || undefined,
              cursor: filters.cursor,
              limit: PAGE_SIZE,
            },
          },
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
              state: filters.state ? [filters.state] : undefined,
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
