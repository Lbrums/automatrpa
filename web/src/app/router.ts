// A small history router: four screens do not need a routing library. Path parameters are UUIDs; anything
// else is "not found", so no free text from the address bar reaches an API path.
import { useSyncExternalStore } from 'react';

export type Route =
  | { name: 'runs' }
  | { name: 'flows' }
  | { name: 'run'; runId: string }
  | { name: 'logs'; runId: string; attemptId: string }
  | { name: 'notFound' };

const UUID = '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}';
const RUN = new RegExp(`^/runs/(${UUID})/?$`);
const LOGS = new RegExp(`^/runs/(${UUID})/attempts/(${UUID})/?$`);

export function matchRoute(pathname: string): Route {
  if (pathname === '/' || pathname === '/runs' || pathname === '/runs/') return { name: 'runs' };
  if (pathname === '/flows' || pathname === '/flows/') return { name: 'flows' };
  const logs = LOGS.exec(pathname);
  if (logs?.[1] && logs[2])
    return { name: 'logs', runId: logs[1].toLowerCase(), attemptId: logs[2].toLowerCase() };
  const run = RUN.exec(pathname);
  if (run?.[1]) return { name: 'run', runId: run[1].toLowerCase() };
  return { name: 'notFound' };
}

export const paths = {
  runs: (query?: Record<string, string | undefined>) => withQuery('/runs', query),
  flows: () => '/flows',
  run: (runId: string) => `/runs/${encodeURIComponent(runId)}`,
  logs: (runId: string, attemptId: string) =>
    `/runs/${encodeURIComponent(runId)}/attempts/${encodeURIComponent(attemptId)}`,
};

function withQuery(path: string, query?: Record<string, string | undefined>): string {
  const search = new URLSearchParams();
  for (const [key, value] of Object.entries(query ?? {})) if (value) search.set(key, value);
  const qs = search.toString();
  return qs ? `${path}?${qs}` : path;
}

const listeners = new Set<() => void>();

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  window.addEventListener('popstate', listener);
  return () => {
    listeners.delete(listener);
    window.removeEventListener('popstate', listener);
  };
}

function snapshot(): string {
  return window.location.pathname + window.location.search;
}

export function navigate(href: string, options?: { replace?: boolean }): void {
  const url = new URL(href, window.location.origin);
  if (url.origin !== window.location.origin) return;
  const target = url.pathname + url.search;
  if (target === snapshot()) return;
  if (options?.replace) window.history.replaceState(null, '', target);
  else window.history.pushState(null, '', target);
  for (const listener of listeners) listener();
}

export interface Location {
  pathname: string;
  search: URLSearchParams;
  href: string;
}

export function useLocation(): Location {
  const href = useSyncExternalStore(subscribe, snapshot, snapshot);
  const url = new URL(href, window.location.origin);
  return { pathname: url.pathname, search: url.searchParams, href };
}
