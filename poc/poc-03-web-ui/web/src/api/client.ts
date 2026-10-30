import createClient, { type Middleware } from 'openapi-fetch';
import type { paths, components } from './schema';

// The only way the UI talks to the core: the public API, typed from its OpenAPI document (AP-06, CA-016.1).
export const api = createClient<paths>({ baseUrl: '' });

// State-changing calls carry a header a cross-site form cannot set; the session cookie is SameSite=Strict (RF-016).
const csrf: Middleware = {
  onRequest({ request }) {
    if (request.method !== 'GET' && request.method !== 'HEAD') request.headers.set('X-AutomatRPA-CSRF', '1');
    return request;
  },
};
api.use(csrf);

export type Diagnostic = components['schemas']['DiagnosticDto'];
export type Run = components['schemas']['RunDto'];
export type LogLine = components['schemas']['LogLineDto'];
export type FlowVersion = components['schemas']['VersionDto'];
export type Sample = components['schemas']['SampleDto'];

export class ApiError extends Error {
  constructor(public readonly status: number) {
    super(`API error ${status}`);
  }
}

export function unwrap<T>(r: { data?: T; error?: unknown; response: Response }): T {
  if (r.data === undefined) throw new ApiError(r.response.status);
  return r.data;
}
