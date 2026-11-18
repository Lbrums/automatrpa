// The only way the interface talks to the core: the client generated from docs/api/openapi.yaml (ADR-008,
// CA-016.1). Paths, parameters and bodies are type-checked against the public specification.
import createClient, { type Client, type Middleware } from 'openapi-fetch';
import type { components, paths } from './schema.gen';

export type Schemas = components['schemas'];
export type ApiClient = Client<paths>;

export const API_PREFIX = '/api/v1';

/** Methods that change data and therefore carry the CSRF token of the cookie session (Q-AP.12). */
const UNSAFE_METHODS = new Set(['POST', 'PUT', 'PATCH', 'DELETE']);
export const CSRF_HEADER = 'X-CSRF-Token';
/** Marks a refetch caused by an event notice or by the degraded polling: it does not renew the session (ADR-009). */
export const BACKGROUND_HEADER = 'X-Arp-Background';

/** Holds the CSRF token returned by GET /session (and POST /session) for the current session. */
export class CsrfStore {
  private token: string | undefined;
  get(): string | undefined {
    return this.token;
  }
  set(token: string | undefined): void {
    this.token = token;
  }
}

export function csrfMiddleware(store: CsrfStore): Middleware {
  return {
    onRequest({ request }) {
      if (UNSAFE_METHODS.has(request.method.toUpperCase())) {
        const token = store.get();
        if (token !== undefined) request.headers.set(CSRF_HEADER, token);
      }
      return request;
    },
  };
}

function unauthorizedMiddleware(onUnauthorized: () => void): Middleware {
  return {
    onResponse({ request, response, schemaPath }) {
      // A failed login is a normal answer of the login form, not an expired session.
      const isLogin = schemaPath === '/session' && request.method.toUpperCase() !== 'DELETE';
      if (response.status === 401 && !isLogin) onUnauthorized();
      return response;
    },
  };
}

export interface ApiClientOptions {
  csrf: CsrfStore;
  onUnauthorized?: () => void;
  fetch?: (input: Request) => Promise<Response>;
  origin?: string;
}

export function createApiClient(options: ApiClientOptions): ApiClient {
  const origin = options.origin ?? window.location.origin;
  const client = createClient<paths>({
    baseUrl: origin + API_PREFIX,
    credentials: 'same-origin',
    ...(options.fetch ? { fetch: options.fetch } : {}),
  });
  client.use(csrfMiddleware(options.csrf));
  if (options.onUnauthorized) client.use(unauthorizedMiddleware(options.onUnauthorized));
  return client;
}

/** URL of a Server-Sent Events route of the specification; EventSource cannot use the generated client. */
export function streamUrl(
  path: Extract<keyof paths, '/events' | '/attempts/{attemptId}/logs/stream'>,
  pathParams: Record<string, string>,
  query: Record<string, string | number | undefined>,
): string {
  const resolved = path.replace(/\{(\w+)\}/g, (_, name: string) => {
    const value = pathParams[name];
    if (value === undefined) throw new Error(`missing path parameter ${name}`);
    return encodeURIComponent(value);
  });
  const search = new URLSearchParams();
  for (const [key, value] of Object.entries(query)) {
    if (value !== undefined && value !== '') search.set(key, String(value));
  }
  const qs = search.toString();
  return API_PREFIX + resolved + (qs ? `?${qs}` : '');
}

/** An answer of the API other than success, with the stable machine code of RFC 9457 (section 2.5). */
export class ApiError extends Error {
  readonly status: number;
  readonly code: string | undefined;
  readonly correlationId: string | undefined;
  constructor(status: number, problem: Partial<Schemas['Problem']> | undefined, correlationId?: string) {
    super(`API answered ${status}${problem?.code ? ` (${problem.code})` : ''}`);
    this.name = 'ApiError';
    this.status = status;
    this.code = typeof problem?.code === 'string' ? problem.code : undefined;
    this.correlationId =
      typeof problem?.correlationId === 'string' ? problem.correlationId : (correlationId ?? undefined);
  }
}

interface FetchOutcome<T> {
  data?: T;
  error?: unknown;
  response: Response;
}

/** Returns the data of a successful answer or throws an ApiError. */
export function unwrap<T>(outcome: FetchOutcome<T>): T {
  const { data, error, response } = outcome;
  if (response.ok && data !== undefined) return data;
  if (response.ok && response.status === 204) return undefined as T;
  const problem = isRecord(error) ? (error as Partial<Schemas['Problem']>) : undefined;
  throw new ApiError(response.status, problem, response.headers.get('X-Correlation-Id') ?? undefined);
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null;
}

export function backgroundHeaders(background: boolean): { [BACKGROUND_HEADER]?: '1' } {
  return background ? { [BACKGROUND_HEADER]: '1' } : {};
}
