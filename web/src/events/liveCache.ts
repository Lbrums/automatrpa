// Applies event notices to the query cache (ADR-009): a notice never carries the state the screen shows; it
// only says which snapshot is stale. A notice whose `version` is not newer than the cached resource is
// ignored, so the events replayed after a snapshot do not cause extra reads.
import type { QueryClient, QueryKey } from '@tanstack/react-query';
import { refetchInBackground } from '../api/background';
import type { Schemas } from '../api/client';
import { queryKeys } from '../api/queries';
import type { EventNotice } from './eventStream';

type Run = Schemas['Run'];
type RunPage = Schemas['RunPage'];
type StepRunList = Schemas['StepRunList'];

function isNewer(notice: EventNotice, cachedVersion: number | undefined): boolean {
  if (notice.version === undefined || cachedVersion === undefined) return true;
  return notice.version > cachedVersion;
}

/** The query keys a notice makes stale, given what the cache holds now. */
export function staleKeysFor(queryClient: QueryClient, notice: EventNotice): QueryKey[] {
  const keys: QueryKey[] = [];
  switch (notice.type) {
    case 'run.state': {
      if (!notice.id) return [];
      const run = queryClient.getQueryData<Run>(queryKeys.run(notice.id));
      if (run === undefined || isNewer(notice, run.version)) keys.push(queryKeys.run(notice.id));
      for (const [key, page] of queryClient.getQueriesData<RunPage>({ queryKey: queryKeys.runsAll })) {
        const cached = page?.items.find((r) => r.id === notice.id);
        // A run not in the page may be a new run that belongs to it: the list is reloaded too.
        if (cached === undefined || isNewer(notice, cached.version)) keys.push(key);
      }
      return keys;
    }
    case 'step.state':
    case 'attempt.state': {
      if (!notice.runId) return [];
      const list = queryClient.getQueryData<StepRunList>(queryKeys.stepRuns(notice.runId));
      if (list === undefined) return [queryKeys.stepRuns(notice.runId)];
      const cachedVersion =
        notice.type === 'step.state'
          ? list.items.find((s) => s.id === notice.id)?.version
          : list.items.flatMap((s) => s.attempts ?? []).find((a) => a.id === notice.id)?.version;
      return isNewer(notice, cachedVersion) ? [queryKeys.stepRuns(notice.runId)] : [];
    }
    case 'queue.changed': {
      // Queue positions of every queued run changed: the lists and the detail of a queued run.
      keys.push(queryKeys.runsAll);
      for (const [key, run] of queryClient.getQueriesData<Run>({ queryKey: queryKeys.runAll })) {
        if (run?.state === 'queued') keys.push(key);
      }
      return keys;
    }
    default:
      // agent.state and future notice types: no screen of M3 shows them.
      return [];
  }
}

/**
 * Collects the stale keys of the notices that arrive close together and refetches them once, in the
 * background. Bounded by `delayMs`, well inside the 5 s of CA-015.1.
 */
export class RefetchScheduler {
  private readonly pending: QueryKey[] = [];
  private timer: ReturnType<typeof setTimeout> | undefined;

  constructor(
    private readonly queryClient: QueryClient,
    private readonly delayMs = 200,
  ) {}

  add(keys: readonly QueryKey[]): void {
    if (keys.length === 0) return;
    this.pending.push(...keys);
    if (this.timer === undefined) {
      this.timer = setTimeout(() => this.flush(), this.delayMs);
    }
  }

  flush(): Promise<void> {
    if (this.timer !== undefined) clearTimeout(this.timer);
    this.timer = undefined;
    const keys = this.pending.splice(0);
    return keys.length === 0 ? Promise.resolve() : refetchInBackground(this.queryClient, keys);
  }

  dispose(): void {
    if (this.timer !== undefined) clearTimeout(this.timer);
    this.timer = undefined;
    this.pending.length = 0;
  }
}
