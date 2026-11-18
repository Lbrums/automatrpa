// Notices applied to the cache by version (ADR-009): only a newer version makes a snapshot stale.
import { QueryClient } from '@tanstack/react-query';
import { describe, expect, it } from 'vitest';
import type { Schemas } from '../api/client';
import { queryKeys } from '../api/queries';
import type { EventNotice } from './eventStream';
import { staleKeysFor } from './liveCache';

const RUN = '0190a000-0000-7000-8000-000000000001';
const OTHER = '0190a000-0000-7000-8000-000000000002';
const STEP = '0190a000-0000-7000-8000-0000000000b1';
const ATTEMPT = '0190a000-0000-7000-8000-0000000000a1';

function run(id: string, version: number, state: Schemas['RunState'] = 'running'): Schemas['Run'] {
  return {
    id,
    environment: 'production',
    flow: { id: OTHER, key: 'invoices' },
    flowVersion: { id: OTHER, number: 1 },
    state,
    priority: 'normal',
    triggerKind: 'manual',
    requestedAt: '2026-11-12T10:00:00Z',
    version,
  };
}

function notice(partial: Partial<EventNotice> & Pick<EventNotice, 'type'>): EventNotice {
  return { at: '2026-11-12T10:00:01Z', ...partial };
}

function cache() {
  const qc = new QueryClient();
  qc.setQueryData(queryKeys.run(RUN), run(RUN, 5));
  qc.setQueryData(queryKeys.runs({}), { items: [run(RUN, 5)], page: { limit: 50 }, position: '1-1' });
  qc.setQueryData(queryKeys.runs({ state: 'failed' }), { items: [], page: { limit: 50 }, position: '1-1' });
  qc.setQueryData(queryKeys.stepRuns(RUN), {
    items: [
      {
        id: STEP,
        nodeId: 'fetch',
        kind: 'step',
        state: 'running',
        version: 3,
        attempts: [{ id: ATTEMPT, state: 'running', version: 2 }],
      },
    ],
  } satisfies Schemas['StepRunList']);
  return qc;
}

describe('staleKeysFor', () => {
  it('ignores a run notice that is not newer than the cache, except in lists that miss the run', () => {
    const keys = staleKeysFor(cache(), notice({ type: 'run.state', id: RUN, version: 5 }));
    expect(keys).toEqual([queryKeys.runs({ state: 'failed' })]);
  });

  it('marks the detail and the lists stale for a newer run version', () => {
    const keys = staleKeysFor(cache(), notice({ type: 'run.state', id: RUN, version: 6 }));
    expect(keys).toContainEqual(queryKeys.run(RUN));
    expect(keys).toContainEqual(queryKeys.runs({}));
  });

  it('reloads the step runs only for a newer step or attempt', () => {
    const qc = cache();
    expect(staleKeysFor(qc, notice({ type: 'step.state', id: STEP, runId: RUN, version: 3 }))).toEqual([]);
    expect(staleKeysFor(qc, notice({ type: 'step.state', id: STEP, runId: RUN, version: 4 }))).toEqual([
      queryKeys.stepRuns(RUN),
    ]);
    expect(staleKeysFor(qc, notice({ type: 'attempt.state', id: ATTEMPT, runId: RUN, version: 2 }))).toEqual(
      [],
    );
    expect(staleKeysFor(qc, notice({ type: 'attempt.state', id: ATTEMPT, runId: RUN, version: 3 }))).toEqual([
      queryKeys.stepRuns(RUN),
    ]);
    // A new step (or attempt) the cache does not hold yet.
    expect(staleKeysFor(qc, notice({ type: 'step.state', id: OTHER, runId: RUN, version: 1 }))).toEqual([
      queryKeys.stepRuns(RUN),
    ]);
  });

  it('reloads the lists and queued run details on queue.changed', () => {
    const qc = cache();
    qc.setQueryData(queryKeys.run(OTHER), run(OTHER, 1, 'queued'));
    const keys = staleKeysFor(qc, notice({ type: 'queue.changed', environment: 'production' }));
    expect(keys).toContainEqual(queryKeys.runsAll);
    expect(keys).toContainEqual(queryKeys.run(OTHER));
    expect(keys).not.toContainEqual(queryKeys.run(RUN));
  });

  it('does nothing for notices no screen shows', () => {
    expect(staleKeysFor(cache(), notice({ type: 'agent.state', id: OTHER, version: 1 }))).toEqual([]);
  });
});
