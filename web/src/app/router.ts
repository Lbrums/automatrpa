// A small history router: a dozen screens do not need a routing library. Path parameters are UUIDs; anything
// else is "not found", so no free text from the address bar reaches an API path.
import { useSyncExternalStore } from 'react';

export const FLOW_SECTIONS = [
  'overview',
  'steps',
  'io',
  'variables',
  'versions',
  'schedules',
  'runs',
  'notifications',
] as const;
export type FlowSection = (typeof FLOW_SECTIONS)[number];

export type Route =
  | { name: 'runs' }
  | { name: 'flows' }
  | { name: 'run'; runId: string }
  | { name: 'logs'; runId: string; attemptId: string }
  | { name: 'schedules' }
  | { name: 'scheduleNew' }
  | { name: 'schedule'; scheduleId: string }
  | { name: 'scheduleEdit'; scheduleId: string }
  | { name: 'calendars' }
  | { name: 'calendar'; calendarId: string }
  | { name: 'health' }
  | { name: 'account' }
  | { name: 'promotions' }
  | { name: 'flow'; flowId: string; section: FlowSection }
  | { name: 'ideFlow'; flowId: string }
  | { name: 'ideNewFlow' }
  | { name: 'ideNewStepType' }
  | { name: 'notFound' };

const UUID = '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}';
const RUN = new RegExp(`^/runs/(${UUID})/?$`);
const LOGS = new RegExp(`^/runs/(${UUID})/attempts/(${UUID})/?$`);
const SCHEDULE = new RegExp(`^/schedules/(${UUID})/?$`);
const SCHEDULE_EDIT = new RegExp(`^/schedules/(${UUID})/edit/?$`);
const CALENDAR = new RegExp(`^/calendars/(${UUID})/?$`);
const IDE_FLOW = new RegExp(`^/ide/flows/(${UUID})/?$`);
const FLOW = new RegExp(`^/flows/(${UUID})(?:/([a-z]+))?/?$`);

function is(pathname: string, path: string): boolean {
  return pathname === path || pathname === `${path}/`;
}

export function matchRoute(pathname: string): Route {
  if (pathname === '/' || is(pathname, '/runs')) return { name: 'runs' };
  if (is(pathname, '/flows')) return { name: 'flows' };
  if (is(pathname, '/schedules')) return { name: 'schedules' };
  if (is(pathname, '/schedules/new')) return { name: 'scheduleNew' };
  if (is(pathname, '/calendars')) return { name: 'calendars' };
  if (is(pathname, '/health')) return { name: 'health' };
  if (is(pathname, '/account')) return { name: 'account' };
  if (is(pathname, '/promotions')) return { name: 'promotions' };
  if (is(pathname, '/ide/flows/new')) return { name: 'ideNewFlow' };
  if (is(pathname, '/ide/step-types/new')) return { name: 'ideNewStepType' };
  const logs = LOGS.exec(pathname);
  if (logs?.[1] && logs[2])
    return { name: 'logs', runId: logs[1].toLowerCase(), attemptId: logs[2].toLowerCase() };
  const run = RUN.exec(pathname);
  if (run?.[1]) return { name: 'run', runId: run[1].toLowerCase() };
  const schedule = SCHEDULE.exec(pathname);
  if (schedule?.[1]) return { name: 'schedule', scheduleId: schedule[1].toLowerCase() };
  const scheduleEdit = SCHEDULE_EDIT.exec(pathname);
  if (scheduleEdit?.[1]) return { name: 'scheduleEdit', scheduleId: scheduleEdit[1].toLowerCase() };
  const calendar = CALENDAR.exec(pathname);
  if (calendar?.[1]) return { name: 'calendar', calendarId: calendar[1].toLowerCase() };
  const flow = FLOW.exec(pathname);
  const section = FLOW_SECTIONS.find((s) => s === (flow?.[2] ?? 'overview'));
  if (flow?.[1] && section) return { name: 'flow', flowId: flow[1].toLowerCase(), section };
  const ide = IDE_FLOW.exec(pathname);
  if (ide?.[1]) return { name: 'ideFlow', flowId: ide[1].toLowerCase() };
  return { name: 'notFound' };
}

export const paths = {
  runs: (query?: Record<string, string | undefined>) => withQuery('/runs', query),
  flows: () => '/flows',
  run: (runId: string) => `/runs/${encodeURIComponent(runId)}`,
  logs: (runId: string, attemptId: string) =>
    `/runs/${encodeURIComponent(runId)}/attempts/${encodeURIComponent(attemptId)}`,
  schedules: (query?: Record<string, string | undefined>) => withQuery('/schedules', query),
  scheduleNew: (query?: Record<string, string | undefined>) => withQuery('/schedules/new', query),
  schedule: (scheduleId: string) => `/schedules/${encodeURIComponent(scheduleId)}`,
  scheduleEdit: (scheduleId: string) => `/schedules/${encodeURIComponent(scheduleId)}/edit`,
  calendars: () => '/calendars',
  calendar: (calendarId: string) => `/calendars/${encodeURIComponent(calendarId)}`,
  health: () => '/health',
  account: () => '/account',
  promotions: () => '/promotions',
  flow: (flowId: string, section: FlowSection = 'overview') =>
    `/flows/${encodeURIComponent(flowId)}${section === 'overview' ? '' : `/${section}`}`,
  flowNotifications: (flowId: string) => `/flows/${encodeURIComponent(flowId)}/notifications`,
  ideFlow: (flowId: string) => `/ide/flows/${encodeURIComponent(flowId)}`,
  ideNewFlow: () => '/ide/flows/new',
  ideNewStepType: () => '/ide/step-types/new',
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
